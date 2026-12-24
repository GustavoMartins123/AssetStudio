using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using AssetStudio.Multimedia;

namespace AssetStudio.SpecializedExport
{
    public sealed record AudioLoopOverride(
        bool IsLooping,
        uint LoopStartSample,
        uint LoopEndSample);

    public sealed class AudioExportOptions
    {
        public bool WriteMetadataSidecar { get; set; } = true;
        public bool InjectWavSmplLoopChunk { get; set; } = true;
        public bool PreserveRawPayloadOnly { get; set; }
        public AudioLoopOverride? LoopOverride { get; set; }
    }

    public sealed class AudioMetadataDescriptor
    {
        public int SchemaVersion { get; set; } = 1;
        public string Name { get; set; } = string.Empty;
        public long PathId { get; set; }
        public string SourceFile { get; set; } = string.Empty;
        public int Channels { get; set; }
        public int SampleRate { get; set; }
        public int BitsPerSample { get; set; }
        public double DurationSeconds { get; set; }
        public long SampleCount { get; set; }
        public string CompressionFormat { get; set; } = string.Empty;
        public string Fsb5Codec { get; set; } = string.Empty;
        public int LoadType { get; set; }
        public int SubsoundIndex { get; set; }
        public bool IsLooping { get; set; }
        public uint? LoopStartSample { get; set; }
        public uint? LoopEndSample { get; set; }
        public bool WavSmplChunkWritten { get; set; }
        public string OutputFormat { get; set; } = string.Empty;
        public long OutputSizeBytes { get; set; }
        public IReadOnlyList<ExportLossEntry> LossEntries { get; set; } = Array.Empty<ExportLossEntry>();
    }

    public sealed record WavInspectionInfo(
        ushort AudioFormat,
        int Channels,
        int SampleRate,
        int BitsPerSample,
        long SampleCount,
        double DurationSeconds,
        bool HasSmplChunk,
        uint? LoopStartSample,
        uint? LoopEndSample);

    public sealed class AudioExportResult
    {
        public bool Success { get; init; }
        public string PrimaryOutputPath { get; init; } = string.Empty;
        public string? MetadataPath { get; init; }
        public AudioMetadataDescriptor Metadata { get; init; } = new();
        public IReadOnlyList<ExportLossEntry> LossEntries { get; init; } = Array.Empty<ExportLossEntry>();
        public string? ErrorMessage { get; init; }
    }

    public static class AudioMetadataExporter
    {
        private const uint Fsb5ChunkChannels = 1u;
        private const uint Fsb5ChunkFrequency = 2u;
        private const uint Fsb5ChunkLoop = 3u;

        public static AudioMetadataDescriptor ExtractMetadata(AudioClip clip, AudioExportOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(clip);

            var resource = clip.m_AudioData;
            if (resource == null || resource.LongSize <= 0)
            {
                return ExtractMetadataFromRaw(clip, null, options);
            }

            return ExtractMetadataFromResource(clip, resource, options, out _, out _);
        }

