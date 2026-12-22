#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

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

        public static UnityAudioCodec DetectFsb5Codec(byte[]? containerData)
        {
            if (containerData == null
                || containerData.Length < 28
                || containerData[0] != (byte)'F'
                || containerData[1] != (byte)'S'
                || containerData[2] != (byte)'B'
                || containerData[3] != (byte)'5')
            {
                return UnityAudioCodec.None;
            }

            return (UnityAudioCodec)ReadUInt32LE(containerData, 24);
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
    }
}
