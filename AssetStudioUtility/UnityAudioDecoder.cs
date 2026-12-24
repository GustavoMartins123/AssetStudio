#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using AssetStudio.Modding;
using AssetStudio.Multimedia;

namespace AssetStudio
{
    public enum UnityAudioCodec : uint
    {
        None = 0,
        Pcm8 = 1,
        Pcm16 = 2,
        Pcm24 = 3,
        Pcm32 = 4,
        PcmFloat = 5,
        Gcadpcm = 6,
        ImaAdpcm = 7,
        Vag = 8,
        Hevag = 9,
        Xma = 10,
        Mpeg = 11,
        Celt = 12,
        At9 = 13,
        Xwma = 14,
        Vorbis = 15,
        Fadpcm = 16,
        Opus = 17
    }

    public class UnityAudioSampleMetadata
    {
        public bool HasAnyChunks;
        public uint FrequencyId;
        public int NumChannels;
        public bool IsStereo;
        public uint SampleCount;
        public uint DataOffset;
        public List<UnityAudioChunk> Chunks = new List<UnityAudioChunk>();

        private static readonly Dictionary<uint, int> Frequencies = new Dictionary<uint, int>
        {
            { 0u, 4000 },
            { 1u, 8000 },
            { 2u, 11000 },
            { 3u, 12000 },
            { 4u, 16000 },
            { 5u, 22050 },
            { 6u, 24000 },
            { 7u, 32000 },
            { 8u, 44100 },
            { 9u, 48000 },
            { 10u, 96000 }
        };

        public int Frequency
        {
            get
            {
                if (Frequencies.TryGetValue(FrequencyId, out var val))
                {
                    return val;
                }
                return (int)FrequencyId;
            }
        }

        public void Read(BinaryReader reader)
        {
            Read(reader.ReadUInt64());
        }

        internal void Read(ulong raw)
        {
            HasAnyChunks = (raw & 1) == 1;
            FrequencyId = (uint)Bits(raw, 1, 4);
            int chBits = (int)Bits(raw, 5, 2);
            NumChannels = chBits switch
            {
                0 => 1,
                1 => 2,
                2 => 6,
                3 => 8,
                _ => 1
            };
            IsStereo = NumChannels == 2;
            DataOffset = (uint)(Bits(raw, 7, 27) * 32UL);
            SampleCount = (uint)Bits(raw, 34, 30);
        }

        private static ulong Bits(ulong raw, int lowestBit, int numBits)
        {
            ulong mask = (1UL << numBits) - 1;
            return (raw >> lowestBit) & mask;
        }
    }

    public class UnityAudioChunk
    {
        public uint ChunkType;
        public byte[] Data;

        public UnityAudioChunk(uint chunkType, byte[] data)
        {
            ChunkType = chunkType;
            Data = data;
        }
    }

    public static class UnityAudioDecoder
    {
        private static readonly int[] ADPCMTable = new int[89]
        {
            7, 8, 9, 10, 11, 12, 13, 14, 16, 17,
            19, 21, 23, 25, 28, 31, 34, 37, 41, 45,
            50, 55, 60, 66, 73, 80, 88, 97, 107, 118,
            130, 143, 157, 173, 190, 209, 230, 253, 279, 307,
            337, 371, 408, 449, 494, 544, 598, 658, 724, 796,
            876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066,
            2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358,
            5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
            15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
        };

        private static readonly int[] IMA_IndexTable = new int[16]
        {
            -1, -1, -1, -1, 2, 4, 6, 8,
            -1, -1, -1, -1, 2, 4, 6, 8
        };

        private static readonly short[,] FadpcmCoefs = new short[8, 2]
        {
            { 0, 0 },
            { 60, 0 },
            { 122, 60 },
            { 115, 52 },
            { 98, 55 },
            { 0, 0 },
            { 0, 0 },
            { 0, 0 }
        };

        private const long MaxPcmSamples = 256L * 1024L * 1024L;

        public static UnityAudioCodec DetectFsb5Codec(ReadOnlySpan<byte> containerData)
        {
            if (containerData.Length < 28
                || containerData[0] != (byte)'F'
                || containerData[1] != (byte)'S'
                || containerData[2] != (byte)'B'
                || containerData[3] != (byte)'5')
            {
                return UnityAudioCodec.None;
            }

            return (UnityAudioCodec)BinaryPrimitives.ReadUInt32LittleEndian(containerData.Slice(24, 4));
        }

        public static UnityAudioCodec DetectFsb5Codec(byte[]? containerData)
        {
            return containerData == null ? UnityAudioCodec.None : DetectFsb5Codec(containerData.AsSpan());
        }

        public static bool TryOpenPcmStream(
            AudioClip clip,
            out IAudioPcmStream? pcmStream,
            out string? error,
            bool downmixToStereo = false)
        {
            pcmStream = null;
            error = null;

            if (clip == null)
            {
                error = "AudioClip cannot be null.";
                return false;
            }

            var resource = clip.m_AudioData;
            if (resource == null || resource.LongSize <= 0)
            {
                error = $"AudioClip '{clip.m_Name}' has no audio data payload.";
                return false;
            }

            if (ResourceReader.EnableXorInversionHeuristic)
            {
                error = "Streaming decoder is bypassed when the legacy XOR inversion heuristic is enabled.";
                return false;
            }

            ResourceReaderReadSessionStream? sourceStream = null;
            try
            {
                sourceStream = new ResourceReaderReadSessionStream(resource);
                int probeLen = (int)Math.Min(64L, sourceStream.Length);
                Span<byte> header = stackalloc byte[64];
                int read = ReadAvailable(sourceStream, header.Slice(0, probeLen));
                ReadOnlySpan<byte> headerSpan = header.Slice(0, read);
                sourceStream.Position = 0;

                if (read >= 12
                    && headerSpan[0] == (byte)'R'
                    && headerSpan[1] == (byte)'I'
                    && headerSpan[2] == (byte)'F'
                    && headerSpan[3] == (byte)'F'
                    && headerSpan[8] == (byte)'W'
                    && headerSpan[9] == (byte)'A'
                    && headerSpan[10] == (byte)'V'
                    && headerSpan[11] == (byte)'E')
                {
                    if (WavPcmStream.TryOpen(sourceStream, leaveOpen: true, out WavPcmStream? wavStream, out string? wavError, downmixToStereo)
                        && wavStream != null)
                    {
                        pcmStream = new OwnedAudioPcmStream(wavStream, sourceStream);
                        sourceStream = null;
                        return true;
                    }

                    sourceStream.Position = 0;
                    if (FFmpegAudioPcmStream.TryOpen(sourceStream, leaveOpen: true, out FFmpegAudioPcmStream? wavFfmpeg, out string? ffWavError, downmixToStereo, audioStreamIndex: 0)
                        && wavFfmpeg != null)
                    {
                        pcmStream = new OwnedAudioPcmStream(wavFfmpeg, sourceStream);
                        sourceStream = null;
                        return true;
                    }

                    error = ffWavError ?? wavError ?? "Unsupported WAV audio format.";
                    return false;
                }

                if (read >= 28
                    && headerSpan[0] == (byte)'F'
                    && headerSpan[1] == (byte)'S'
                    && headerSpan[2] == (byte)'B'
                    && headerSpan[3] == (byte)'5')
                {
                    if (!TryParseFsb5SampleFromStream(
                        sourceStream,
                        clip.m_SubsoundIndex,
                        out UnityAudioCodec codec,
                        out UnityAudioSampleMetadata activeSample,
                        out long sampleOffset,
                        out long sampleSize,
                        out string? parseError))
                    {
                        error = parseError ?? $"Could not parse FSB5 subsound {clip.m_SubsoundIndex}.";
                        return false;
                    }

                    if (codec == UnityAudioCodec.Vorbis)
                    {
                        string tempOggPath = MediaTempFiles.CreateUniquePath(
                            AssetStudio.Storage.TempStorageRouter.Default.ResolveTempDirectory(requireFreeSpace: false),
                            "assetstudio_fsbvorb_",
                            ".ogg");
                        bool reconstructed = false;
                        try
                        {
                            using (var tempFs = new FileStream(tempOggPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan))
                            {
                                reconstructed = ReconstructFsb5VorbisPayloadToStream(
                                    sourceStream,
                                    activeSample,
                                    sampleOffset,
                                    sampleSize,
                                    tempFs,
                                    maxDurationSeconds: null,
                                    CancellationToken.None);
                            }

                            if (!reconstructed)
                            {
                                MediaTempFiles.TryDeleteNow(tempOggPath);
                                error = $"Could not reconstruct FSB5 Vorbis subsound {clip.m_SubsoundIndex} to Ogg Vorbis.";
                                return false;
                            }

                            if (!FFmpegAudioPcmStream.TryOpen(tempOggPath, out FFmpegAudioPcmStream? vorbisStream, out string? vorbisError, downmixToStereo, audioStreamIndex: 0)
                                || vorbisStream == null)
                            {
                                MediaTempFiles.TryDeleteNow(tempOggPath);
                                error = vorbisError ?? "Could not open reconstructed Ogg Vorbis stream with FFmpeg.";
                                return false;
                            }

                            bool hasLoop = Fsb5VorbisReconstructor.TryGetLoopPoints(activeSample, out uint loopStart, out uint loopEnd);
                            pcmStream = new TempFileAudioPcmStream(
                                vorbisStream,
                                tempOggPath,
                                hasLoop,
                                loopStart,
                                loopEnd,
                                fallbackTotalFrames: activeSample.SampleCount);
                            return true;
                        }
                        catch
                        {
                            MediaTempFiles.TryDeleteNow(tempOggPath);
                            throw;
                        }
                    }

                    if (Fsb5SamplePcmStream.TryOpen(
                        sourceStream,
                        leaveOpen: true,
                        codec,
                        activeSample,
                        sampleOffset,
                        sampleSize,
                        downmixToStereo,
                        out Fsb5SamplePcmStream? fsbStream,
                        out string? fsbError)
                        && fsbStream != null)
                    {
                        pcmStream = new OwnedAudioPcmStream(fsbStream, sourceStream);
                        sourceStream = null;
                        return true;
                    }

                    error = fsbError ?? $"FSB5 codec '{codec}' is not supported for streaming decode.";
                    return false;
                }

                if (FFmpegAudioPcmStream.TryOpen(sourceStream, leaveOpen: true, out FFmpegAudioPcmStream? genericStream, out string? genericError, downmixToStereo, audioStreamIndex: 0)
                    && genericStream != null)
                {
                    pcmStream = new OwnedAudioPcmStream(genericStream, sourceStream);
                    sourceStream = null;
                    return true;
                }

                error = genericError ?? "Audio stream format is not supported for streaming PCM decode.";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                sourceStream?.Dispose();
            }
        }