        public static AudioExportResult Export(
            AudioClip clip,
            string outputDirectory,
            string? fileNameBase = null,
            AudioExportOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(clip);
            if (string.IsNullOrWhiteSpace(outputDirectory))
            {
                return new AudioExportResult
                {
                    Success = false,
                    ErrorMessage = "Output directory cannot be empty."
                };
            }

            options ??= new AudioExportOptions();
            string fullDir = Path.GetFullPath(outputDirectory);
            Directory.CreateDirectory(fullDir);

            string safeBase = SanitizeFileName(string.IsNullOrWhiteSpace(fileNameBase)
                ? (string.IsNullOrWhiteSpace(clip.m_Name) ? $"AudioClip_{clip.m_PathID}" : clip.m_Name)
                : fileNameBase);

            var resource = clip.m_AudioData;
            if (resource == null || resource.LongSize <= 0)
            {
                return new AudioExportResult
                {
                    Success = false,
                    ErrorMessage = $"AudioClip '{clip.m_Name}' has no audio data payload."
                };
            }

            var metadata = ExtractMetadataFromResource(clip, resource, options, out var fsbCodec, out bool isRiffWave);
            var losses = new List<ExportLossEntry>();
            var budget = clip.assetsFile?.assetsManager?.MemoryBudget;

            string extension;
            string outputFormat;
            bool smplWritten = false;
            string primaryPath;
            long outputSizeBytes;

            if (options.PreserveRawPayloadOnly)
            {
                var converter = new AudioClipConverter(clip);
                extension = converter.GetExtensionName();
                outputFormat = "RawPayload";
                primaryPath = Path.Combine(fullDir, safeBase + extension);
                AssetExportHelper.WriteResourceExport(primaryPath, resource, budget, WorkPriority.Batch);
                outputSizeBytes = new FileInfo(primaryPath).Length;
            }
            else if (isRiffWave)
            {
                extension = ".wav";
                outputFormat = "WAV";
                primaryPath = Path.Combine(fullDir, safeBase + extension);
                AssetExportHelper.WriteResourceExport(primaryPath, resource, budget, WorkPriority.Batch);
                if (options.InjectWavSmplLoopChunk && metadata.IsLooping && metadata.LoopStartSample.HasValue && metadata.LoopEndSample.HasValue)
                {
                    using var wavFs = new FileStream(primaryPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 64 * 1024);
                    if (TryInspectWavFromStream(wavFs, out var wavInfo))
                    {
                        if (wavInfo.HasSmplChunk)
                        {
                            smplWritten = true;
                        }
                        else
                        {
                            smplWritten = AppendWavSmplChunkInPlace(
                                wavFs,
                                metadata.LoopStartSample.Value,
                                metadata.LoopEndSample.Value,
                                metadata.SampleRate > 0 ? metadata.SampleRate : 44100);
                        }
                    }
                }
                outputSizeBytes = new FileInfo(primaryPath).Length;
            }
            else if (fsbCodec != UnityAudioCodec.None)
            {
                if (fsbCodec == UnityAudioCodec.Vorbis)
                {
                    losses.Add(new ExportLossEntry(
                        Code: "LOSSY_SOURCE_CODEC",
                        Category: "Audio",
                        Severity: ExportLossSeverity.Info,
                        Message: "Audio source is Vorbis-encoded; exported as reconstructed OGG Vorbis stream without re-encoding.",
                        SourceDetail: "FSB5/Vorbis",
                        TargetDetail: "OGG"));

                    string oggPath = Path.Combine(fullDir, safeBase + ".ogg");
                    bool reconstructed = false;
                    try
                    {
                        using (var oggFs = new FileStream(oggPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan))
                        {
                            reconstructed = UnityAudioDecoder.TryReconstructFsb5VorbisToStream(
                                resource,
                                clip.m_SubsoundIndex,
                                oggFs,
                                out _);
                        }
                    }
                    catch
                    {
                        AssetExportHelper.TryDeletePartialExport(oggPath);
                        throw;
                    }

                    if (reconstructed)
                    {
                        extension = ".ogg";
                        outputFormat = "OGG";
                        primaryPath = oggPath;
                        outputSizeBytes = new FileInfo(primaryPath).Length;
                    }
                    else
                    {
                        AssetExportHelper.TryDeletePartialExport(oggPath);
                        extension = ".fsb";
                        outputFormat = "RawFSB5";
                        primaryPath = Path.Combine(fullDir, safeBase + extension);
                        AssetExportHelper.WriteResourceExport(primaryPath, resource, budget, WorkPriority.Batch);
                        outputSizeBytes = new FileInfo(primaryPath).Length;
                        losses.Add(new ExportLossEntry(
                            Code: "UNSUPPORTED_DECODE_CODEC",
                            Category: "Audio",
                            Severity: ExportLossSeverity.Warning,
                            Message: "Failed to reconstruct OGG Vorbis from FSB5; preserved raw FSB5 payload.",
                            SourceDetail: "FSB5/Vorbis",
                            TargetDetail: "RawFSB5"));
                    }
                }
                else if (UnityAudioDecoder.TryOpenPcmStream(clip, out IAudioPcmStream? pcmStream, out _, downmixToStereo: false)
                    && pcmStream != null)
                {
                    using (pcmStream)
                    {
                        extension = ".wav";
                        outputFormat = "WAV";
                        primaryPath = Path.Combine(fullDir, safeBase + extension);

                        AudioSmplLoopInfo? loopInfo = null;
                        if (options.InjectWavSmplLoopChunk && metadata.IsLooping && metadata.LoopStartSample.HasValue && metadata.LoopEndSample.HasValue)
                        {
                            loopInfo = new AudioSmplLoopInfo(metadata.LoopStartSample.Value, metadata.LoopEndSample.Value);
                            smplWritten = true;
                        }

                        long framesWritten;
                        try
                        {
                            using var outFs = new FileStream(primaryPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.SequentialScan);
                            framesWritten = pcmStream.WriteToWavStream(outFs, loopInfo);
                            outputSizeBytes = outFs.Length;
                        }
                        catch
                        {
                            AssetExportHelper.TryDeletePartialExport(primaryPath);
                            throw;
                        }

                        if (fsbCodec is UnityAudioCodec.Pcm24 or UnityAudioCodec.Pcm32 or UnityAudioCodec.PcmFloat)
                        {
                            losses.Add(new ExportLossEntry(
                                Code: "PCM_BIT_DEPTH_DOWNCONVERTED",
                                Category: "Audio",
                                Severity: ExportLossSeverity.Loss,
                                Message: $"FSB5 codec '{fsbCodec}' decoded to 16-bit signed PCM WAV.",
                                SourceDetail: fsbCodec.ToString(),
                                TargetDetail: "PCM16/WAV"));
                        }
                        else if (fsbCodec is UnityAudioCodec.ImaAdpcm or UnityAudioCodec.Fadpcm or UnityAudioCodec.Gcadpcm)
                        {
                            losses.Add(new ExportLossEntry(
                                Code: "LOSSY_SOURCE_CODEC",
                                Category: "Audio",
                                Severity: ExportLossSeverity.Info,
                                Message: $"Source audio uses ADPCM codec '{fsbCodec}'; decoded to lossless 16-bit PCM WAV.",
                                SourceDetail: fsbCodec.ToString(),
                                TargetDetail: "PCM16/WAV"));
                        }

                        metadata.Channels = pcmStream.Channels;
                        metadata.SampleRate = pcmStream.SampleRate;
                        metadata.BitsPerSample = 16;
                        metadata.SampleCount = framesWritten;
                        if (framesWritten > 0 && pcmStream.SampleRate > 0)
                        {
                            metadata.DurationSeconds = (double)framesWritten / pcmStream.SampleRate;
                        }
                    }
                }
                else
                {
                    byte[]? rawData = resource.GetData();
                    byte[]? wav = rawData != null && rawData.Length > 0
                        ? UnityAudioDecoder.ConvertToWav(rawData, clip.m_SubsoundIndex)
                        : null;
                    if (wav != null && wav.Length > 0)
                    {
                        if (fsbCodec is UnityAudioCodec.Pcm24 or UnityAudioCodec.Pcm32 or UnityAudioCodec.PcmFloat)
                        {
                            losses.Add(new ExportLossEntry(
                                Code: "PCM_BIT_DEPTH_DOWNCONVERTED",
                                Category: "Audio",
                                Severity: ExportLossSeverity.Loss,
                                Message: $"FSB5 codec '{fsbCodec}' decoded to 16-bit signed PCM WAV.",
                                SourceDetail: fsbCodec.ToString(),
                                TargetDetail: "PCM16/WAV"));
                        }
                        else if (fsbCodec is UnityAudioCodec.ImaAdpcm or UnityAudioCodec.Fadpcm or UnityAudioCodec.Gcadpcm)
                        {
                            losses.Add(new ExportLossEntry(
                                Code: "LOSSY_SOURCE_CODEC",
                                Category: "Audio",
                                Severity: ExportLossSeverity.Info,
                                Message: $"Source audio uses ADPCM codec '{fsbCodec}'; decoded to lossless 16-bit PCM WAV.",
                                SourceDetail: fsbCodec.ToString(),
                                TargetDetail: "PCM16/WAV"));
                        }

                        if (options.InjectWavSmplLoopChunk && metadata.IsLooping && metadata.LoopStartSample.HasValue && metadata.LoopEndSample.HasValue)
                        {
                            wav = InjectWavSmplChunk(
                                wav,
                                metadata.LoopStartSample.Value,
                                metadata.LoopEndSample.Value,
                                metadata.SampleRate > 0 ? metadata.SampleRate : 44100);
                            smplWritten = true;
                        }

                        if (TryInspectWav(wav, out var inspectedWav))
                        {
                            metadata.Channels = inspectedWav.Channels;
                            metadata.SampleRate = inspectedWav.SampleRate;
                            metadata.BitsPerSample = inspectedWav.BitsPerSample;
                            metadata.SampleCount = inspectedWav.SampleCount;
                            if (inspectedWav.DurationSeconds > 0d)
                            {
                                metadata.DurationSeconds = inspectedWav.DurationSeconds;
                            }
                        }

                        extension = ".wav";
                        outputFormat = "WAV";
                        primaryPath = Path.Combine(fullDir, safeBase + extension);
                        File.WriteAllBytes(primaryPath, wav);
                        outputSizeBytes = wav.Length;
                    }
                    else
                    {
                        extension = ".fsb";
                        outputFormat = "RawFSB5";
                        primaryPath = Path.Combine(fullDir, safeBase + extension);
                        AssetExportHelper.WriteResourceExport(primaryPath, resource, budget, WorkPriority.Batch);
                        outputSizeBytes = new FileInfo(primaryPath).Length;
                        losses.Add(new ExportLossEntry(
                            Code: "UNSUPPORTED_DECODE_CODEC",
                            Category: "Audio",
                            Severity: ExportLossSeverity.Warning,
                            Message: $"FSB5 codec '{fsbCodec}' is not supported for PCM decoding; preserved raw FSB5 payload.",
                            SourceDetail: fsbCodec.ToString(),
                            TargetDetail: "RawFSB5"));
                    }
                }
            }
            else
            {
                var converter = new AudioClipConverter(clip);
                extension = converter.GetExtensionName();
                outputFormat = "RawPayload";
                primaryPath = Path.Combine(fullDir, safeBase + extension);
                AssetExportHelper.WriteResourceExport(primaryPath, resource, budget, WorkPriority.Batch);
                outputSizeBytes = new FileInfo(primaryPath).Length;
                losses.Add(new ExportLossEntry(
                    Code: "UNSUPPORTED_DECODE_CODEC",
                    Category: "Audio",
                    Severity: ExportLossSeverity.Warning,
                    Message: $"Audio container format '{metadata.CompressionFormat}' preserved as raw payload.",
                    SourceDetail: metadata.CompressionFormat,
                    TargetDetail: extension));
            }

            if (metadata.IsLooping && !smplWritten)
            {
                losses.Add(new ExportLossEntry(
                    Code: "LOOP_METADATA_SIDECAR_ONLY",
                    Category: "Audio",
                    Severity: ExportLossSeverity.Warning,
                    Message: $"Loop points ({metadata.LoopStartSample}..{metadata.LoopEndSample}) could not be embedded in '{outputFormat}' container; preserved in JSON metadata sidecar.",
                    SourceDetail: "LoopPoints",
                    TargetDetail: outputFormat));
            }

            metadata.WavSmplChunkWritten = smplWritten;
            metadata.OutputFormat = outputFormat;
            metadata.OutputSizeBytes = outputSizeBytes;
            metadata.LossEntries = losses;

            string? metadataPath = null;
            if (options.WriteMetadataSidecar)
            {
                metadataPath = Path.Combine(fullDir, $"{safeBase}.metadata.json");
                string json = SpecializedExportJson.NormalizeNewLines(
                    JsonSerializer.Serialize(metadata, SpecializedExportJson.Indented));
                File.WriteAllText(metadataPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }

            return new AudioExportResult
            {
                Success = true,
                PrimaryOutputPath = primaryPath,
                MetadataPath = metadataPath,
                Metadata = metadata,
                LossEntries = losses
            };
        }

        public static byte[] InjectWavSmplChunk(
            byte[] wavBytes,
            uint loopStartSample,
            uint loopEndSample,
            int sampleRate)
        {
            ArgumentNullException.ThrowIfNull(wavBytes);
            if (!IsRiffWave(wavBytes))
            {
                throw new ArgumentException("Input buffer is not a valid RIFF/WAVE file.", nameof(wavBytes));
            }

            const int smplPayloadSize = 60; // 36-byte sampler header + 24-byte loop struct
            const int smplChunkTotalSize = 8 + smplPayloadSize;

            bool needsPad = (wavBytes.Length & 1) != 0;
            int totalLength = checked(wavBytes.Length + (needsPad ? 1 : 0) + smplChunkTotalSize);
            var result = new byte[totalLength];
            Buffer.BlockCopy(wavBytes, 0, result, 0, wavBytes.Length);

            int offset = wavBytes.Length + (needsPad ? 1 : 0);
            var span = result.AsSpan(offset, smplChunkTotalSize);

            // Chunk ID "smpl"
            span[0] = (byte)'s';
            span[1] = (byte)'m';
            span[2] = (byte)'p';
            span[3] = (byte)'l';
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), smplPayloadSize);