        internal static bool TryReconstructFsb5VorbisToStream(
            ResourceReader resource,
            int subsoundIndex,
            Stream output,
            out string? error,
            double? maxDurationSeconds = null,
            CancellationToken cancellationToken = default)
        {
            error = null;
            if (resource == null || resource.LongSize <= 0)
            {
                error = "Audio resource is empty.";
                return false;
            }

            if (output == null || !output.CanWrite)
            {
                error = "Output stream must be writable.";
                return false;
            }

            if (ResourceReader.EnableXorInversionHeuristic)
            {
                error = "Streaming Vorbis reconstruction is bypassed when the legacy XOR inversion heuristic is enabled.";
                return false;
            }

            using var sourceStream = new ResourceReaderReadSessionStream(resource);
            if (!TryParseFsb5SampleFromStream(
                sourceStream,
                subsoundIndex,
                out UnityAudioCodec codec,
                out UnityAudioSampleMetadata activeSample,
                out long sampleOffset,
                out long sampleSize,
                out string? parseError))
            {
                error = parseError ?? $"Could not parse FSB5 subsound {subsoundIndex}.";
                return false;
            }

            if (codec != UnityAudioCodec.Vorbis)
            {
                error = $"FSB5 subsound {subsoundIndex} uses codec {codec}, not Vorbis.";
                return false;
            }

            if (!ReconstructFsb5VorbisPayloadToStream(sourceStream, activeSample, sampleOffset, sampleSize, output, maxDurationSeconds, cancellationToken))
            {
                error = $"Could not reconstruct Vorbis subsound {subsoundIndex}.";
                return false;
            }

            return true;
        }

        internal static bool TryInspectFsb5SampleFromResource(
            ResourceReader resource,
            int subsoundIndex,
            out UnityAudioCodec codec,
            out UnityAudioSampleMetadata activeSample,
            out string? error)
        {
            codec = UnityAudioCodec.None;
            activeSample = null!;
            error = null;

            if (resource == null || resource.LongSize < 60)
            {
                error = "Resource is too short to be an FSB5 container.";
                return false;
            }

            using var sourceStream = new ResourceReaderReadSessionStream(resource);
            return TryParseFsb5SampleFromStream(
                sourceStream,
                subsoundIndex,
                out codec,
                out activeSample,
                out _,
                out _,
                out error);
        }

        private static bool ReconstructFsb5VorbisPayloadToStream(
            Stream sourceStream,
            UnityAudioSampleMetadata activeSample,
            long sampleOffset,
            long sampleSize,
            Stream output,
            double? maxDurationSeconds,
            CancellationToken cancellationToken)
        {
            if (sampleSize < 4 || sampleSize > int.MaxValue)
            {
                return false;
            }

            int payloadLength = (int)sampleSize;
            byte[] payloadBuf = ArrayPool<byte>.Shared.Rent(payloadLength);
            try
            {
                sourceStream.Position = sampleOffset;
                int read = ReadAvailable(sourceStream, payloadBuf.AsSpan(0, payloadLength));
                if (read < 4)
                {
                    return false;
                }

                return Fsb5VorbisReconstructor.ReconstructOggToStream(
                    activeSample,
                    payloadBuf.AsSpan(0, read),
                    output,
                    maxDurationSeconds,
                    cancellationToken);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(payloadBuf);
            }
        }