            uint samplePeriodNs = sampleRate > 0
                ? (uint)Math.Clamp((long)Math.Round(1_000_000_000.0 / sampleRate), 1L, uint.MaxValue)
                : 22676u;

            // Sampler header (36 bytes)
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(8, 4), 0u);              // Manufacturer
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(12, 4), 0u);             // Product
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), samplePeriodNs); // SamplePeriod (ns)
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(20, 4), 60u);            // MIDIUnityNote (middle C)
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(24, 4), 0u);             // MIDIPitchFraction
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(28, 4), 0u);             // SMPTEFormat
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(32, 4), 0u);             // SMPTEOffset
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(36, 4), 1u);             // NumSampleLoops
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(40, 4), 0u);             // SamplerData

            // SampleLoop entry (24 bytes)
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(44, 4), 0u);              // CuePointID
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(48, 4), 0u);              // Type (0 = forward loop)
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(52, 4), loopStartSample); // Start
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(56, 4), loopEndSample);   // End
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(60, 4), 0u);              // Fraction
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(64, 4), 0u);              // PlayCount (0 = infinite)

            // Update RIFF chunk size (total file size - 8)
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), (uint)(result.Length - 8));
            return result;
        }

        public static bool TryInspectWav(ReadOnlySpan<byte> wavData, out WavInspectionInfo info)
        {
            info = default!;
            if (!IsRiffWave(wavData))
            {
                return false;
            }

            ushort audioFormat = 0;
            int channels = 0;
            int sampleRate = 0;
            int bitsPerSample = 0;
            long dataBytes = 0;
            bool hasFmt = false;
            bool hasSmpl = false;
            uint? loopStart = null;
            uint? loopEnd = null;

            int pos = 12;
            while (pos + 8 <= wavData.Length)
            {
                uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(wavData.Slice(pos + 4, 4));
                int payloadStart = pos + 8;
                if (chunkSize > (uint)(wavData.Length - payloadStart))
                {
                    break;
                }

                var id = wavData.Slice(pos, 4);
                if (id[0] == (byte)'f' && id[1] == (byte)'m' && id[2] == (byte)'t' && id[3] == (byte)' ' && chunkSize >= 16)
                {
                    audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(wavData.Slice(payloadStart, 2));
                    channels = BinaryPrimitives.ReadUInt16LittleEndian(wavData.Slice(payloadStart + 2, 2));
                    sampleRate = BinaryPrimitives.ReadInt32LittleEndian(wavData.Slice(payloadStart + 4, 4));
                    bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(wavData.Slice(payloadStart + 14, 2));
                    hasFmt = true;
                }
                else if (id[0] == (byte)'d' && id[1] == (byte)'a' && id[2] == (byte)'t' && id[3] == (byte)'a')
                {
                    dataBytes = chunkSize;
                }
                else if (id[0] == (byte)'s' && id[1] == (byte)'m' && id[2] == (byte)'p' && id[3] == (byte)'l' && chunkSize >= 36)
                {
                    hasSmpl = true;
                    uint numLoops = BinaryPrimitives.ReadUInt32LittleEndian(wavData.Slice(payloadStart + 28, 4));
                    if (numLoops > 0 && chunkSize >= 60)
                    {
                        loopStart = BinaryPrimitives.ReadUInt32LittleEndian(wavData.Slice(payloadStart + 44, 4));
                        loopEnd = BinaryPrimitives.ReadUInt32LittleEndian(wavData.Slice(payloadStart + 48, 4));
                    }
                }

                long nextPos = (long)payloadStart + chunkSize + (chunkSize & 1u);
                if (nextPos > int.MaxValue)
                {
                    break;
                }
                pos = (int)nextPos;
            }

            if (!hasFmt || channels <= 0 || sampleRate <= 0 || bitsPerSample <= 0)
            {
                return false;
            }

            int frameBytes = channels * Math.Max(1, bitsPerSample / 8);
            long sampleCount = frameBytes > 0 ? dataBytes / frameBytes : 0L;
            double duration = sampleRate > 0 ? (double)sampleCount / sampleRate : 0d;

            info = new WavInspectionInfo(
                audioFormat,
                channels,
                sampleRate,
                bitsPerSample,
                sampleCount,
                duration,
                hasSmpl,
                loopStart,
                loopEnd);
            return true;
        }

        private static AudioMetadataDescriptor ExtractMetadataFromResource(
            AudioClip clip,
            ResourceReader resource,
            AudioExportOptions? options,
            out UnityAudioCodec fsbCodec,
            out bool isRiffWave)
        {
            int channels = clip.m_Channels;
            int sampleRate = clip.m_Frequency;
            int bitsPerSample = clip.m_BitsPerSample;
            double duration = clip.m_Length;
            long sampleCount = sampleRate > 0 && duration > 0d
                ? (long)Math.Round(sampleRate * duration)
                : 0L;
            bool isLooping = false;
            uint? loopStart = null;
            uint? loopEnd = null;
            fsbCodec = UnityAudioCodec.None;
            isRiffWave = false;

            int headerLen = (int)Math.Min(64L, resource.LongSize);
            byte[] header = new byte[headerLen];
            resource.ReadSegment(0, header, 0, headerLen);

            if (headerLen >= 28
                && header[0] == (byte)'F'
                && header[1] == (byte)'S'
                && header[2] == (byte)'B'
                && header[3] == (byte)'5')
            {
                fsbCodec = UnityAudioDecoder.DetectFsb5Codec(header);
                if (UnityAudioDecoder.TryInspectFsb5SampleFromResource(resource, clip.m_SubsoundIndex, out var inspectedCodec, out var sample, out _))
                {
                    fsbCodec = inspectedCodec;
                    if (sample.NumChannels > 0)
                    {
                        channels = sample.NumChannels;
                    }
                    if (sample.Frequency > 0)
                    {
                        sampleRate = sample.Frequency;
                    }
                    if (sample.SampleCount > 0)
                    {
                        sampleCount = sample.SampleCount;
                        if (sampleRate > 0)
                        {
                            duration = (double)sampleCount / sampleRate;
                        }
                    }

                    for (int i = 0; i < sample.Chunks.Count; i++)
                    {
                        var chunk = sample.Chunks[i];
                        if (chunk.ChunkType == Fsb5ChunkLoop && chunk.Data != null && chunk.Data.Length >= 8)
                        {
                            isLooping = true;
                            loopStart = BinaryPrimitives.ReadUInt32LittleEndian(chunk.Data.AsSpan(0, 4));
                            loopEnd = BinaryPrimitives.ReadUInt32LittleEndian(chunk.Data.AsSpan(4, 4));
                            break;
                        }
                    }
                }
            }
            else if (IsRiffWave(header))
            {
                isRiffWave = true;
                if (TryInspectWavFromResource(resource, out var wavInfo))
                {
                    channels = wavInfo.Channels;
                    sampleRate = wavInfo.SampleRate;
                    bitsPerSample = wavInfo.BitsPerSample;
                    sampleCount = wavInfo.SampleCount;
                    duration = wavInfo.DurationSeconds;
                    if (wavInfo.HasSmplChunk && wavInfo.LoopStartSample.HasValue && wavInfo.LoopEndSample.HasValue)
                    {
                        isLooping = true;
                        loopStart = wavInfo.LoopStartSample;
                        loopEnd = wavInfo.LoopEndSample;
                    }
                }
            }

            if (options?.LoopOverride != null)
            {
                isLooping = options.LoopOverride.IsLooping;
                loopStart = isLooping ? options.LoopOverride.LoopStartSample : null;
                loopEnd = isLooping ? options.LoopOverride.LoopEndSample : null;
            }

            string compressionFormat = (clip.version != null && clip.version.Length > 0 && clip.version[0] < 5)
                ? clip.m_Type.ToString()
                : clip.m_CompressionFormat.ToString();

            return new AudioMetadataDescriptor
            {
                SchemaVersion = 1,
                Name = clip.m_Name ?? string.Empty,
                PathId = clip.m_PathID,
                SourceFile = clip.assetsFile?.fileName ?? string.Empty,
                Channels = channels,
                SampleRate = sampleRate,
                BitsPerSample = bitsPerSample,
                DurationSeconds = Math.Round(duration, 6),
                SampleCount = sampleCount,
                CompressionFormat = compressionFormat,
                Fsb5Codec = fsbCodec.ToString(),
                LoadType = clip.m_LoadType,
                SubsoundIndex = clip.m_SubsoundIndex,
                IsLooping = isLooping,
                LoopStartSample = loopStart,
                LoopEndSample = loopEnd
            };
        }

        private static bool TryInspectWavFromResource(ResourceReader resource, out WavInspectionInfo info)
        {
            info = default!;
            long totalSize = resource.LongSize;
            if (totalSize < 12)
            {
                return false;
            }

            using var session = resource.OpenReadSession();
            byte[] riff = new byte[12];
            session.ReadSegment(0, riff, 0, 12);
            if (!IsRiffWave(riff))
            {
                return false;
            }

            ushort audioFormat = 0;
            int channels = 0;
            int sampleRate = 0;
            int bitsPerSample = 0;
            long dataBytes = 0;
            bool hasFmt = false;
            bool hasSmpl = false;
            uint? loopStart = null;
            uint? loopEnd = null;

            byte[] chunkHeader = new byte[8];
            byte[] metaBuf = new byte[60];
            long pos = 12;
            while (pos + 8 <= totalSize)
            {
                session.ReadSegment(pos, chunkHeader, 0, 8);
                uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader.AsSpan(4, 4));
                long payloadStart = pos + 8;
                if (chunkSize > (ulong)(totalSize - payloadStart))
                {
                    break;
                }

                if (chunkHeader[0] == (byte)'f' && chunkHeader[1] == (byte)'m' && chunkHeader[2] == (byte)'t' && chunkHeader[3] == (byte)' ' && chunkSize >= 16)
                {
                    session.ReadSegment(payloadStart, metaBuf, 0, 16);
                    audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(metaBuf.AsSpan(0, 2));
                    channels = BinaryPrimitives.ReadUInt16LittleEndian(metaBuf.AsSpan(2, 2));
                    sampleRate = BinaryPrimitives.ReadInt32LittleEndian(metaBuf.AsSpan(4, 4));
                    bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(metaBuf.AsSpan(14, 2));
                    hasFmt = true;
                }
                else if (chunkHeader[0] == (byte)'d' && chunkHeader[1] == (byte)'a' && chunkHeader[2] == (byte)'t' && chunkHeader[3] == (byte)'a')
                {
                    dataBytes = chunkSize;
                }
                else if (chunkHeader[0] == (byte)'s' && chunkHeader[1] == (byte)'m' && chunkHeader[2] == (byte)'p' && chunkHeader[3] == (byte)'l' && chunkSize >= 36)
                {
                    hasSmpl = true;
                    int readLen = chunkSize >= 60 ? 60 : 36;
                    session.ReadSegment(payloadStart, metaBuf, 0, readLen);
                    uint numLoops = BinaryPrimitives.ReadUInt32LittleEndian(metaBuf.AsSpan(28, 4));
                    if (numLoops > 0 && readLen >= 60)
                    {
                        loopStart = BinaryPrimitives.ReadUInt32LittleEndian(metaBuf.AsSpan(44, 4));
                        loopEnd = BinaryPrimitives.ReadUInt32LittleEndian(metaBuf.AsSpan(48, 4));
                    }
                }

                long nextPos = payloadStart + chunkSize + (chunkSize & 1u);
                if (nextPos <= pos || nextPos > totalSize)
                {
                    break;
                }

                pos = nextPos;
            }

            if (!hasFmt || channels <= 0 || sampleRate <= 0 || bitsPerSample <= 0)
            {
                return false;
            }

            int frameBytes = channels * Math.Max(1, bitsPerSample / 8);
            long sampleCount = frameBytes > 0 ? dataBytes / frameBytes : 0L;
            double duration = sampleRate > 0 ? (double)sampleCount / sampleRate : 0d;

            info = new WavInspectionInfo(
                audioFormat,
                channels,
                sampleRate,
                bitsPerSample,
                sampleCount,
                duration,
                hasSmpl,
                loopStart,
                loopEnd);
            return true;
        }

        private static bool TryInspectWavFromStream(Stream stream, out WavInspectionInfo info)
        {
            info = default!;
            long totalSize = stream.Length;
            if (totalSize < 12)
            {
                return false;
            }

            stream.Position = 0;
            Span<byte> riff = stackalloc byte[12];
            if (!ReadExact(stream, riff) || !IsRiffWave(riff))
            {
                return false;
            }

            ushort audioFormat = 0;
            int channels = 0;
            int sampleRate = 0;
            int bitsPerSample = 0;
            long dataBytes = 0;
            bool hasFmt = false;
            bool hasSmpl = false;
            uint? loopStart = null;
            uint? loopEnd = null;

            Span<byte> chunkHeader = stackalloc byte[8];
            Span<byte> metaBuf = stackalloc byte[60];
            long pos = 12;
            while (pos + 8 <= totalSize)
            {
                stream.Position = pos;
                if (!ReadExact(stream, chunkHeader))
                {
                    break;
                }

                uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader.Slice(4, 4));
                long payloadStart = pos + 8;
                if (chunkSize > (ulong)(totalSize - payloadStart))
                {
                    break;
                }

                if (chunkHeader[0] == (byte)'f' && chunkHeader[1] == (byte)'m' && chunkHeader[2] == (byte)'t' && chunkHeader[3] == (byte)' ' && chunkSize >= 16)
                {
                    if (ReadExact(stream, metaBuf.Slice(0, 16)))
                    {
                        audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(metaBuf.Slice(0, 2));
                        channels = BinaryPrimitives.ReadUInt16LittleEndian(metaBuf.Slice(2, 2));
                        sampleRate = BinaryPrimitives.ReadInt32LittleEndian(metaBuf.Slice(4, 4));
                        bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(metaBuf.Slice(14, 2));
                        hasFmt = true;
                    }
                }
                else if (chunkHeader[0] == (byte)'d' && chunkHeader[1] == (byte)'a' && chunkHeader[2] == (byte)'t' && chunkHeader[3] == (byte)'a')
                {
                    dataBytes = chunkSize;
                }
                else if (chunkHeader[0] == (byte)'s' && chunkHeader[1] == (byte)'m' && chunkHeader[2] == (byte)'p' && chunkHeader[3] == (byte)'l' && chunkSize >= 36)
                {
                    hasSmpl = true;
                    int readLen = chunkSize >= 60 ? 60 : 36;
                    if (ReadExact(stream, metaBuf.Slice(0, readLen)))
                    {
                        uint numLoops = BinaryPrimitives.ReadUInt32LittleEndian(metaBuf.Slice(28, 4));
                        if (numLoops > 0 && readLen >= 60)
                        {
                            loopStart = BinaryPrimitives.ReadUInt32LittleEndian(metaBuf.Slice(44, 4));
                            loopEnd = BinaryPrimitives.ReadUInt32LittleEndian(metaBuf.Slice(48, 4));
                        }
                    }
                }

                long nextPos = payloadStart + chunkSize + (chunkSize & 1u);
                if (nextPos <= pos || nextPos > totalSize)
                {
                    break;
                }

                pos = nextPos;
            }

            if (!hasFmt || channels <= 0 || sampleRate <= 0 || bitsPerSample <= 0)
            {
                return false;
            }

            int frameBytes = channels * Math.Max(1, bitsPerSample / 8);
            long sampleCount = frameBytes > 0 ? dataBytes / frameBytes : 0L;
            double duration = sampleRate > 0 ? (double)sampleCount / sampleRate : 0d;

            info = new WavInspectionInfo(
                audioFormat,
                channels,
                sampleRate,
                bitsPerSample,
                sampleCount,
                duration,
                hasSmpl,
                loopStart,
                loopEnd);
            return true;
        }

        private static bool AppendWavSmplChunkInPlace(
            Stream wavStream,
            uint loopStartSample,
            uint loopEndSample,
            int sampleRate)
        {
            const int smplPayloadSize = 60;
            const int smplChunkTotalSize = 8 + smplPayloadSize;

            long baseLen = wavStream.Length;
            long needsPad = baseLen & 1L;
            long projectedRiffPayload = baseLen + needsPad + smplChunkTotalSize - 8L;
            if (projectedRiffPayload < 0 || (ulong)projectedRiffPayload > uint.MaxValue)
            {
                return false;
            }

            wavStream.Seek(0, SeekOrigin.End);
            if (needsPad != 0)
            {
                wavStream.WriteByte(0);
            }

            Span<byte> span = stackalloc byte[smplChunkTotalSize];
            span.Clear();
            span[0] = (byte)'s';
            span[1] = (byte)'m';
            span[2] = (byte)'p';
            span[3] = (byte)'l';
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), smplPayloadSize);

            uint samplePeriodNs = sampleRate > 0
                ? (uint)Math.Clamp((long)Math.Round(1_000_000_000.0 / sampleRate), 1L, uint.MaxValue)
                : 22676u;

            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), samplePeriodNs);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(20, 4), 60u);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(36, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(52, 4), loopStartSample);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(56, 4), loopEndSample);
            wavStream.Write(span);

            Span<byte> riffSize = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(riffSize, (uint)projectedRiffPayload);
            wavStream.Seek(4, SeekOrigin.Begin);
            wavStream.Write(riffSize);
            return true;
        }

        private static bool ReadExact(Stream stream, Span<byte> buffer)
        {
            int total = 0;
            while (total < buffer.Length)
            {
                int read = stream.Read(buffer.Slice(total));
                if (read <= 0)
                {
                    return false;
                }

                total += read;
            }

            return true;
        }

        private static AudioMetadataDescriptor ExtractMetadataFromRaw(
            AudioClip clip,
            byte[]? rawData,
            AudioExportOptions? options)
        {
            int channels = clip.m_Channels;
            int sampleRate = clip.m_Frequency;
            int bitsPerSample = clip.m_BitsPerSample;
            double duration = clip.m_Length;
            long sampleCount = sampleRate > 0 && duration > 0d
                ? (long)Math.Round(sampleRate * duration)
                : 0L;
            bool isLooping = false;
            uint? loopStart = null;
            uint? loopEnd = null;
            UnityAudioCodec fsbCodec = UnityAudioCodec.None;

            if (rawData != null && rawData.Length > 0)
            {
                if (TryInspectFsb5Metadata(rawData, clip.m_SubsoundIndex, out var fsbInfo))
                {
                    fsbCodec = fsbInfo.Codec;
                    if (fsbInfo.Channels > 0)
                    {
                        channels = fsbInfo.Channels;
                    }
                    if (fsbInfo.SampleRate > 0)
                    {
                        sampleRate = fsbInfo.SampleRate;
                    }
                    if (fsbInfo.SampleCount > 0)
                    {
                        sampleCount = fsbInfo.SampleCount;
                        if (sampleRate > 0)
                        {
                            duration = (double)sampleCount / sampleRate;
                        }
                    }
                    if (fsbInfo.HasLoop)
                    {
                        isLooping = true;
                        loopStart = fsbInfo.LoopStart;
                        loopEnd = fsbInfo.LoopEnd;
                    }
                }
                else if (TryInspectWav(rawData, out var wavInfo))
                {
                    channels = wavInfo.Channels;
                    sampleRate = wavInfo.SampleRate;
                    bitsPerSample = wavInfo.BitsPerSample;
                    sampleCount = wavInfo.SampleCount;
                    duration = wavInfo.DurationSeconds;
                    if (wavInfo.HasSmplChunk && wavInfo.LoopStartSample.HasValue && wavInfo.LoopEndSample.HasValue)
                    {
                        isLooping = true;
                        loopStart = wavInfo.LoopStartSample;
                        loopEnd = wavInfo.LoopEndSample;
                    }
                }
            }

            if (options?.LoopOverride != null)
            {
                isLooping = options.LoopOverride.IsLooping;
                loopStart = isLooping ? options.LoopOverride.LoopStartSample : null;
                loopEnd = isLooping ? options.LoopOverride.LoopEndSample : null;
            }

            string compressionFormat = (clip.version != null && clip.version.Length > 0 && clip.version[0] < 5)
                ? clip.m_Type.ToString()
                : clip.m_CompressionFormat.ToString();

            return new AudioMetadataDescriptor
            {
                SchemaVersion = 1,
                Name = clip.m_Name ?? string.Empty,
                PathId = clip.m_PathID,
                SourceFile = clip.assetsFile?.fileName ?? string.Empty,
                Channels = channels,
                SampleRate = sampleRate,
                BitsPerSample = bitsPerSample,
                DurationSeconds = Math.Round(duration, 6),
                SampleCount = sampleCount,
                CompressionFormat = compressionFormat,
                Fsb5Codec = fsbCodec.ToString(),
                LoadType = clip.m_LoadType,
                SubsoundIndex = clip.m_SubsoundIndex,
                IsLooping = isLooping,
                LoopStartSample = loopStart,
                LoopEndSample = loopEnd
            };
        }

        private readonly record struct Fsb5ParsedInfo(
            UnityAudioCodec Codec,
            int Channels,
            int SampleRate,
            uint SampleCount,
            bool HasLoop,
            uint LoopStart,
            uint LoopEnd);

        private static bool TryInspectFsb5Metadata(byte[] data, int subsoundIndex, out Fsb5ParsedInfo info)
        {
            info = default;
            if (data.Length < 60
                || subsoundIndex < 0
                || data[0] != (byte)'F'
                || data[1] != (byte)'S'
                || data[2] != (byte)'B'
                || data[3] != (byte)'5')
            {
                return false;
            }

            using var ms = new MemoryStream(data, writable: false);
            using var reader = new BinaryReader(ms);
            ms.Position = 4;

            uint version = reader.ReadUInt32();
            uint numSamples = reader.ReadUInt32();
            uint sizeOfSampleHeaders = reader.ReadUInt32();
            uint sizeOfNameTable = reader.ReadUInt32();
            uint sizeOfData = reader.ReadUInt32();
            var codec = (UnityAudioCodec)reader.ReadUInt32();

            uint headerSize = version == 0 ? 64u : 60u;
            long sampleHeadersEnd = (long)headerSize + sizeOfSampleHeaders;
            if (numSamples == 0 || subsoundIndex >= numSamples || sampleHeadersEnd > data.Length)
            {
                return false;
            }

            ms.Position = headerSize;
            for (int i = 0; i < numSamples; i++)
            {
                if (ms.Position + 8 > sampleHeadersEnd)
                {
                    return false;
                }

                var meta = new UnityAudioSampleMetadata();
                meta.Read(reader);

                bool hasLoop = false;
                uint loopStart = 0;
                uint loopEnd = 0;

                if (meta.HasAnyChunks)
                {
                    bool moreChunks = true;
                    while (moreChunks)
                    {
                        if (ms.Position + 4 > sampleHeadersEnd)
                        {
                            return false;
                        }

                        uint rawChunk = reader.ReadUInt32();
                        moreChunks = (rawChunk & 1u) == 1u;
                        uint chunkSize = (rawChunk >> 1) & 0xFFFFFFu;
                        uint chunkType = (rawChunk >> 25) & 0x7Fu;
                        if (chunkSize > sampleHeadersEnd - ms.Position)
                        {
                            return false;
                        }

                        byte[] chunkData = reader.ReadBytes((int)chunkSize);
                        if (chunkData.Length < chunkSize)
                        {
                            return false;
                        }

                        if (chunkType == Fsb5ChunkChannels && chunkData.Length >= 1)
                        {
                            meta.NumChannels = chunkData[0];
                            meta.IsStereo = meta.NumChannels == 2;
                        }
                        else if (chunkType == Fsb5ChunkFrequency && chunkData.Length >= 4)
                        {
                            meta.FrequencyId = BinaryPrimitives.ReadUInt32LittleEndian(chunkData);
                        }
                        else if (chunkType == Fsb5ChunkLoop && chunkData.Length >= 8)
                        {
                            hasLoop = true;
                            loopStart = BinaryPrimitives.ReadUInt32LittleEndian(chunkData.AsSpan(0, 4));
                            loopEnd = BinaryPrimitives.ReadUInt32LittleEndian(chunkData.AsSpan(4, 4));
                        }
                    }
                }

                if (i == subsoundIndex)
                {
                    info = new Fsb5ParsedInfo(
                        codec,
                        meta.NumChannels,
                        meta.Frequency,
                        meta.SampleCount,
                        hasLoop,
                        loopStart,
                        loopEnd);
                    return true;
                }
            }

            return false;
        }

        private static bool IsRiffWave(ReadOnlySpan<byte> data)
        {
            return data.Length >= 12
                && data[0] == (byte)'R'
                && data[1] == (byte)'I'
                && data[2] == (byte)'F'
                && data[3] == (byte)'F'
                && data[8] == (byte)'W'
                && data[9] == (byte)'A'
                && data[10] == (byte)'V'
                && data[11] == (byte)'E';
        }

        private static string SanitizeFileName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(name.Length);
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
            }
            string result = sb.ToString().Trim();
            return result.Length == 0 ? "audio" : result;
        }
    }
}