        internal static bool TryParseFsb5SampleFromStream(
            Stream stream,
            int subsoundIndex,
            out UnityAudioCodec codec,
            out UnityAudioSampleMetadata activeSample,
            out long sampleOffset,
            out long sampleSize,
            out string? error)
        {
            codec = UnityAudioCodec.None;
            activeSample = null!;
            sampleOffset = 0;
            sampleSize = 0;
            error = null;

            if (stream == null || !stream.CanRead || !stream.CanSeek || subsoundIndex < 0)
            {
                error = "Invalid FSB5 stream or subsound index.";
                return false;
            }

            long streamLength = stream.Length;
            if (streamLength < 60)
            {
                error = "Stream is too short to be an FSB5 container.";
                return false;
            }

            stream.Position = 0;
            Span<byte> hdr = stackalloc byte[64];
            int hdrLen = ReadAvailable(stream, hdr.Slice(0, (int)Math.Min(64L, streamLength)));
            if (hdrLen < 60 || !hdr.Slice(0, 4).SequenceEqual("FSB5"u8))
            {
                error = "Stream does not begin with an FSB5 header.";
                return false;
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(4, 4));
            uint numSamples = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(8, 4));
            uint sizeOfSampleHeaders = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(12, 4));
            uint sizeOfNameTable = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(16, 4));
            uint sizeOfData = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(20, 4));
            codec = (UnityAudioCodec)BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(24, 4));

            uint headerSize = version == 0 ? 64u : 60u;
            long sampleHeadersEnd = (long)headerSize + sizeOfSampleHeaders;
            long audioDataStart = sampleHeadersEnd + sizeOfNameTable;
            if (streamLength < headerSize
                || numSamples == 0
                || subsoundIndex >= numSamples
                || (long)numSamples * 8 > sizeOfSampleHeaders
                || sampleHeadersEnd > streamLength
                || audioDataStart > streamLength)
            {
                error = "FSB5 header tables exceed container bounds.";
                return false;
            }

            stream.Position = headerSize;
            Span<byte> entryBuf = stackalloc byte[8];
            Span<byte> chunkHdr = stackalloc byte[4];
            UnityAudioSampleMetadata? targetMeta = null;
            long nextDataOffset = sizeOfData;

            for (int i = 0; i <= subsoundIndex + 1 && i < numSamples; i++)
            {
                if (stream.Position + 8 > sampleHeadersEnd)
                {
                    error = "FSB5 sample header table is truncated.";
                    return false;
                }

                if (ReadAvailable(stream, entryBuf) < 8)
                {
                    error = "FSB5 sample header entry is truncated.";
                    return false;
                }

                ulong raw = BinaryPrimitives.ReadUInt64LittleEndian(entryBuf);
                var meta = new UnityAudioSampleMetadata();
                meta.Read(raw);

                if (i == subsoundIndex + 1)
                {
                    nextDataOffset = meta.DataOffset;
                    break;
                }

                if (meta.HasAnyChunks)
                {
                    bool moreChunks = true;
                    while (moreChunks)
                    {
                        if (stream.Position + 4 > sampleHeadersEnd || ReadAvailable(stream, chunkHdr) < 4)
                        {
                            error = "FSB5 sample chunk header is truncated.";
                            return false;
                        }

                        uint rawChunk = BinaryPrimitives.ReadUInt32LittleEndian(chunkHdr);
                        moreChunks = (rawChunk & 1u) == 1u;
                        uint chunkSize = (rawChunk >> 1) & 0xFFFFFFu;
                        uint chunkType = (rawChunk >> 25) & 0x7Fu;
                        if (chunkSize > sampleHeadersEnd - stream.Position)
                        {
                            error = "FSB5 sample chunk exceeds sample header section.";
                            return false;
                        }

                        if (i == subsoundIndex)
                        {
                            byte[] chunkData = chunkSize > 0 ? new byte[chunkSize] : Array.Empty<byte>();
                            if (chunkSize > 0 && ReadAvailable(stream, chunkData) < chunkSize)
                            {
                                error = "FSB5 sample chunk payload is truncated.";
                                return false;
                            }

                            meta.Chunks.Add(new UnityAudioChunk(chunkType, chunkData));
                            if (chunkType == 2 && chunkData.Length >= 4)
                            {
                                meta.FrequencyId = BinaryPrimitives.ReadUInt32LittleEndian(chunkData);
                            }
                            else if (chunkType == 1 && chunkData.Length >= 1)
                            {
                                meta.NumChannels = chunkData[0];
                                meta.IsStereo = meta.NumChannels == 2;
                            }
                        }
                        else if (chunkSize > 0)
                        {
                            stream.Seek(chunkSize, SeekOrigin.Current);
                        }
                    }
                }

                if (i == subsoundIndex)
                {
                    targetMeta = meta;
                }
            }

            if (targetMeta == null || targetMeta.NumChannels <= 0 || targetMeta.NumChannels > 16 || targetMeta.Frequency <= 0)
            {
                error = "FSB5 subsound metadata is invalid.";
                return false;
            }

            long sampleOffset64 = audioDataStart + targetMeta.DataOffset;
            long sampleSize64 = nextDataOffset - targetMeta.DataOffset;
            if (sampleOffset64 < 0 || sampleSize64 <= 0 || sampleOffset64 > streamLength - sampleSize64)
            {
                error = "FSB5 subsound payload bounds exceed container length.";
                return false;
            }

            activeSample = targetMeta;
            sampleOffset = sampleOffset64;
            sampleSize = sampleSize64;
            return true;
        }

        private static int ReadAvailable(Stream stream, Span<byte> destination)
        {
            int total = 0;
            while (total < destination.Length)
            {
                int read = stream.Read(destination.Slice(total));
                if (read <= 0)
                {
                    break;
                }

                total += read;
            }

            return total;
        }

        public static byte[]? ConvertToOgg(byte[] containerData)
        {
            return ConvertToOgg(containerData, 0);
        }

        public static byte[]? ConvertToOgg(byte[] containerData, int subsoundIndex)
        {
            if (subsoundIndex == 0 && IsOggContainer(containerData))
            {
                var copy = new byte[containerData.Length];
                Buffer.BlockCopy(containerData, 0, copy, 0, containerData.Length);
                return copy;
            }

            if (!TryExtractFsb5Sample(containerData, subsoundIndex, out var codec, out var activeSample, out int sampleOffset, out int sampleSize))
            {
                return null;
            }

            if (codec != UnityAudioCodec.Vorbis)
            {
                return null;
            }

            return Fsb5VorbisReconstructor.ReconstructOgg(activeSample, containerData.AsSpan(sampleOffset, sampleSize));
        }

        public static bool TryDecode(byte[] containerData, int subsoundIndex, out byte[] decodedData, out string extension)
        {
            var wav = ConvertToWav(containerData, subsoundIndex);
            if (wav != null && wav.Length > 0)
            {
                decodedData = wav;
                extension = ".wav";
                return true;
            }

            var ogg = ConvertToOgg(containerData, subsoundIndex);
            if (ogg != null && ogg.Length > 0)
            {
                decodedData = ogg;
                extension = ".ogg";
                return true;
            }

            decodedData = Array.Empty<byte>();
            extension = string.Empty;
            return false;
        }

        public static byte[]? ConvertToWav(byte[] containerData)
        {
            return ConvertToWav(containerData, 0);
        }

        public static byte[]? ConvertToWav(byte[] containerData, int subsoundIndex)
        {
            if (subsoundIndex == 0 && IsRiffWaveContainer(containerData))
            {
                return DecodeRiffWaveToPcmWav(containerData);
            }

            if (!TryExtractFsb5Sample(containerData, subsoundIndex, out var codec, out var activeSample, out int sampleOffset, out int sampleSize))
            {
                return null;
            }

            if (codec == UnityAudioCodec.Vorbis)
            {
                return null;
            }

            ReadOnlySpan<byte> sampleBytes = containerData.AsSpan(sampleOffset, sampleSize);

            if (codec == UnityAudioCodec.ImaAdpcm)
            {
                long totalSamples = (long)activeSample.SampleCount * activeSample.NumChannels;
                long maxAllowedSamples = (long)sampleSize * 2 + 64L * activeSample.NumChannels;
                if (activeSample.SampleCount == 0 || activeSample.SampleCount > int.MaxValue || totalSamples <= 0 || totalSamples > MaxPcmSamples || totalSamples > maxAllowedSamples)
                    return null;

                if (!TryAllocateWavBuffer(totalSamples, activeSample.Frequency, activeSample.NumChannels, out var wavBytes))
                    return null;

                Span<byte> pcmBytes = wavBytes.AsSpan(44);
                if (activeSample.NumChannels >= 2)
                {
                    DecodeImaAdpcmInterleaved(sampleBytes, (int)activeSample.SampleCount, activeSample.NumChannels, pcmBytes);
                }
                else
                {
                    DecodeImaAdpcmMono(sampleBytes, (int)activeSample.SampleCount, pcmBytes);
                }

                return wavBytes;
            }
            else if (codec == UnityAudioCodec.Fadpcm)
            {
                if (activeSample.NumChannels <= 0 || activeSample.NumChannels > 16)
                    return null;

                int numBlocks = sampleBytes.Length / 140;
                long totalSamples = (long)numBlocks * 256;
                if (numBlocks <= 0 || !TryAllocateWavBuffer(totalSamples, activeSample.Frequency, activeSample.NumChannels, out var wavBytes))
                    return null;

                DecodeFadpcm(sampleBytes, numBlocks, activeSample.NumChannels, (int)totalSamples, wavBytes.AsSpan(44));
                return wavBytes;
            }
            else if (codec == UnityAudioCodec.Gcadpcm)
            {
                long totalSamples = (long)activeSample.SampleCount * activeSample.NumChannels;
                long maxAllowedSamples = (long)sampleSize * 2 + 64L * activeSample.NumChannels;
                if (activeSample.SampleCount == 0 || activeSample.SampleCount > int.MaxValue || totalSamples <= 0 || totalSamples > MaxPcmSamples || totalSamples > maxAllowedSamples)
                    return null;

                UnityAudioChunk? dspCoeffChunk = activeSample.Chunks.Find(c => c.ChunkType == 7);
                if (dspCoeffChunk == null)
                    return null;

                if (!TryAllocateWavBuffer(totalSamples, activeSample.Frequency, activeSample.NumChannels, out var wavBytes))
                    return null;

                var dspCoeffs = ParseDspCoefficients(dspCoeffChunk.Data, activeSample.NumChannels);
                DecodeGcadpcm(sampleBytes, (int)activeSample.SampleCount, activeSample.NumChannels, dspCoeffs, wavBytes.AsSpan(44), (int)totalSamples);
                return wavBytes;
            }
            else if (codec == UnityAudioCodec.Pcm8
                || codec == UnityAudioCodec.Pcm16
                || codec == UnityAudioCodec.Pcm24
                || codec == UnityAudioCodec.Pcm32
                || codec == UnityAudioCodec.PcmFloat)
            {
                int bytesPerSample = codec switch
                {
                    UnityAudioCodec.Pcm8 => 1,
                    UnityAudioCodec.Pcm16 => 2,
                    UnityAudioCodec.Pcm24 => 3,
                    UnityAudioCodec.Pcm32 => 4,
                    UnityAudioCodec.PcmFloat => 4,
                    _ => 2
                };
                long sampleLength64 = (long)activeSample.SampleCount * activeSample.NumChannels;
                long maxSamplesFromPayload = sampleSize / bytesPerSample + 1024;
                if (sampleLength64 <= 0 || sampleLength64 > MaxPcmSamples || sampleLength64 > maxSamplesFromPayload)
                    return null;

                if (!TryAllocateWavBuffer(sampleLength64, activeSample.Frequency, activeSample.NumChannels, out var wavBytes))
                    return null;

                Span<byte> pcmBytes = wavBytes.AsSpan(44);
                int sampleLength = (int)sampleLength64;
                for (int i = 0; i < sampleLength; i++)
                {
                    int srcOffset = i * bytesPerSample;
                    if (srcOffset + bytesPerSample <= sampleBytes.Length)
                    {
                        short sample = 0;
                        if (codec == UnityAudioCodec.Pcm8)
                        {
                            sample = (short)((sampleBytes[srcOffset] - 128) * 256);
                        }
                        else if (codec == UnityAudioCodec.Pcm16)
                        {
                            sample = ReadInt16LE(sampleBytes, srcOffset);
                        }
                        else if (codec == UnityAudioCodec.Pcm24)
                        {
                            sample = (short)(sampleBytes[srcOffset + 1] | (sampleBytes[srcOffset + 2] << 8));
                        }
                        else if (codec == UnityAudioCodec.Pcm32)
                        {
                            int val32 = (int)ReadUInt32LE(sampleBytes, srcOffset);
                            sample = (short)(val32 >> 16);
                        }
                        else if (codec == UnityAudioCodec.PcmFloat)
                        {
                            float f = BitConverter.Int32BitsToSingle((int)ReadUInt32LE(sampleBytes, srcOffset));
                            if (!float.IsNaN(f))
                            {
                                float clamped = Math.Clamp(f, -1f, 1f);
                                float scaled = clamped < 0f ? clamped * 32768f : clamped * 32767f;
                                sample = (short)Math.Clamp((int)MathF.Round(scaled), short.MinValue, short.MaxValue);
                            }
                        }

                        WritePcmSample(pcmBytes, i, sample);
                    }
                }

                return wavBytes;
            }

            return null;
        }

        private static bool TryExtractFsb5Sample(
            byte[] containerData,
            int subsoundIndex,
            out UnityAudioCodec codec,
            out UnityAudioSampleMetadata activeSample,
            out int sampleOffset,
            out int sampleSize)
        {
            codec = UnityAudioCodec.None;
            activeSample = null!;
            sampleOffset = 0;
            sampleSize = 0;

            if (containerData == null || containerData.Length < 60 || subsoundIndex < 0)
                return false;

            ReadOnlySpan<byte> data = containerData;
            if (!data.Slice(0, 4).SequenceEqual("FSB5"u8))
                return false;

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
            uint numSamples = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4));
            uint sizeOfSampleHeaders = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(12, 4));
            uint sizeOfNameTable = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(16, 4));
            uint sizeOfData = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(20, 4));
            uint codecValue = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(24, 4));
            codec = (UnityAudioCodec)codecValue;

            uint headerSize = (version == 0) ? 64u : 60u;
            long sampleHeadersEnd = (long)headerSize + sizeOfSampleHeaders;
            long audioDataStart = sampleHeadersEnd + sizeOfNameTable;
            if (containerData.Length < headerSize
                || numSamples == 0
                || subsoundIndex >= numSamples
                || (long)numSamples * 8 > sizeOfSampleHeaders
                || sampleHeadersEnd > containerData.Length
                || audioDataStart > containerData.Length)
            {
                return false;
            }

            int pos = (int)headerSize;
            int sampleHeadersEndInt = (int)sampleHeadersEnd;
            var sampleMetadatas = new List<UnityAudioSampleMetadata>((int)numSamples);
            for (int i = 0; i < numSamples; i++)
            {
                if (sampleHeadersEndInt - pos < 8)
                    return false;
                var meta = new UnityAudioSampleMetadata();
                meta.Read(BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(pos, 8)));
                pos += 8;
                if (meta.HasAnyChunks)
                {
                    bool moreChunks = true;
                    while (moreChunks)
                    {
                        if (sampleHeadersEndInt - pos < 4)
                            return false;
                        uint rawChunk = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4));
                        pos += 4;
                        moreChunks = (rawChunk & 1) == 1;
                        uint chunkSize = (rawChunk >> 1) & 0xFFFFFF;
                        uint chunkType = (rawChunk >> 25) & 0x7F;
                        if (chunkSize > (uint)(sampleHeadersEndInt - pos))
                            return false;
                        ReadOnlySpan<byte> chunkSpan = data.Slice(pos, (int)chunkSize);
                        pos += (int)chunkSize;
                        meta.Chunks.Add(new UnityAudioChunk(chunkType, chunkSpan.ToArray()));

                        if (chunkType == 2 && chunkSpan.Length >= 4)
                        {
                            meta.FrequencyId = BinaryPrimitives.ReadUInt32LittleEndian(chunkSpan);
                        }
                        else if (chunkType == 1 && chunkSpan.Length >= 1)
                        {
                            meta.NumChannels = chunkSpan[0];
                            meta.IsStereo = meta.NumChannels == 2;
                        }
                    }
                }
                sampleMetadatas.Add(meta);
            }

            activeSample = sampleMetadatas[subsoundIndex];
            if (activeSample.NumChannels <= 0 || activeSample.NumChannels > 16 || activeSample.Frequency <= 0)
                return false;

            long sampleOffset64 = audioDataStart + activeSample.DataOffset;
            long nextDataOffset = (subsoundIndex + 1 < sampleMetadatas.Count)
                ? sampleMetadatas[subsoundIndex + 1].DataOffset
                : sizeOfData;
            long sampleSize64 = nextDataOffset - activeSample.DataOffset;

            if (sampleOffset64 < 0
                || sampleOffset64 > int.MaxValue
                || sampleSize64 <= 0
                || sampleSize64 > int.MaxValue
                || sampleOffset64 > containerData.Length - sampleSize64)
            {
                return false;
            }

            sampleOffset = (int)sampleOffset64;
            sampleSize = (int)sampleSize64;
            return true;
        }

        private static void DecodeImaAdpcmInterleaved(ReadOnlySpan<byte> sampleBytes, int sampleCount, int channels, Span<byte> pcmBytes)
        {
            int totalSamples = sampleCount * channels;
            int numFrames = (sampleCount + 63) / 64;
            int blockStride = 36 * channels;
            int headerBytes = 4 * channels;

            Span<int> hist = stackalloc int[channels];
            Span<int> stepIndex = stackalloc int[channels];
            hist.Clear();
            stepIndex.Clear();

            for (int j = 0; j < numFrames; j++)
            {
                int blockStart = blockStride * j;
                if (blockStart >= sampleBytes.Length)
                    break;

                int samplesInFrame = Math.Min(64, sampleCount - j * 64);

                for (int i = 0; i < channels; i++)
                {
                    int headerOffset = blockStart + 4 * i;
                    if (headerOffset + 2 < sampleBytes.Length)
                    {
                        hist[i] = (short)(sampleBytes[headerOffset] | (sampleBytes[headerOffset + 1] << 8));
                        stepIndex[i] = sampleBytes[headerOffset + 2];
                        if (stepIndex[i] < 0) stepIndex[i] = 0;
                        if (stepIndex[i] > 88) stepIndex[i] = 88;
                    }

                    int outIdx = j * 64 * channels + i;
                    if (outIdx < totalSamples)
                    {
                        WritePcmSample(pcmBytes, outIdx, (short)hist[i]);
                    }
                }

                for (int k = 1; k < samplesInFrame; k++)
                {
                    int groupOffset = blockStart + headerBytes + headerBytes * ((k - 1) / 8);
                    int byteInWord = ((k - 1) % 8) / 2;
                    bool highNibble = ((k - 1) % 2) == 1;

                    for (int i = 0; i < channels; i++)
                    {
                        int byteOffset = groupOffset + 4 * i + byteInWord;
                        if (byteOffset < sampleBytes.Length)
                        {
                            int b = sampleBytes[byteOffset];
                            int nibble = highNibble ? ((b >> 4) & 0xF) : (b & 0xF);

                            int step = ADPCMTable[stepIndex[i]];
                            int delta = step >> 3;
                            if ((nibble & 1) != 0) delta += step >> 2;
                            if ((nibble & 2) != 0) delta += step >> 1;
                            if ((nibble & 4) != 0) delta += step;
                            if ((nibble & 8) != 0) delta = -delta;

                            int newHist = hist[i] + delta;
                            if (newHist < -32768) newHist = -32768;
                            if (newHist > 32767) newHist = 32767;

                            hist[i] = newHist;
                            stepIndex[i] += IMA_IndexTable[nibble];
                            if (stepIndex[i] < 0) stepIndex[i] = 0;
                            if (stepIndex[i] > 88) stepIndex[i] = 88;

                            int outIdx = (j * 64 + k) * channels + i;
                            if (outIdx < totalSamples)
                            {
                                WritePcmSample(pcmBytes, outIdx, (short)hist[i]);
                            }
                        }
                    }
                }
            }
        }

        private static void DecodeImaAdpcmMono(ReadOnlySpan<byte> sampleBytes, int sampleCount, Span<byte> pcmBytes)
        {
            int numFrames = (sampleCount + 63) / 64;
            int outIdx = 0;

            for (int i = 0; i < numFrames; i++)
            {
                int blockStart = 36 * i;
                if (blockStart + 2 >= sampleBytes.Length) break;

                int samplesInFrame = Math.Min(64, sampleCount - i * 64);

                int hist = (short)(sampleBytes[blockStart] | (sampleBytes[blockStart + 1] << 8));
                int stepIndex = sampleBytes[blockStart + 2];
                if (stepIndex < 0) stepIndex = 0;
                if (stepIndex > 88) stepIndex = 88;

                if (outIdx < sampleCount)
                {
                    WritePcmSample(pcmBytes, outIdx++, (short)hist);
                }

                for (int j = 1; j < samplesInFrame; j++)
                {
                    int byteOffset = blockStart + 4 + (j - 1) / 2;
                    if (byteOffset < sampleBytes.Length)
                    {
                        int b = sampleBytes[byteOffset];
                        int nibble = ((j - 1) % 2 == 1) ? ((b >> 4) & 0xF) : (b & 0xF);

                        int step = ADPCMTable[stepIndex];
                        int delta = step >> 3;
                        if ((nibble & 1) != 0) delta += step >> 2;
                        if ((nibble & 2) != 0) delta += step >> 1;
                        if ((nibble & 4) != 0) delta += step;
                        if ((nibble & 8) != 0) delta = -delta;

                        hist += delta;
                        if (hist < -32768) hist = -32768;
                        if (hist > 32767) hist = 32767;

                        stepIndex += IMA_IndexTable[nibble];
                        if (stepIndex < 0) stepIndex = 0;
                        if (stepIndex > 88) stepIndex = 88;

                        if (outIdx < sampleCount)
                        {
                            WritePcmSample(pcmBytes, outIdx++, (short)hist);
                        }
                    }
                }
            }
        }

        private static void DecodeFadpcm(ReadOnlySpan<byte> sampleBytes, int numBlocks, int channels, int totalSamples, Span<byte> pcmBytes)
        {
            Span<int> prev1 = stackalloc int[channels];
            Span<int> prev2 = stackalloc int[channels];
            prev1.Clear();
            prev2.Clear();

            for (int i = 0; i < numBlocks; i++)
            {
                int ch = i % channels;
                int blockStart = i * 140;
                if (blockStart + 12 > sampleBytes.Length) break;

                uint num3 = ReadUInt32LE(sampleBytes, blockStart + 0);
                uint num4 = ReadUInt32LE(sampleBytes, blockStart + 4);
                prev1[ch] = ReadInt16LE(sampleBytes, blockStart + 8);
                prev2[ch] = ReadInt16LE(sampleBytes, blockStart + 10);

                int outBase = (i / channels) * 256 * channels + ch;

                for (int j = 0; j < 8; j++)
                {
                    int coefIndex = (int)((num3 >> (j * 4)) & 0xF) % 7;
                    int scale = (int)((num4 >> (j * 4)) & 0xF);
                    int coef1 = FadpcmCoefs[coefIndex, 0];
                    int coef2 = FadpcmCoefs[coefIndex, 1];
                    int shift = 22 - scale;

                    for (int k = 0; k < 4; k++)
                    {
                        int byteOffset = blockStart + 12 + 16 * j + 4 * k;
                        if (byteOffset + 4 > sampleBytes.Length) continue;

                        uint packedNibbles = ReadUInt32LE(sampleBytes, byteOffset);

                        for (int l = 0; l < 8; l++)
                        {
                            int nibble = (int)((packedNibbles >> (l * 4)) & 0xF);
                            int sampleVal = (nibble << 28) >> shift;

                            int predicted = (sampleVal - prev2[ch] * coef2 + prev1[ch] * coef1) >> 6;

                            if (predicted < -32768) predicted = -32768;
                            else if (predicted > 32767) predicted = 32767;

                            short finalSample = (short)predicted;

                            int outIdx = outBase + (j * 32 + k * 8 + l) * channels;
                            if (outIdx < totalSamples)
                            {
                                WritePcmSample(pcmBytes, outIdx, finalSample);
                            }

                            prev2[ch] = prev1[ch];
                            prev1[ch] = finalSample;
                        }
                    }
                }
            }
        }

        private static List<short>[] ParseDspCoefficients(byte[] chunkData, int channels)
        {
            var list = new List<short>[channels];
            for (int i = 0; i < channels; i++)
            {
                list[i] = new List<short>();
            }

            int offset = 0;
            for (int i = 0; i < channels; i++)
            {
                for (int j = 0; j < 16; j++)
                {
                    if (offset + 2 <= chunkData.Length)
                    {
                        short val = (short)((chunkData[offset] << 8) | chunkData[offset + 1]);
                        list[i].Add(val);
                        offset += 2;
                    }
                }
                offset += 14;
            }
            return list;
        }

        private static void DecodeGcadpcm(ReadOnlySpan<byte> sampleBytes, int sampleCount, int channels, List<short>[] dspCoeffs, Span<byte> pcmBytes, int totalSamples)
        {
            int framesPerChannel = (int)Math.Ceiling((double)sampleCount / 14.0);

            Span<short> yn1 = stackalloc short[channels];
            Span<short> yn2 = stackalloc short[channels];
            yn1.Clear();
            yn2.Clear();

            for (int f = 0; f < framesPerChannel; f++)
            {
                for (int c = 0; c < channels; c++)
                {
                    int blockStart = 8 * (f * channels + c);
                    if (blockStart >= sampleBytes.Length) break;

                    byte header = sampleBytes[blockStart];
                    int scale = 1 << (header & 0xF);
                    int coefIndex = header >> 4;

                    if (c >= dspCoeffs.Length || coefIndex * 2 + 1 >= dspCoeffs[c].Count) continue;

                    short coef1 = dspCoeffs[c][coefIndex * 2];
                    short coef2 = dspCoeffs[c][coefIndex * 2 + 1];

                    int sampleIdx = f * 14;
                    int limit = Math.Min(14, sampleCount - sampleIdx);

                    int dataOffset = blockStart + 1;

                    for (int s = 0; s < limit; s++)
                    {
                        int byteOffset = dataOffset + s / 2;
                        if (byteOffset >= sampleBytes.Length) break;

                        byte b = sampleBytes[byteOffset];
                        int nibble = (s % 2 == 0) ? GetHighNibbleSigned(b) : GetLowNibbleSigned(b);

                        int sampleVal = (nibble * scale) << 11;
                        int predicted = (sampleVal + 1024 + coef1 * yn1[c] + coef2 * yn2[c]) >> 11;

                        if (predicted < -32768) predicted = -32768;
                        else if (predicted > 32767) predicted = 32767;

                        short finalSample = (short)predicted;
                        yn2[c] = yn1[c];
                        yn1[c] = finalSample;

                        int outIdx = (f * 14 + s) * channels + c;
                        if (outIdx < totalSamples)
                        {
                            WritePcmSample(pcmBytes, outIdx, finalSample);
                        }
                    }
                }
            }
        }

        private static int GetHighNibbleSigned(byte value)
        {
            int nibble = (value >> 4) & 0xF;
            return (nibble >= 8) ? (nibble - 16) : nibble;
        }

        private static int GetLowNibbleSigned(byte value)
        {
            int nibble = value & 0xF;
            return (nibble >= 8) ? (nibble - 16) : nibble;
        }

        private static ushort ReadUInt16LE(ReadOnlySpan<byte> data, int offset) =>
            BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));

        private static short ReadInt16LE(ReadOnlySpan<byte> data, int offset) =>
            BinaryPrimitives.ReadInt16LittleEndian(data.Slice(offset, 2));

        private static uint ReadUInt32LE(ReadOnlySpan<byte> data, int offset) =>
            BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));

        private static bool IsOggContainer(byte[]? data)
        {
            return data != null
                && data.Length >= 28
                && data[0] == (byte)'O'
                && data[1] == (byte)'g'
                && data[2] == (byte)'g'
                && data[3] == (byte)'S';
        }

        private static bool IsRiffWaveContainer(byte[]? data)
        {
            return data != null
                && data.Length >= 44
                && data[0] == (byte)'R'
                && data[1] == (byte)'I'
                && data[2] == (byte)'F'
                && data[3] == (byte)'F'
                && data[8] == (byte)'W'
                && data[9] == (byte)'A'
                && data[10] == (byte)'V'
                && data[11] == (byte)'E';
        }

        private static byte[]? DecodeRiffWaveToPcmWav(byte[] data)
        {
            int pos = 12;
            ushort formatTag = 0;
            int channels = 0;
            int sampleRate = 0;
            int blockAlign = 0;
            int samplesPerBlock = 0;
            uint factSampleLength = 0;
            int dataOffset = -1;
            int dataLength = 0;

            while (pos + 8 <= data.Length)
            {
                uint chunkId = ReadUInt32LE(data, pos);
                uint chunkSize = ReadUInt32LE(data, pos + 4);
                int payloadOffset = pos + 8;
                int available = data.Length - payloadOffset;
                int effectiveSize = (int)Math.Min(chunkSize, (uint)Math.Max(0, available));

                // "fmt "
                if (chunkId == 0x20746D66u && effectiveSize >= 16)
                {
                    formatTag = ReadUInt16LE(data, payloadOffset);
                    channels = ReadUInt16LE(data, payloadOffset + 2);
                    sampleRate = (int)ReadUInt32LE(data, payloadOffset + 4);
                    blockAlign = ReadUInt16LE(data, payloadOffset + 12);
                    if (effectiveSize >= 20)
                    {
                        ushort cbSize = ReadUInt16LE(data, payloadOffset + 16);
                        if (cbSize >= 2)
                        {
                            samplesPerBlock = ReadUInt16LE(data, payloadOffset + 18);
                        }
                    }
                }
                // "fact"
                else if (chunkId == 0x74636166u && effectiveSize >= 4)
                {
                    factSampleLength = ReadUInt32LE(data, payloadOffset);
                }
                // "data"
                else if (chunkId == 0x61746164u)
                {
                    dataOffset = payloadOffset;
                    dataLength = effectiveSize;
                }

                long nextPos = (long)payloadOffset + chunkSize + (chunkSize & 1u);
                if (nextPos <= pos || nextPos > data.Length)
                {
                    break;
                }
                pos = (int)nextPos;
            }

            if (channels <= 0 || channels > 16 || sampleRate <= 0 || dataOffset < 0 || dataLength <= 0)
            {
                return null;
            }

            if (formatTag == 1 || formatTag == 3 || formatTag == 0xFFFE)
            {
                var copy = new byte[data.Length];
                Buffer.BlockCopy(data, 0, copy, 0, data.Length);
                return copy;
            }

            if (formatTag == 0x0011)
            {
                return DecodeWavImaAdpcmToWav(data, dataOffset, dataLength, sampleRate, channels, blockAlign, samplesPerBlock, factSampleLength);
            }

            return null;
        }

        private static byte[]? DecodeWavImaAdpcmToWav(
            ReadOnlySpan<byte> data,
            int dataOffset,
            int dataLength,
            int sampleRate,
            int channels,
            int blockAlign,
            int declaredSamplesPerBlock,
            uint factSampleLength)
        {
            int headerBytes = 4 * channels;
            if (blockAlign < headerBytes)
            {
                return null;
            }

            int payloadBytesPerBlock = blockAlign - headerBytes;
            int maxSamplesPerBlock = 1 + (payloadBytesPerBlock * 2) / channels;
            int samplesPerBlock = declaredSamplesPerBlock > 0 && declaredSamplesPerBlock <= maxSamplesPerBlock
                ? declaredSamplesPerBlock
                : maxSamplesPerBlock;
            if (samplesPerBlock <= 0)
            {
                return null;
            }

            int blockCount = (dataLength + blockAlign - 1) / blockAlign;
            if (blockCount <= 0)
            {
                return null;
            }

            long totalFrames = (long)blockCount * samplesPerBlock;
            if (factSampleLength > 0 && factSampleLength < totalFrames)
            {
                totalFrames = factSampleLength;
            }

            long totalSamples = totalFrames * channels;
            if (totalFrames <= 0 || !TryAllocateWavBuffer(totalSamples, sampleRate, channels, out var wavBytes))
            {
                return null;
            }

            Span<byte> pcmBytes = wavBytes.AsSpan(44);
            Span<int> predictor = stackalloc int[channels];
            Span<int> stepIndex = stackalloc int[channels];
            predictor.Clear();
            stepIndex.Clear();
            int dataEnd = dataOffset + dataLength;
            int targetFrames = (int)totalFrames;

            for (int blockIndex = 0; blockIndex < blockCount; blockIndex++)
            {
                int frameBase = blockIndex * samplesPerBlock;
                if (frameBase >= targetFrames)
                {
                    break;
                }

                int blockStart = dataOffset + blockIndex * blockAlign;
                int blockEnd = Math.Min(dataEnd, blockStart + blockAlign);
                if (blockStart + headerBytes > blockEnd)
                {
                    break;
                }

                int framesInBlock = Math.Min(samplesPerBlock, targetFrames - frameBase);
                for (int ch = 0; ch < channels; ch++)
                {
                    int hOff = blockStart + ch * 4;
                    predictor[ch] = ReadInt16LE(data, hOff);
                    stepIndex[ch] = Math.Clamp((int)data[hOff + 2], 0, 88);
                    WritePcmSample(pcmBytes, frameBase * channels + ch, (short)predictor[ch]);
                }

                int src = blockStart + headerBytes;
                int decodedFrames = 1;
                while (decodedFrames < framesInBlock && src < blockEnd)
                {
                    int groupFrames = Math.Min(8, framesInBlock - decodedFrames);
                    for (int ch = 0; ch < channels; ch++)
                    {
                        for (int b = 0; b < 4; b++)
                        {
                            if (src >= blockEnd)
                            {
                                break;
                            }

                            byte packed = data[src++];
                            int sampleInGroup0 = b * 2;
                            if (sampleInGroup0 < groupFrames)
                            {
                                short s0 = StepImaAdpcm(packed & 0xF, ref predictor[ch], ref stepIndex[ch]);
                                WritePcmSample(pcmBytes, (frameBase + decodedFrames + sampleInGroup0) * channels + ch, s0);
                            }

                            int sampleInGroup1 = sampleInGroup0 + 1;
                            if (sampleInGroup1 < groupFrames)
                            {
                                short s1 = StepImaAdpcm((packed >> 4) & 0xF, ref predictor[ch], ref stepIndex[ch]);
                                WritePcmSample(pcmBytes, (frameBase + decodedFrames + sampleInGroup1) * channels + ch, s1);
                            }
                        }
                    }

                    decodedFrames += 8;
                }
            }

            return wavBytes;
        }

        private static short StepImaAdpcm(int nibble, ref int predictor, ref int stepIndex)
        {
            int step = ADPCMTable[stepIndex];
            int delta = step >> 3;
            if ((nibble & 1) != 0) delta += step >> 2;
            if ((nibble & 2) != 0) delta += step >> 1;
            if ((nibble & 4) != 0) delta += step;
            if ((nibble & 8) != 0) delta = -delta;

            predictor = Math.Clamp(predictor + delta, short.MinValue, short.MaxValue);
            stepIndex = Math.Clamp(stepIndex + IMA_IndexTable[nibble], 0, 88);
            return (short)predictor;
        }

        private static bool TryAllocateWavBuffer(long totalSamples, int sampleRate, int channels, out byte[] wavBytes)
        {
            wavBytes = Array.Empty<byte>();
            if (totalSamples <= 0 || totalSamples > MaxPcmSamples)
                return false;

            long dataLength64 = totalSamples * 2L;
            if (dataLength64 <= 0 || dataLength64 > int.MaxValue - 44)
                return false;

            int dataLength = (int)dataLength64;
            wavBytes = new byte[44 + dataLength];
            WriteWavHeader(wavBytes, dataLength, sampleRate, channels);
            return true;
        }

        private static void WritePcmSample(Span<byte> pcmBytes, int sampleIndex, short sample)
        {
            BinaryPrimitives.WriteInt16LittleEndian(pcmBytes.Slice(sampleIndex * 2, 2), sample);
        }

        private static void WriteWavHeader(Span<byte> wavBytes, int dataLength, int sampleRate, int channels)
        {
            wavBytes[0] = (byte)'R'; wavBytes[1] = (byte)'I'; wavBytes[2] = (byte)'F'; wavBytes[3] = (byte)'F';
            BinaryPrimitives.WriteUInt32LittleEndian(wavBytes.Slice(4, 4), (uint)(dataLength + 36));
            wavBytes[8] = (byte)'W'; wavBytes[9] = (byte)'A'; wavBytes[10] = (byte)'V'; wavBytes[11] = (byte)'E';
            wavBytes[12] = (byte)'f'; wavBytes[13] = (byte)'m'; wavBytes[14] = (byte)'t'; wavBytes[15] = (byte)' ';
            BinaryPrimitives.WriteUInt32LittleEndian(wavBytes.Slice(16, 4), 16u);
            BinaryPrimitives.WriteUInt16LittleEndian(wavBytes.Slice(20, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(wavBytes.Slice(22, 2), (ushort)channels);
            BinaryPrimitives.WriteUInt32LittleEndian(wavBytes.Slice(24, 4), (uint)sampleRate);
            BinaryPrimitives.WriteUInt32LittleEndian(wavBytes.Slice(28, 4), (uint)(sampleRate * channels * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(wavBytes.Slice(32, 2), (ushort)(channels * 2));
            BinaryPrimitives.WriteUInt16LittleEndian(wavBytes.Slice(34, 2), 16);
            wavBytes[36] = (byte)'d'; wavBytes[37] = (byte)'a'; wavBytes[38] = (byte)'t'; wavBytes[39] = (byte)'a';
            BinaryPrimitives.WriteUInt32LittleEndian(wavBytes.Slice(40, 4), (uint)dataLength);
        }

        private sealed class ResourceReaderReadSessionStream : Stream
        {
            private const int ReadAheadBufferSize = 64 * 1024;

            private ResourceReader.ReadSession? _session;
            private readonly long _length;
            private long _position;
            private byte[]? _buffer;
            private long _bufferStart;
            private int _bufferCount;
            private bool _disposed;

            public ResourceReaderReadSessionStream(ResourceReader resource)
            {
                _session = resource.OpenReadSession();
                _length = _session.Size;
                _buffer = ArrayPool<byte>.Shared.Rent(ReadAheadBufferSize);
            }

            public override bool CanRead => !_disposed;
            public override bool CanSeek => !_disposed;
            public override bool CanWrite => false;
            public override long Length => _length;

            public override long Position
            {
                get => _position;
                set
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (value < 0 || value > _length)
                    {
                        throw new ArgumentOutOfRangeException(nameof(value));
                    }

                    _position = value;
                }
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                return Read(buffer.AsSpan(offset, count));
            }

            public override int Read(Span<byte> destination)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (destination.IsEmpty || _position >= _length)
                {
                    return 0;
                }

                var session = _session!;
                byte[] cache = _buffer!;
                int remaining = (int)Math.Min(destination.Length, _length - _position);
                int totalRead = 0;

                while (totalRead < remaining)
                {
                    if (_bufferCount > 0 && _position >= _bufferStart && _position < _bufferStart + _bufferCount)
                    {
                        int cacheOffset = (int)(_position - _bufferStart);
                        int copyCount = Math.Min(_bufferCount - cacheOffset, remaining - totalRead);
                        cache.AsSpan(cacheOffset, copyCount).CopyTo(destination.Slice(totalRead, copyCount));
                        _position += copyCount;
                        totalRead += copyCount;
                        continue;
                    }

                    int need = remaining - totalRead;
                    if (need >= cache.Length)
                    {
                        int got = session.ReadSegment(_position, cache, 0, cache.Length);
                        if (got <= 0)
                        {
                            break;
                        }

                        cache.AsSpan(0, got).CopyTo(destination.Slice(totalRead, got));
                        _bufferStart = _position;
                        _bufferCount = got;
                        _position += got;
                        totalRead += got;
                    }
                    else
                    {
                        int toFill = (int)Math.Min(cache.Length, _length - _position);
                        int got = session.ReadSegment(_position, cache, 0, toFill);
                        if (got <= 0)
                        {
                            break;
                        }

                        _bufferStart = _position;
                        _bufferCount = got;
                        int copyCount = Math.Min(got, need);
                        cache.AsSpan(0, copyCount).CopyTo(destination.Slice(totalRead, copyCount));
                        _position += copyCount;
                        totalRead += copyCount;
                    }
                }

                return totalRead;
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                long target = origin switch
                {
                    SeekOrigin.Begin => offset,
                    SeekOrigin.Current => _position + offset,
                    SeekOrigin.End => _length + offset,
                    _ => throw new ArgumentOutOfRangeException(nameof(origin))
                };

                if (target < 0 || target > _length)
                {
                    throw new IOException("Seek position is outside audio resource bounds.");
                }

                _position = target;
                return _position;
            }

            public override void Flush()
            {
            }

            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (!_disposed)
                {
                    _disposed = true;
                    if (disposing)
                    {
                        byte[]? cache = _buffer;
                        _buffer = null;
                        _bufferCount = 0;
                        if (cache != null)
                        {
                            ArrayPool<byte>.Shared.Return(cache);
                        }

                        _session?.Dispose();
                        _session = null;
                    }
                }

                base.Dispose(disposing);
            }
        }

        private sealed class OwnedAudioPcmStream : IAudioPcmStream
        {
            private IAudioPcmStream? _inner;
            private IDisposable? _owner;
            private bool _disposed;

            public OwnedAudioPcmStream(IAudioPcmStream inner, IDisposable owner)
            {
                _inner = inner;
                _owner = owner;
            }

            public int SampleRate => _inner?.SampleRate ?? 0;
            public int Channels => _inner?.Channels ?? 0;
            public long TotalFrames => _inner?.TotalFrames ?? 0;
            public long PositionFrames => _inner?.PositionFrames ?? 0;
            public bool CanSeek => !_disposed && (_inner?.CanSeek ?? false);
            public bool HasLoop => _inner?.HasLoop ?? false;
            public long LoopStartFrame => _inner?.LoopStartFrame ?? 0;
            public long LoopEndFrame => _inner?.LoopEndFrame ?? 0;

            public int ReadFrames(Span<short> interleavedPcm16)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _inner!.ReadFrames(interleavedPcm16);
            }

            public bool TrySeekFrame(long frameIndex)
            {
                return !_disposed && _inner!.TrySeekFrame(frameIndex);
            }

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                var inner = _inner;
                _inner = null;
                var owner = _owner;
                _owner = null;
                try
                {
                    inner?.Dispose();
                }
                finally
                {
                    owner?.Dispose();
                }
            }
        }

        private sealed class TempFileAudioPcmStream : IAudioPcmStream
        {
            private IAudioPcmStream? _inner;
            private readonly string _tempPath;
            private readonly bool _hasLoop;
            private readonly long _loopStartFrame;
            private readonly long _loopEndFrame;
            private readonly long _fallbackTotalFrames;
            private bool _disposed;

            public TempFileAudioPcmStream(
                IAudioPcmStream inner,
                string tempPath,
                bool hasLoop,
                long loopStartFrame,
                long loopEndFrame,
                long fallbackTotalFrames = 0)
            {
                _inner = inner;
                _tempPath = tempPath;
                _hasLoop = hasLoop && loopEndFrame >= loopStartFrame;
                _loopStartFrame = _hasLoop ? loopStartFrame : 0;
                _loopEndFrame = _hasLoop ? loopEndFrame : 0;
                _fallbackTotalFrames = Math.Max(0L, fallbackTotalFrames);
            }

            public int SampleRate => _inner?.SampleRate ?? 0;
            public int Channels => _inner?.Channels ?? 0;
            public long TotalFrames
            {
                get
                {
                    long innerTotal = _inner?.TotalFrames ?? 0;
                    return innerTotal > 0 ? innerTotal : _fallbackTotalFrames;
                }
            }
            public long PositionFrames => _inner?.PositionFrames ?? 0;
            public bool CanSeek => !_disposed && (_inner?.CanSeek ?? false);
            public bool HasLoop => _hasLoop;
            public long LoopStartFrame => _loopStartFrame;
            public long LoopEndFrame => _loopEndFrame;

            public int ReadFrames(Span<short> interleavedPcm16)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _inner!.ReadFrames(interleavedPcm16);
            }

            public bool TrySeekFrame(long frameIndex)
            {
                return !_disposed && _inner!.TrySeekFrame(frameIndex);
            }

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                var inner = _inner;
                _inner = null;
                try
                {
                    inner?.Dispose();
                }
                finally
                {
                    MediaTempFiles.TryDeleteNow(_tempPath);
                }
            }
        }

        private sealed class Fsb5SamplePcmStream : IAudioPcmStream
        {
            private const int PcmScratchBytes = 65520;

            private readonly Stream _stream;
            private readonly bool _leaveOpen;
            private readonly UnityAudioCodec _codec;
            private readonly long _dataOffset;
            private readonly long _dataSize;
            private readonly int _sourceChannels;
            private readonly int _outputChannels;
            private readonly int _sampleRate;
            private readonly long _totalFrames;
            private readonly bool _downmixToStereo;
            private readonly bool _hasLoop;
            private readonly long _loopStartFrame;
            private readonly long _loopEndFrame;
            private readonly int _bytesPerSample;
            private readonly int _framesPerBlock;
            private readonly int _encodedBlockBytes;
            private readonly short[]? _dspCoeffs;
            private readonly short[]? _gcYn1;
            private readonly short[]? _gcYn2;

            private byte[]? _inputScratch;
            private short[]? _blockPcm;
            private int _blockFrameOffset;
            private int _blockFrameCount;
            private long _nextBlockIndex;
            private long _positionFrames;
            private bool _disposed;

            private Fsb5SamplePcmStream(
                Stream stream,
                bool leaveOpen,
                UnityAudioCodec codec,
                long dataOffset,
                long dataSize,
                int sourceChannels,
                int outputChannels,
                int sampleRate,
                long totalFrames,
                bool downmixToStereo,
                bool hasLoop,
                long loopStartFrame,
                long loopEndFrame,
                int bytesPerSample,
                int framesPerBlock,
                int encodedBlockBytes,
                short[]? dspCoeffs)
            {
                _stream = stream;
                _leaveOpen = leaveOpen;
                _codec = codec;
                _dataOffset = dataOffset;
                _dataSize = dataSize;
                _sourceChannels = sourceChannels;
                _outputChannels = outputChannels;
                _sampleRate = sampleRate;
                _totalFrames = totalFrames;
                _downmixToStereo = downmixToStereo;
                _hasLoop = hasLoop;
                _loopStartFrame = loopStartFrame;
                _loopEndFrame = loopEndFrame;
                _bytesPerSample = bytesPerSample;
                _framesPerBlock = framesPerBlock;
                _encodedBlockBytes = encodedBlockBytes;
                _dspCoeffs = dspCoeffs;

                if (codec == UnityAudioCodec.Gcadpcm)
                {
                    _gcYn1 = new short[sourceChannels];
                    _gcYn2 = new short[sourceChannels];
                }

                int inRent = framesPerBlock > 0 ? Math.Max(encodedBlockBytes, 64) : Math.Max(PcmScratchBytes, sourceChannels * Math.Max(1, bytesPerSample));
                _inputScratch = ArrayPool<byte>.Shared.Rent(inRent);
                if (framesPerBlock > 0)
                {
                    _blockPcm = ArrayPool<short>.Shared.Rent(framesPerBlock * sourceChannels);
                }

                if (_stream.CanSeek)
                {
                    _stream.Position = _dataOffset;
                }
            }

            public int SampleRate => _sampleRate;
            public int Channels => _outputChannels;
            public long TotalFrames => _totalFrames;
            public long PositionFrames => _positionFrames;
            public bool CanSeek => !_disposed && _stream.CanSeek;
            public bool HasLoop => _hasLoop;
            public long LoopStartFrame => _loopStartFrame;
            public long LoopEndFrame => _loopEndFrame;

            public static bool TryOpen(
                Stream stream,
                bool leaveOpen,
                UnityAudioCodec codec,
                UnityAudioSampleMetadata sample,
                long dataOffset,
                long dataSize,
                bool downmixToStereo,
                out Fsb5SamplePcmStream? pcmStream,
                out string? error)
            {
                pcmStream = null;
                error = null;

                int channels = sample.NumChannels;
                int sampleRate = sample.Frequency;
                if (channels <= 0 || channels > 16 || sampleRate <= 0 || dataSize <= 0)
                {
                    error = "FSB5 subsound has invalid audio format or empty payload.";
                    return false;
                }

                bool hasLoop = Fsb5VorbisReconstructor.TryGetLoopPoints(sample, out uint loopStart, out uint loopEnd);
                bool doDownmix = downmixToStereo && channels > 2;
                int outChannels = doDownmix ? 2 : channels;

                int bytesPerSample = 0;
                int framesPerBlock = 0;
                int encodedBlockBytes = 0;
                long totalFrames = 0;
                short[]? dspCoeffs = null;

                switch (codec)
                {
                    case UnityAudioCodec.Pcm8:
                    case UnityAudioCodec.Pcm16:
                    case UnityAudioCodec.Pcm24:
                    case UnityAudioCodec.Pcm32:
                    case UnityAudioCodec.PcmFloat:
                        bytesPerSample = codec switch
                        {
                            UnityAudioCodec.Pcm8 => 1,
                            UnityAudioCodec.Pcm16 => 2,
                            UnityAudioCodec.Pcm24 => 3,
                            _ => 4
                        };
                        long physicalFrames = dataSize / (channels * bytesPerSample);
                        totalFrames = sample.SampleCount > 0 ? Math.Min(sample.SampleCount, physicalFrames) : physicalFrames;
                        break;

                    case UnityAudioCodec.ImaAdpcm:
                        framesPerBlock = 64;
                        encodedBlockBytes = 36 * channels;
                        long imaBlocks = (dataSize + encodedBlockBytes - 1L) / encodedBlockBytes;
                        long imaMaxFrames = imaBlocks * 64L;
                        totalFrames = sample.SampleCount > 0 ? Math.Min(sample.SampleCount, imaMaxFrames) : (dataSize / encodedBlockBytes) * 64L;
                        break;

                    case UnityAudioCodec.Fadpcm:
                        framesPerBlock = 256;
                        encodedBlockBytes = 140 * channels;
                        long fadBlocks = dataSize / encodedBlockBytes;
                        if (fadBlocks <= 0)
                        {
                            error = "FSB5 FADPCM subsound contains zero complete frames.";
                            return false;
                        }
                        totalFrames = sample.SampleCount > 0 ? Math.Min(sample.SampleCount, fadBlocks * 256L) : fadBlocks * 256L;
                        break;

                    case UnityAudioCodec.Gcadpcm:
                        UnityAudioChunk? coeffChunk = sample.Chunks.Find(c => c.ChunkType == 7);
                        if (coeffChunk == null || coeffChunk.Data == null || coeffChunk.Data.Length < 2)
                        {
                            error = "FSB5 GCADPCM subsound is missing DSP coefficient chunk.";
                            return false;
                        }
                        framesPerBlock = 14;
                        encodedBlockBytes = 8 * channels;
                        long gcBlocks = (dataSize + encodedBlockBytes - 1L) / encodedBlockBytes;
                        long gcMaxFrames = gcBlocks * 14L;
                        totalFrames = sample.SampleCount > 0 ? Math.Min(sample.SampleCount, gcMaxFrames) : (dataSize / encodedBlockBytes) * 14L;
                        dspCoeffs = ParseFlatDspCoefficients(coeffChunk.Data, channels);
                        break;

                    default:
                        error = $"FSB5 codec '{codec}' is not supported by Fsb5SamplePcmStream.";
                        return false;
                }

                if (totalFrames <= 0)
                {
                    error = $"FSB5 {codec} subsound contains zero audio frames.";
                    return false;
                }

                if (hasLoop)
                {
                    if (loopStart >= totalFrames || loopEnd < loopStart)
                    {
                        hasLoop = false;
                        loopStart = 0;
                        loopEnd = 0;
                    }
                    else if (loopEnd >= totalFrames)
                    {
                        loopEnd = (uint)(totalFrames - 1);
                    }
                }

                pcmStream = new Fsb5SamplePcmStream(
                    stream,
                    leaveOpen,
                    codec,
                    dataOffset,
                    dataSize,
                    channels,
                    outChannels,
                    sampleRate,
                    totalFrames,
                    doDownmix,
                    hasLoop,
                    loopStart,
                    loopEnd,
                    bytesPerSample,
                    framesPerBlock,
                    encodedBlockBytes,
                    dspCoeffs);
                return true;
            }

            public int ReadFrames(Span<short> interleavedPcm16)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                int maxFrames = interleavedPcm16.Length / _outputChannels;
                if (maxFrames <= 0 || _positionFrames >= _totalFrames)
                {
                    return 0;
                }

                int remainingCaller = (int)Math.Min(maxFrames, _totalFrames - _positionFrames);
                if (_framesPerBlock == 0)
                {
                    return ReadPcmFrames(interleavedPcm16, remainingCaller);
                }

                int framesWritten = 0;
                short[] blockBuf = _blockPcm!;
                while (framesWritten < remainingCaller && _positionFrames < _totalFrames)
                {
                    if (_blockFrameOffset < _blockFrameCount)
                    {
                        int available = _blockFrameCount - _blockFrameOffset;
                        int take = Math.Min(available, remainingCaller - framesWritten);
                        WriteOutputFrames(
                            blockBuf.AsSpan(_blockFrameOffset * _sourceChannels, take * _sourceChannels),
                            take,
                            interleavedPcm16.Slice(framesWritten * _outputChannels, take * _outputChannels));
                        _blockFrameOffset += take;
                        framesWritten += take;
                        _positionFrames += take;
                        continue;
                    }

                    if (!DecodeNextBlock())
                    {
                        break;
                    }
                }

                return framesWritten;
            }

            public bool TrySeekFrame(long frameIndex)
            {
                if (_disposed || !_stream.CanSeek || frameIndex < 0)
                {
                    return false;
                }

                long target = Math.Min(frameIndex, _totalFrames);
                if (_framesPerBlock == 0)
                {
                    int srcFrameBytes = _sourceChannels * _bytesPerSample;
                    _stream.Position = _dataOffset + target * srcFrameBytes;
                    _positionFrames = target;
                    return true;
                }

                long targetBlock = target / _framesPerBlock;
                int offsetInBlock = (int)(target % _framesPerBlock);

                if (target >= _totalFrames)
                {
                    _blockFrameOffset = 0;
                    _blockFrameCount = 0;
                    _nextBlockIndex = targetBlock;
                    _positionFrames = _totalFrames;
                    return true;
                }

                if (_codec == UnityAudioCodec.Gcadpcm)
                {
                    long currentBlockStart = _nextBlockIndex > 0 ? _nextBlockIndex - 1 : -1;
                    if (targetBlock == currentBlockStart && offsetInBlock >= 0 && offsetInBlock < _blockFrameCount)
                    {
                        _blockFrameOffset = offsetInBlock;
                        _positionFrames = target;
                        return true;
                    }

                    if (targetBlock < _nextBlockIndex)
                    {
                        Array.Clear(_gcYn1!, 0, _gcYn1!.Length);
                        Array.Clear(_gcYn2!, 0, _gcYn2!.Length);
                        _nextBlockIndex = 0;
                        _positionFrames = 0;
                    }

                    _blockFrameOffset = 0;
                    _blockFrameCount = 0;
                    while (_nextBlockIndex <= targetBlock)
                    {
                        if (!DecodeNextBlock())
                        {
                            _positionFrames = Math.Min(_nextBlockIndex * _framesPerBlock, _totalFrames);
                            return false;
                        }
                    }

                    _blockFrameOffset = Math.Min(offsetInBlock, _blockFrameCount);
                    _positionFrames = target;
                    return true;
                }

                _nextBlockIndex = targetBlock;
                _blockFrameOffset = 0;
                _blockFrameCount = 0;
                if (!DecodeNextBlock())
                {
                    return false;
                }

                _blockFrameOffset = Math.Min(offsetInBlock, _blockFrameCount);
                _positionFrames = target;
                return true;
            }

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                byte[]? inScratch = _inputScratch;
                _inputScratch = null;
                if (inScratch != null)
                {
                    ArrayPool<byte>.Shared.Return(inScratch);
                }

                short[]? blockPcm = _blockPcm;
                _blockPcm = null;
                if (blockPcm != null)
                {
                    ArrayPool<short>.Shared.Return(blockPcm);
                }

                if (!_leaveOpen)
                {
                    _stream.Dispose();
                }
            }

            private int ReadPcmFrames(Span<short> destination, int framesTarget)
            {
                int srcFrameBytes = _sourceChannels * _bytesPerSample;
                byte[] scratch = _inputScratch!;
                int maxScratchFrames = Math.Max(1, scratch.Length / srcFrameBytes);
                int totalRead = 0;
                short[]? tempMonoOrMulti = _downmixToStereo ? ArrayPool<short>.Shared.Rent(maxScratchFrames * _sourceChannels) : null;
                try
                {
                    while (totalRead < framesTarget)
                    {
                        int chunkFrames = Math.Min(framesTarget - totalRead, maxScratchFrames);
                        int bytesToRead = chunkFrames * srcFrameBytes;
                        int bytesRead = ReadAvailable(_stream, scratch.AsSpan(0, bytesToRead));
                        int actualFrames = bytesRead / srcFrameBytes;
                        if (actualFrames <= 0)
                        {
                            break;
                        }

                        int samples = actualFrames * _sourceChannels;
                        ReadOnlySpan<byte> src = scratch.AsSpan(0, actualFrames * srcFrameBytes);
                        Span<short> outSlice = _downmixToStereo
                            ? tempMonoOrMulti!.AsSpan(0, samples)
                            : destination.Slice(totalRead * _outputChannels, samples);

                        DecodePcmChunk(src, outSlice, samples);

                        if (_downmixToStereo)
                        {
                            DownmixInterleavedToStereo(outSlice, actualFrames, _sourceChannels, destination.Slice(totalRead * 2, actualFrames * 2));
                        }

                        totalRead += actualFrames;
                        _positionFrames += actualFrames;

                        if (bytesRead < bytesToRead)
                        {
                            break;
                        }
                    }

                    return totalRead;
                }
                finally
                {
                    if (tempMonoOrMulti != null)
                    {
                        ArrayPool<short>.Shared.Return(tempMonoOrMulti);
                    }
                }
            }

            private void DecodePcmChunk(ReadOnlySpan<byte> src, Span<short> dst, int sampleCount)
            {
                switch (_codec)
                {
                    case UnityAudioCodec.Pcm8:
                        for (int i = 0; i < sampleCount; i++)
                        {
                            dst[i] = (short)((src[i] - 128) * 256);
                        }
                        break;

                    case UnityAudioCodec.Pcm16:
                        if (BitConverter.IsLittleEndian)
                        {
                            src.Slice(0, sampleCount * 2).CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsBytes(dst.Slice(0, sampleCount)));
                        }
                        else
                        {
                            for (int i = 0; i < sampleCount; i++)
                            {
                                dst[i] = BinaryPrimitives.ReadInt16LittleEndian(src.Slice(i * 2, 2));
                            }
                        }
                        break;

                    case UnityAudioCodec.Pcm24:
                        for (int i = 0; i < sampleCount; i++)
                        {
                            int off = i * 3;
                            dst[i] = (short)(src[off + 1] | (src[off + 2] << 8));
                        }
                        break;

                    case UnityAudioCodec.Pcm32:
                        for (int i = 0; i < sampleCount; i++)
                        {
                            dst[i] = (short)(BinaryPrimitives.ReadInt32LittleEndian(src.Slice(i * 4, 4)) >> 16);
                        }
                        break;

                    case UnityAudioCodec.PcmFloat:
                        for (int i = 0; i < sampleCount; i++)
                        {
                            float f = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(src.Slice(i * 4, 4)));
                            short s = 0;
                            if (!float.IsNaN(f))
                            {
                                float clamped = Math.Clamp(f, -1f, 1f);
                                float scaled = clamped < 0f ? clamped * 32768f : clamped * 32767f;
                                s = (short)Math.Clamp((int)MathF.Round(scaled), short.MinValue, short.MaxValue);
                            }
                            dst[i] = s;
                        }
                        break;
                }
            }

            private bool DecodeNextBlock()
            {
                long blockBaseFrame = _nextBlockIndex * _framesPerBlock;
                if (blockBaseFrame >= _totalFrames)
                {
                    return false;
                }

                long relOffset = _nextBlockIndex * _encodedBlockBytes;
                if (relOffset >= _dataSize)
                {
                    return false;
                }

                int toRead = (int)Math.Min(_encodedBlockBytes, _dataSize - relOffset);
                _stream.Position = _dataOffset + relOffset;
                byte[] scratch = _inputScratch!;
                int got = ReadAvailable(_stream, scratch.AsSpan(0, toRead));
                if (got <= 0)
                {
                    return false;
                }

                int framesInBlock = (int)Math.Min(_framesPerBlock, _totalFrames - blockBaseFrame);
                short[] outBuf = _blockPcm!;
                outBuf.AsSpan(0, framesInBlock * _sourceChannels).Clear();
                ReadOnlySpan<byte> block = scratch.AsSpan(0, got);

                if (_codec == UnityAudioCodec.ImaAdpcm)
                {
                    DecodeSingleImaBlock(block, framesInBlock, outBuf);
                }
                else if (_codec == UnityAudioCodec.Fadpcm)
                {
                    if (got < _encodedBlockBytes)
                    {
                        return false;
                    }
                    DecodeSingleFadpcmGroup(block, framesInBlock, outBuf);
                }
                else if (_codec == UnityAudioCodec.Gcadpcm)
                {
                    DecodeSingleGcadpcmFrame(block, framesInBlock, outBuf);
                }
                else
                {
                    return false;
                }

                _nextBlockIndex++;
                _blockFrameOffset = 0;
                _blockFrameCount = framesInBlock;
                return true;
            }

            private void DecodeSingleImaBlock(ReadOnlySpan<byte> block, int framesInBlock, short[] outBuf)
            {
                if (_sourceChannels == 1)
                {
                    if (block.Length < 3)
                    {
                        return;
                    }

                    int predictor = (short)(block[0] | (block[1] << 8));
                    int stepIdx = Math.Clamp((int)block[2], 0, 88);
                    outBuf[0] = (short)predictor;

                    for (int k = 1; k < framesInBlock; k++)
                    {
                        int byteOff = 4 + (k - 1) / 2;
                        if (byteOff >= block.Length)
                        {
                            break;
                        }

                        byte b = block[byteOff];
                        int nibble = ((k - 1) & 1) == 1 ? ((b >> 4) & 0xF) : (b & 0xF);
                        outBuf[k] = StepImaAdpcm(nibble, ref predictor, ref stepIdx);
                    }

                    return;
                }

                int headerBytes = 4 * _sourceChannels;
                Span<int> hist = stackalloc int[_sourceChannels];
                Span<int> stepIndex = stackalloc int[_sourceChannels];
                for (int ch = 0; ch < _sourceChannels; ch++)
                {
                    int hOff = 4 * ch;
                    if (hOff + 2 < block.Length)
                    {
                        hist[ch] = (short)(block[hOff] | (block[hOff + 1] << 8));
                        stepIndex[ch] = Math.Clamp((int)block[hOff + 2], 0, 88);
                    }
                    else
                    {
                        hist[ch] = 0;
                        stepIndex[ch] = 0;
                    }

                    outBuf[ch] = (short)hist[ch];
                }

                for (int k = 1; k < framesInBlock; k++)
                {
                    int groupOffset = headerBytes + headerBytes * ((k - 1) / 8);
                    int byteInWord = ((k - 1) % 8) / 2;
                    bool highNibble = ((k - 1) & 1) == 1;

                    for (int ch = 0; ch < _sourceChannels; ch++)
                    {
                        int byteOff = groupOffset + 4 * ch + byteInWord;
                        if (byteOff < block.Length)
                        {
                            byte b = block[byteOff];
                            int nibble = highNibble ? ((b >> 4) & 0xF) : (b & 0xF);
                            outBuf[k * _sourceChannels + ch] = StepImaAdpcm(nibble, ref hist[ch], ref stepIndex[ch]);
                        }
                    }
                }
            }

            private void DecodeSingleFadpcmGroup(ReadOnlySpan<byte> group, int framesInGroup, short[] outBuf)
            {
                for (int ch = 0; ch < _sourceChannels; ch++)
                {
                    int blockStart = ch * 140;
                    uint coefIndices = BinaryPrimitives.ReadUInt32LittleEndian(group.Slice(blockStart, 4));
                    uint scales = BinaryPrimitives.ReadUInt32LittleEndian(group.Slice(blockStart + 4, 4));
                    int prev1 = BinaryPrimitives.ReadInt16LittleEndian(group.Slice(blockStart + 8, 2));
                    int prev2 = BinaryPrimitives.ReadInt16LittleEndian(group.Slice(blockStart + 10, 2));

                    int frameIdx = 0;
                    for (int j = 0; j < 8 && frameIdx < framesInGroup; j++)
                    {
                        int coefIndex = (int)((coefIndices >> (j * 4)) & 0xF) % 7;
                        int scale = (int)((scales >> (j * 4)) & 0xF);
                        int coef1 = FadpcmCoefs[coefIndex, 0];
                        int coef2 = FadpcmCoefs[coefIndex, 1];
                        int shift = 22 - scale;

                        for (int k = 0; k < 4 && frameIdx < framesInGroup; k++)
                        {
                            uint packed = BinaryPrimitives.ReadUInt32LittleEndian(group.Slice(blockStart + 12 + 16 * j + 4 * k, 4));
                            for (int l = 0; l < 8 && frameIdx < framesInGroup; l++)
                            {
                                int nibble = (int)((packed >> (l * 4)) & 0xF);
                                int sampleVal = (nibble << 28) >> shift;
                                int predicted = Math.Clamp((sampleVal - prev2 * coef2 + prev1 * coef1) >> 6, short.MinValue, short.MaxValue);
                                short finalSample = (short)predicted;
                                outBuf[frameIdx * _sourceChannels + ch] = finalSample;
                                prev2 = prev1;
                                prev1 = finalSample;
                                frameIdx++;
                            }
                        }
                    }
                }
            }

            private void DecodeSingleGcadpcmFrame(ReadOnlySpan<byte> frame, int framesInGroup, short[] outBuf)
            {
                short[] coeffs = _dspCoeffs!;
                short[] yn1 = _gcYn1!;
                short[] yn2 = _gcYn2!;

                for (int c = 0; c < _sourceChannels; c++)
                {
                    int blockStart = c * 8;
                    if (blockStart >= frame.Length)
                    {
                        break;
                    }

                    byte header = frame[blockStart];
                    int scale = 1 << (header & 0xF);
                    int coefIndex = header >> 4;
                    int coeffBase = c * 16 + coefIndex * 2;
                    if (coeffBase + 1 >= coeffs.Length)
                    {
                        continue;
                    }

                    short coef1 = coeffs[coeffBase];
                    short coef2 = coeffs[coeffBase + 1];

                    for (int s = 0; s < framesInGroup; s++)
                    {
                        int byteOff = blockStart + 1 + s / 2;
                        if (byteOff >= frame.Length)
                        {
                            break;
                        }

                        byte b = frame[byteOff];
                        int nibble = (s & 1) == 0 ? GetHighNibbleSigned(b) : GetLowNibbleSigned(b);
                        int sampleVal = (nibble * scale) << 11;
                        int predicted = Math.Clamp((sampleVal + 1024 + coef1 * yn1[c] + coef2 * yn2[c]) >> 11, short.MinValue, short.MaxValue);
                        short finalSample = (short)predicted;
                        yn2[c] = yn1[c];
                        yn1[c] = finalSample;
                        outBuf[s * _sourceChannels + c] = finalSample;
                    }
                }
            }

            private void WriteOutputFrames(ReadOnlySpan<short> source, int frameCount, Span<short> destination)
            {
                if (!_downmixToStereo)
                {
                    source.Slice(0, frameCount * _sourceChannels).CopyTo(destination.Slice(0, frameCount * _sourceChannels));
                    return;
                }

                DownmixInterleavedToStereo(source, frameCount, _sourceChannels, destination);
            }

            private static void DownmixInterleavedToStereo(ReadOnlySpan<short> source, int frameCount, int sourceChannels, Span<short> destination)
            {
                float leftNorm = ComputeDownmixNorm(sourceChannels, isLeft: true);
                float rightNorm = ComputeDownmixNorm(sourceChannels, isLeft: false);
                for (int f = 0; f < frameCount; f++)
                {
                    int baseIdx = f * sourceChannels;
                    float left = 0f;
                    float right = 0f;
                    for (int ch = 0; ch < sourceChannels; ch++)
                    {
                        float s = source[baseIdx + ch] / 32768f;
                        if (ch == 0) left += s;
                        else if (ch == 1) right += s;
                        else if (ch == 2 && sourceChannels != 4)
                        {
                            left += s * 0.70710677f;
                            right += s * 0.70710677f;
                        }
                        else if (ch == 3 && sourceChannels >= 5) continue;
                        else if ((ch & 1) == 0) left += s * 0.70710677f;
                        else right += s * 0.70710677f;
                    }

                    destination[f * 2] = FloatToInt16(left * leftNorm);
                    destination[f * 2 + 1] = FloatToInt16(right * rightNorm);
                }
            }

            private static float ComputeDownmixNorm(int channels, bool isLeft)
            {
                float weight = 1f;
                for (int ch = 2; ch < channels; ch++)
                {
                    if (ch == 2 && channels != 4) weight += 0.70710677f;
                    else if (ch == 3 && channels >= 5) continue;
                    else if (isLeft && (ch & 1) == 0) weight += 0.70710677f;
                    else if (!isLeft && (ch & 1) == 1) weight += 0.70710677f;
                }

                return weight > 1f ? 1f / weight : 1f;
            }

            private static short FloatToInt16(float value)
            {
                if (float.IsNaN(value))
                {
                    return 0;
                }

                float clamped = Math.Clamp(value, -1f, 1f);
                float scaled = clamped < 0f ? clamped * 32768f : clamped * 32767f;
                return (short)Math.Clamp((int)MathF.Round(scaled), short.MinValue, short.MaxValue);
            }

            private static short[] ParseFlatDspCoefficients(byte[] chunkData, int channels)
            {
                var coeffs = new short[channels * 16];
                int offset = 0;
                for (int c = 0; c < channels; c++)
                {
                    for (int j = 0; j < 16; j++)
                    {
                        if (offset + 2 <= chunkData.Length)
                        {
                            coeffs[c * 16 + j] = (short)((chunkData[offset] << 8) | chunkData[offset + 1]);
                            offset += 2;
                        }
                    }

                    offset += 14;
                }

                return coeffs;
            }
        }
    }
}
