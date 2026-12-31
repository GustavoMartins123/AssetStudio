using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AssetStudio.Multimedia;

namespace AssetStudio
{
    public enum Fsb5ExportMode
    {
        PreserveEncoding,
        Decode,
        Wav
    }

    public static partial class AssetExportHelper
    {
        public static string DumpAsset(Object asset, AssemblyLoader? assemblies = null)
        {
            if (asset is MonoBehaviour behaviour && behaviour.serializedType?.m_Type == null && assemblies != null)
            {
                TypeTree? tree;
                lock (assemblies)
                    tree = behaviour.ConvertToTypeTree(assemblies);
                if (tree == null)
                    throw new InvalidDataException($"No assembly type for MonoBehaviour {asset.m_PathID}.");
                return behaviour.Dump(tree) ?? throw new InvalidDataException($"Cannot dump MonoBehaviour {asset.m_PathID}.");
            }
            return asset.Dump() ?? throw new InvalidDataException($"No TypeTree dump available for {asset.type} {asset.m_PathID}.");
        }

        public static void DumpAssetToWriter(Object asset, TextWriter writer, AssemblyLoader? assemblies = null)
        {
            ArgumentNullException.ThrowIfNull(asset);
            ArgumentNullException.ThrowIfNull(writer);

            TypeTree? tree = asset.serializedType?.m_Type;
            if (asset is MonoBehaviour behaviour && tree == null && assemblies != null)
            {
                lock (assemblies)
                {
                    tree = behaviour.ConvertToTypeTree(assemblies);
                }
                if (tree == null)
                {
                    throw new InvalidDataException($"No assembly type for MonoBehaviour {asset.m_PathID}.");
                }
            }

            if (tree == null)
            {
                throw new InvalidDataException($"No TypeTree dump available for {asset.type} {asset.m_PathID}.");
            }

            var assetsFile = asset.assetsFile ?? throw new InvalidDataException($"Cannot dump {asset.type} {asset.m_PathID}: missing serialized file.");
            var info = ResolveObjectInfoForDump(asset, assetsFile);
            using var source = assetsFile.reader.Clone();
            var objectReader = new ObjectReader(source, assetsFile, info);
            TypeTreeHelper.ReadTypeStringTo(writer, tree, objectReader);
        }

        public static void ExportDumpToFile(Object asset, string path, AssemblyLoader? assemblies = null)
        {
            ArgumentNullException.ThrowIfNull(asset);
            SafePathValidator.ValidateWritableOutputFilePath(path);
            EnsureParentDirectory(path);
            WriteStreamedTextFileAtomic(
                path,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                writer => DumpAssetToWriter(asset, writer, assemblies));
        }

        private static ObjectInfo ResolveObjectInfoForDump(Object asset, SerializedFile assetsFile)
        {
            if (assetsFile.TryGetObjectMetadata(asset.m_PathID, out long metaByteStart, out uint metaByteSize, out int metaClassId, out int metaTypeId))
            {
                if (asset.serializedType != null
                    || assetsFile.header == null
                    || assetsFile.header.m_Version >= SerializedFileFormatVersion.HasScriptTypeIndex)
                {
                    return new ObjectInfo
                    {
                        byteStart = metaByteStart,
                        byteSize = metaByteSize,
                        classID = metaClassId,
                        typeID = metaTypeId,
                        m_PathID = asset.m_PathID,
                        serializedType = asset.serializedType
                    };
                }

                if (assetsFile.ObjectInfoDic != null && assetsFile.ObjectInfoDic.TryGetValue(asset.m_PathID, out var legacyInfo) && legacyInfo != null)
                {
                    return legacyInfo;
                }
            }

            return new ObjectInfo
            {
                byteStart = asset.reader.byteStart,
                byteSize = asset.byteSize,
                classID = (int)asset.type,
                m_PathID = asset.m_PathID,
                serializedType = asset.serializedType
            };
        }

        public static string GetTextAssetExtension(string? name, string? container, Func<byte[]?> readData, bool restoreExtension)
        {
            if (restoreExtension)
            {
                if (!string.IsNullOrEmpty(container))
                {
                    var containerExt = Path.GetExtension(container);
                    if (!string.IsNullOrWhiteSpace(containerExt))
                    {
                        return SanitizeExtension(containerExt, ".txt");
                    }
                }

                if (readData() is { Length: > 0 } data)
                {
                    var detected = TextAssetBinaryFormatDetector.Detect(
                        data,
                        name,
                        container,
                        inspectArchiveEntries: false);
                    if (detected.IsBinaryFormat && !string.IsNullOrWhiteSpace(detected.RecommendedExtension))
                    {
                        return SanitizeExtension(detected.RecommendedExtension, ".txt");
                    }
                }

                if (!string.IsNullOrEmpty(name))
                {
                    var nameExt = Path.GetExtension(name);
                    if (!string.IsNullOrWhiteSpace(nameExt))
                    {
                        return SanitizeExtension(nameExt, ".txt");
                    }
                }
            }

            return ".txt";
        }

        public static string SanitizeExtension(string? extension, string fallback)
        {
            if (string.IsNullOrWhiteSpace(extension))
            {
                return fallback;
            }

            var raw = extension.Trim().TrimStart('.');
            if (string.IsNullOrWhiteSpace(raw))
            {
                return fallback;
            }

            var builder = new StringBuilder(raw.Length);
            foreach (var character in raw)
            {
                if (character < 32 || character is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*' or '.')
                {
                    continue;
                }

                builder.Append(character);
            }

            var sanitized = builder.ToString().Trim();
            if (string.IsNullOrWhiteSpace(sanitized))
            {
                return fallback;
            }

            if (sanitized.Length > 32)
            {
                sanitized = sanitized.Substring(0, 32);
            }

            return "." + sanitized;
        }

        public static string GetTextAssetBaseName(string fileName, string extension) =>
            extension.Length > 0 && fileName.Length > extension.Length && fileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
                ? fileName[..^extension.Length] : fileName;

        public static string GetFontExtension(Font font) =>
            font.m_FontData.AsSpan().StartsWith("OTTO"u8) ? ".otf" : ".ttf";

        public static string GetShaderName(Shader shader) => shader.DisplayName;

        public static string GetAudioExportExtension(AudioClip clip, byte[] header, Fsb5ExportMode mode)
        {
            if (!header.AsSpan().StartsWith("FSB5"u8))
                return new AudioClipConverter(clip).GetExtensionName();

            var codec = UnityAudioDecoder.DetectFsb5Codec(header);
            if (codec == UnityAudioCodec.None)
                throw new InvalidDataException("The FSB5 audio header has no valid codec.");
            return mode switch
            {
                Fsb5ExportMode.Wav => ".wav",
                Fsb5ExportMode.PreserveEncoding => codec == UnityAudioCodec.Vorbis ? ".ogg" : ".fsb",
                Fsb5ExportMode.Decode when IsManagedAudioCodec(codec) => ".wav",
                Fsb5ExportMode.Decode when codec == UnityAudioCodec.Vorbis => ".ogg",
                Fsb5ExportMode.Decode => throw new NotSupportedException($"No audio converter is available for FSB5 codec {codec}."),
                _ => throw new ArgumentOutOfRangeException(nameof(mode))
            };
        }

        public static bool ExportAudioClipToFile(
            AudioClip clip,
            Func<string, string?> reservePath,
            Fsb5ExportMode mode,
            bool dryRun = false,
            Func<AudioClip, byte[], byte[]?>? transcodeCompressedToWav = null,
            Action<string>? fileExported = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(clip);
            ArgumentNullException.ThrowIfNull(reservePath);
            cancellationToken.ThrowIfCancellationRequested();

            var resource = clip.m_AudioData;
            if (resource == null || resource.LongSize <= 0)
            {
                return false;
            }

            int headerLen = (int)Math.Min(64L, resource.LongSize);
            byte[] header = new byte[headerLen];
            int headerRead = 0;
            using (var session = resource.OpenReadSession())
            {
                while (headerRead < headerLen)
                {
                    int read = session.ReadSegment(headerRead, header, headerRead, headerLen - headerRead);
                    if (read <= 0)
                    {
                        break;
                    }
                    headerRead += read;
                }
            }

            if (headerRead == 0)
            {
                return false;
            }

            if (headerRead < headerLen)
            {
                Array.Resize(ref header, headerRead);
            }

            string extension = GetAudioExportExtension(clip, header, mode);
            string? path = reservePath(extension);
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            if (dryRun)
            {
                fileExported?.Invoke(path);
                return true;
            }

            bool isFsb5 = header.AsSpan().StartsWith("FSB5"u8);
            bool canStreamDirect = !isFsb5
                || string.Equals(extension, ".fsb", StringComparison.OrdinalIgnoreCase);
            if (canStreamDirect)
            {
                var budget = clip.assetsFile?.assetsManager?.MemoryBudget;
                WriteResourceExport(path, resource, budget, WorkPriority.Batch, cancellationToken);
                fileExported?.Invoke(path);
                return true;
            }

            var codec = UnityAudioDecoder.DetectFsb5Codec(header);
            if (string.Equals(extension, ".ogg", StringComparison.OrdinalIgnoreCase)
                && codec == UnityAudioCodec.Vorbis
                && !ResourceReader.EnableXorInversionHeuristic)
            {
                if (TryStreamFsb5VorbisToOggFile(clip, resource, path, fileExported, cancellationToken))
                {
                    return true;
                }
            }
            else if (string.Equals(extension, ".wav", StringComparison.OrdinalIgnoreCase))
            {
                if (IsManagedAudioCodec(codec) && !ResourceReader.EnableXorInversionHeuristic)
                {
                    if (TryStreamFsb5ManagedToWavFile(clip, path, fileExported, cancellationToken))
                    {
                        return true;
                    }

                    if (IsStreamablePcmCodec(codec)
                        && TryStreamFsb5PcmToWavFile(clip, resource, codec, path, fileExported, cancellationToken))
                    {
                        return true;
                    }
                }
                else if (!IsManagedAudioCodec(codec) && transcodeCompressedToWav == null)
                {
                    return ExportCompressedFsb5ToWavDirect(clip, resource, codec, path, fileExported, cancellationToken);
                }
            }

            byte[]? rawData = resource.GetData();
            if (rawData == null || rawData.Length == 0)
            {
                return false;
            }

            var audio = PrepareAudioExport(clip, rawData, mode, transcodeCompressedToWav, cancellationToken);
            rawData = null;
            WriteBytesExport(path, audio.Data);
            fileExported?.Invoke(path);
            return true;
        }

        private static bool ExportCompressedFsb5ToWavDirect(
            AudioClip clip,
            ResourceReader resource,
            UnityAudioCodec codec,
            string targetPath,
            Action<string>? fileExported,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SafePathValidator.ValidateWritableOutputFilePath(targetPath);
            EnsureParentDirectory(targetPath);

            bool vorbis = codec == UnityAudioCodec.Vorbis;
            string sourceTemp = Modding.MediaTempFiles.CreateUniquePath(
                AssetStudio.Storage.TempStorageRouter.Default.ResolveTempDirectory(requireFreeSpace: false),
                "assetstudio_audio_",
                vorbis ? ".ogg" : ".fsb");
            try
            {
                if (vorbis)
                {
                    bool reconstructed;
                    using (var tempFs = new FileStream(sourceTemp, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan))
                    {
                        reconstructed = UnityAudioDecoder.TryReconstructFsb5VorbisToStream(
                            resource,
                            clip.m_SubsoundIndex,
                            tempFs,
                            out string? vorbisError,
                            maxDurationSeconds: null,
                            cancellationToken);
                        if (!reconstructed && !string.IsNullOrEmpty(vorbisError))
                        {
                            throw new InvalidDataException(vorbisError);
                        }
                    }

                    if (!reconstructed)
                    {
                        throw new InvalidDataException($"Could not reconstruct Vorbis subsound {clip.m_SubsoundIndex}.");
                    }
                }
                else
                {
                    var budget = clip.assetsFile?.assetsManager?.MemoryBudget;
                    resource.WriteData(sourceTemp, budget, WorkPriority.Batch, cancellationToken);
                }

                cancellationToken.ThrowIfCancellationRequested();

                if (!Modding.AudioExportTranscoding.TryTranscodeToWavFile(
                    sourceTemp,
                    targetPath,
                    cancellationToken,
                    out string? transcodeError,
                    audioStreamIndex: vorbis ? 0 : clip.m_SubsoundIndex))
                {
                    throw new InvalidDataException(transcodeError ?? "Audio conversion failed.");
                }

                cancellationToken.ThrowIfCancellationRequested();
                fileExported?.Invoke(targetPath);
                return true;
            }
            catch
            {
                TryDeletePartialExport(targetPath);
                throw;
            }
            finally
            {
                Modding.MediaTempFiles.TryDeleteNow(sourceTemp);
            }
        }

        private static bool TryStreamFsb5VorbisToOggFile(
            AudioClip clip,
            ResourceReader resource,
            string targetPath,
            Action<string>? fileExported,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SafePathValidator.ValidateWritableOutputFilePath(targetPath);
            EnsureParentDirectory(targetPath);

            try
            {
                bool ok;
                using (var outFs = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan))
                {
                    ok = UnityAudioDecoder.TryReconstructFsb5VorbisToStream(
                        resource,
                        clip.m_SubsoundIndex,
                        outFs,
                        out _,
                        maxDurationSeconds: null,
                        cancellationToken);
                }

                if (!ok)
                {
                    TryDeletePartialExport(targetPath);
                    return false;
                }

                fileExported?.Invoke(targetPath);
                return true;
            }
            catch
            {
                TryDeletePartialExport(targetPath);
                throw;
            }
        }

        private static bool TryStreamFsb5ManagedToWavFile(
            AudioClip clip,
            string targetPath,
            Action<string>? fileExported,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!UnityAudioDecoder.TryOpenPcmStream(clip, out IAudioPcmStream? pcmStream, out _, downmixToStereo: false)
                || pcmStream == null)
            {
                return false;
            }

            SafePathValidator.ValidateWritableOutputFilePath(targetPath);
            EnsureParentDirectory(targetPath);

            try
            {
                using (pcmStream)
                using (var outFs = new FileStream(targetPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.SequentialScan))
                {
                    pcmStream.WriteToWavStream(outFs, loopInfo: null, cancellationToken);
                }

                fileExported?.Invoke(targetPath);
                return true;
            }
            catch
            {
                TryDeletePartialExport(targetPath);
                throw;
            }
        }

        public static (string Extension, byte[] Data) PrepareAudioExport(AudioClip clip, byte[] data, Fsb5ExportMode mode,
            Func<AudioClip, byte[], byte[]?>? transcodeCompressedToWav = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string extension = GetAudioExportExtension(clip, data, mode);
            if (!data.AsSpan().StartsWith("FSB5"u8) || extension == ".fsb")
                return (extension, data);

            var codec = UnityAudioDecoder.DetectFsb5Codec(data);
            byte[]? converted = extension switch
            {
                ".ogg" => UnityAudioDecoder.ConvertToOgg(data, clip.m_SubsoundIndex),
                ".wav" when IsManagedAudioCodec(codec) => UnityAudioDecoder.ConvertToWav(data, clip.m_SubsoundIndex),
                ".wav" when transcodeCompressedToWav != null => transcodeCompressedToWav(clip, data),
                ".wav" => Modding.AudioExportTranscoding.ConvertCompressedClip(clip, data, cancellationToken),
                _ => throw new NotSupportedException($"No {extension} converter is available for FSB5 codec {codec}.")
            };
            return converted is { Length: > 0 } ? (extension, converted) :
                throw new InvalidDataException($"Could not convert FSB5 {codec} subsound {clip.m_SubsoundIndex}.");
        }

        private static bool IsStreamablePcmCodec(UnityAudioCodec codec) =>
            codec is UnityAudioCodec.Pcm8 or UnityAudioCodec.Pcm16 or UnityAudioCodec.Pcm24
                or UnityAudioCodec.Pcm32 or UnityAudioCodec.PcmFloat;

        private static bool TryStreamFsb5PcmToWavFile(
            AudioClip clip,
            ResourceReader resource,
            UnityAudioCodec codec,
            string targetPath,
            Action<string>? fileExported,
            CancellationToken cancellationToken)
        {
            // Keep XOR-heuristic edge cases on the legacy full-buffer decoder path.
            if (ResourceReader.EnableXorInversionHeuristic)
            {
                return false;
            }

            long resourceSize = resource.LongSize;
            int subsoundIndex = clip.m_SubsoundIndex;
            if (resourceSize < 60 || subsoundIndex < 0)
            {
                return false;
            }

            using var readSession = resource.OpenReadSession();
            byte[] fixedHeader = new byte[64];
            int fixedHeaderLen = (int)Math.Min(64L, resourceSize);
            readSession.ReadSegment(0, fixedHeader, 0, fixedHeaderLen);
            if (fixedHeaderLen < 60 || !fixedHeader.AsSpan(0, 4).SequenceEqual("FSB5"u8))
            {
                return false;
            }

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader.AsSpan(4, 4));
            uint numSamples = BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader.AsSpan(8, 4));
            uint sizeOfSampleHeaders = BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader.AsSpan(12, 4));
            uint sizeOfNameTable = BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader.AsSpan(16, 4));
            uint sizeOfData = BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader.AsSpan(20, 4));

            uint headerSize = version == 0 ? 64u : 60u;
            long sampleHeadersEnd = (long)headerSize + sizeOfSampleHeaders;
            long audioDataStart = sampleHeadersEnd + sizeOfNameTable;
            if (resourceSize < headerSize
                || numSamples == 0
                || subsoundIndex >= numSamples
                || (long)numSamples * 8 > sizeOfSampleHeaders
                || sizeOfSampleHeaders > int.MaxValue
                || sampleHeadersEnd > resourceSize
                || audioDataStart > resourceSize)
            {
                return false;
            }

            byte[] sampleHeaderBytes = new byte[sizeOfSampleHeaders];
            if (sizeOfSampleHeaders > 0)
            {
                readSession.ReadSegment(headerSize, sampleHeaderBytes, 0, (int)sizeOfSampleHeaders);
            }

            var sampleMetadatas = new List<UnityAudioSampleMetadata>((int)numSamples);
            using (var headerStream = new MemoryStream(sampleHeaderBytes, writable: false))
            using (var headerReader = new BinaryReader(headerStream))
            {
                for (uint i = 0; i < numSamples; i++)
                {
                    if (headerStream.Position + 8 > sampleHeaderBytes.Length)
                    {
                        return false;
                    }

                    var meta = new UnityAudioSampleMetadata();
                    meta.Read(headerReader);
                    if (meta.HasAnyChunks)
                    {
                        bool moreChunks = true;
                        while (moreChunks)
                        {
                            if (headerStream.Position + 4 > sampleHeaderBytes.Length)
                            {
                                return false;
                            }

                            uint rawChunk = headerReader.ReadUInt32();
                            moreChunks = (rawChunk & 1) == 1;
                            uint chunkSize = (rawChunk >> 1) & 0xFFFFFF;
                            uint chunkType = (rawChunk >> 25) & 0x7F;
                            if (chunkSize > sampleHeaderBytes.Length - headerStream.Position)
                            {
                                return false;
                            }

                            byte[] chunkData = headerReader.ReadBytes((int)chunkSize);
                            if (chunkData.Length < chunkSize)
                            {
                                return false;
                            }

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
                    }

                    sampleMetadatas.Add(meta);
                }
            }

            var activeSample = sampleMetadatas[subsoundIndex];
            if (activeSample.NumChannels <= 0 || activeSample.NumChannels > 16 || activeSample.Frequency <= 0)
            {
                return false;
            }

            long sampleOffset64 = audioDataStart + activeSample.DataOffset;
            long nextDataOffset = (subsoundIndex + 1 < sampleMetadatas.Count)
                ? sampleMetadatas[subsoundIndex + 1].DataOffset
                : sizeOfData;
            long sampleSize64 = nextDataOffset - activeSample.DataOffset;
            if (sampleOffset64 < 0
                || sampleSize64 <= 0
                || sampleOffset64 > resourceSize - sampleSize64)
            {
                return false;
            }

            int bytesPerSample = codec switch
            {
                UnityAudioCodec.Pcm8 => 1,
                UnityAudioCodec.Pcm16 => 2,
                UnityAudioCodec.Pcm24 => 3,
                UnityAudioCodec.Pcm32 => 4,
                UnityAudioCodec.PcmFloat => 4,
                _ => 0
            };
            if (bytesPerSample == 0)
            {
                return false;
            }

            long sampleLength64 = (long)activeSample.SampleCount * activeSample.NumChannels;
            long maxSamplesFromPayload = sampleSize64 / bytesPerSample + 1024;
            long wavDataBytes64 = sampleLength64 * 2;
            if (sampleLength64 <= 0
                || sampleLength64 > maxSamplesFromPayload
                || wavDataBytes64 <= 0
                || (ulong)wavDataBytes64 + 36UL > uint.MaxValue)
            {
                return false;
            }

            uint wavDataBytes = (uint)wavDataBytes64;
            int channels = activeSample.NumChannels;
            int sampleRate = activeSample.Frequency;
            long readableSamples = Math.Min(sampleLength64, sampleSize64 / bytesPerSample);
            long trailingZeroSamples = sampleLength64 - readableSamples;

            SafePathValidator.ValidateWritableOutputFilePath(targetPath);
            EnsureParentDirectory(targetPath);

            // 65,520 is divisible by 1, 2, 3, and 4 so every streamed chunk aligns cleanly to whole PCM samples.
            const int AlignedChunkBytes = 65520;
            byte[] srcBuffer = ArrayPool<byte>.Shared.Rent(AlignedChunkBytes);
            byte[]? outBuffer = codec == UnityAudioCodec.Pcm16
                ? null
                : ArrayPool<byte>.Shared.Rent((AlignedChunkBytes / bytesPerSample) * 2);

            try
            {
                using (var outFs = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan))
                {
                    Span<byte> wavHeader = stackalloc byte[44];
                    "RIFF"u8.CopyTo(wavHeader);
                    BinaryPrimitives.WriteUInt32LittleEndian(wavHeader.Slice(4, 4), (uint)(wavDataBytes + 36));
                    "WAVE"u8.CopyTo(wavHeader.Slice(8, 4));
                    "fmt "u8.CopyTo(wavHeader.Slice(12, 4));
                    BinaryPrimitives.WriteInt32LittleEndian(wavHeader.Slice(16, 4), 16);
                    BinaryPrimitives.WriteInt16LittleEndian(wavHeader.Slice(20, 2), 1); // PCM
                    BinaryPrimitives.WriteInt16LittleEndian(wavHeader.Slice(22, 2), (short)channels);
                    BinaryPrimitives.WriteInt32LittleEndian(wavHeader.Slice(24, 4), sampleRate);
                    BinaryPrimitives.WriteInt32LittleEndian(wavHeader.Slice(28, 4), sampleRate * channels * 2);
                    BinaryPrimitives.WriteInt16LittleEndian(wavHeader.Slice(32, 2), (short)(channels * 2));
                    BinaryPrimitives.WriteInt16LittleEndian(wavHeader.Slice(34, 2), 16);
                    "data"u8.CopyTo(wavHeader.Slice(36, 4));
                    BinaryPrimitives.WriteUInt32LittleEndian(wavHeader.Slice(40, 4), wavDataBytes);
                    outFs.Write(wavHeader);

                    long samplesWritten = 0;
                    int maxSamplesPerChunk = AlignedChunkBytes / bytesPerSample;
                    while (samplesWritten < readableSamples)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int chunkSamples = (int)Math.Min(maxSamplesPerChunk, readableSamples - samplesWritten);
                        int chunkSrcBytes = chunkSamples * bytesPerSample;
                        readSession.ReadSegment(sampleOffset64 + samplesWritten * bytesPerSample, srcBuffer, 0, chunkSrcBytes);

                        if (codec == UnityAudioCodec.Pcm16)
                        {
                            outFs.Write(srcBuffer, 0, chunkSrcBytes);
                        }
                        else
                        {
                            byte[] dst = outBuffer!;
                            switch (codec)
                            {
                                case UnityAudioCodec.Pcm8:
                                    for (int i = 0; i < chunkSamples; i++)
                                    {
                                        short s = (short)((srcBuffer[i] - 128) * 256);
                                        dst[i * 2] = (byte)(s & 0xFF);
                                        dst[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
                                    }
                                    break;

                                case UnityAudioCodec.Pcm24:
                                    for (int i = 0; i < chunkSamples; i++)
                                    {
                                        int srcOff = i * 3;
                                        dst[i * 2] = srcBuffer[srcOff + 1];
                                        dst[i * 2 + 1] = srcBuffer[srcOff + 2];
                                    }
                                    break;

                                case UnityAudioCodec.Pcm32:
                                    for (int i = 0; i < chunkSamples; i++)
                                    {
                                        int srcOff = i * 4;
                                        dst[i * 2] = srcBuffer[srcOff + 2];
                                        dst[i * 2 + 1] = srcBuffer[srcOff + 3];
                                    }
                                    break;

                                case UnityAudioCodec.PcmFloat:
                                    for (int i = 0; i < chunkSamples; i++)
                                    {
                                        float f = BinaryPrimitives.ReadSingleLittleEndian(srcBuffer.AsSpan(i * 4, 4));
                                        short s;
                                        if (float.IsNaN(f))
                                        {
                                            s = 0;
                                        }
                                        else
                                        {
                                            float clamped = Math.Clamp(f, -1f, 1f);
                                            float scaled = clamped < 0f ? clamped * 32768f : clamped * 32767f;
                                            s = (short)Math.Clamp((int)MathF.Round(scaled), short.MinValue, short.MaxValue);
                                        }
                                        dst[i * 2] = (byte)(s & 0xFF);
                                        dst[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
                                    }
                                    break;
                            }

                            outFs.Write(dst, 0, chunkSamples * 2);
                        }

                        samplesWritten += chunkSamples;
                    }

                    if (trailingZeroSamples > 0)
                    {
                        long zeroBytesRemaining = trailingZeroSamples * 2;
                        Array.Clear(srcBuffer, 0, (int)Math.Min(AlignedChunkBytes, zeroBytesRemaining));
                        while (zeroBytesRemaining > 0)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            int zeroChunk = (int)Math.Min(AlignedChunkBytes, zeroBytesRemaining);
                            outFs.Write(srcBuffer, 0, zeroChunk);
                            zeroBytesRemaining -= zeroChunk;
                        }
                    }
                }

                fileExported?.Invoke(targetPath);
                return true;
            }
            catch
            {
                TryDeletePartialExport(targetPath);
                throw;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(srcBuffer);
                if (outBuffer != null)
                {
                    ArrayPool<byte>.Shared.Return(outBuffer);
                }
            }
        }

        private static bool IsManagedAudioCodec(UnityAudioCodec codec) =>
            codec is UnityAudioCodec.Pcm8 or UnityAudioCodec.Pcm16 or UnityAudioCodec.Pcm24 or UnityAudioCodec.Pcm32
                or UnityAudioCodec.PcmFloat or UnityAudioCodec.ImaAdpcm or UnityAudioCodec.Gcadpcm or UnityAudioCodec.Fadpcm;

        public static string SanitizeExportFileName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "unnamed";

            var invalidChars = Path.GetInvalidFileNameChars();
            var builder = new StringBuilder(name.Length);
            foreach (var character in name)
            {
                builder.Append(character < 32
                    || character is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*'
                    || Array.IndexOf(invalidChars, character) >= 0
                    ? '_'
                    : character);
            }

            name = builder.ToString().Trim().TrimEnd(' ', '.');
            if (string.IsNullOrWhiteSpace(name))
            {
                return "unnamed";
            }

            while (name.Contains("..", StringComparison.Ordinal))
            {
                name = name.Replace("..", "_", StringComparison.Ordinal);
            }

            name = name.Trim().TrimEnd(' ', '.');
            if (string.IsNullOrWhiteSpace(name))
            {
                return "unnamed";
            }

            if (name.Length > 120)
            {
                name = name.Substring(0, 120).TrimEnd(' ', '.');
                if (string.IsNullOrWhiteSpace(name))
                {
                    return "unnamed";
                }
            }

            var dotIndex = name.IndexOf('.');
            var deviceName = (dotIndex >= 0 ? name.Substring(0, dotIndex) : name).Trim().ToUpperInvariant();
            if (deviceName is "CON" or "PRN" or "AUX" or "NUL"
                or "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9"
                or "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9")
            {
                name = "_" + name;
                if (name.Length > 120)
                {
                    name = name.Substring(0, 120).TrimEnd(' ', '.');
                }
            }

            return name;
        }

        public static void TryDeletePartialExport(string filePath)
        {
            try
            {
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
            }
            catch
            {
            }
        }

        public static string ResolveSafeExportPath(string exportRoot, string relativePath, bool validateNoSymlinkEscape = true)
        {
            return SafePathValidator.ResolveSafeOutputPath(exportRoot, relativePath, validateNoSymlinkEscape);
        }

        public static bool TryResolveSafeExportPath(
            string exportRoot,
            string? relativePath,
            out string fullPath,
            out string? error,
            bool validateNoSymlinkEscape = true)
        {
            return SafePathValidator.TryResolveSafeOutputPath(
                exportRoot,
                relativePath,
                out fullPath,
                out error,
                validateNoSymlinkEscape);
        }

        public static string ReserveSafeExportPath(
            string exportRoot,
            string relativePath,
            ISet<string> reservedPaths,
            bool checkExistingOnDisk = false,
            bool? caseSensitive = null)
        {
            return SafePathValidator.ReserveUniqueSafeOutputPath(
                exportRoot,
                relativePath,
                reservedPaths,
                checkExistingOnDisk,
                caseSensitive);
        }

        private static string PrepareSafePathUnderRoot(string exportRoot, string relativePath)
        {
            string resolvedPath = SafePathValidator.ResolveSafeOutputPath(exportRoot, relativePath, validateNoSymlinkEscape: true);
            string? parentDirectory = Path.GetDirectoryName(resolvedPath);
            if (!string.IsNullOrEmpty(parentDirectory))
            {
                SafePathValidator.ValidateNoSymlinkEscape(exportRoot, parentDirectory, allowEqualToRoot: true);
                Directory.CreateDirectory(parentDirectory);
            }

            SafePathValidator.ValidateNoSymlinkEscape(exportRoot, resolvedPath, allowEqualToRoot: false);
            return resolvedPath;
        }

        public static void WriteBytesExport(string filePath, byte[] data)
        {
            SafePathValidator.ValidateWritableOutputFilePath(filePath);
            try
            {
                using var file = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
                file.Write(data, 0, data.Length);
            }
            catch
            {
                TryDeletePartialExport(filePath);
                throw;
            }
        }

        public static void WriteResourceExport(
            string filePath,
            ResourceReader resource,
            MemoryBudgetTracker? memoryBudget = null,
            WorkPriority priority = WorkPriority.Batch,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(resource);
            SafePathValidator.ValidateWritableOutputFilePath(filePath);
            EnsureParentDirectory(filePath);
            try
            {
                resource.WriteData(filePath, memoryBudget, priority, cancellationToken);
            }
            catch
            {
                TryDeletePartialExport(filePath);
                throw;
            }
        }

        public static string WriteBytesExportUnderRoot(string exportRoot, string relativePath, byte[] data)
        {
            string targetPath = PrepareSafePathUnderRoot(exportRoot, relativePath);
            WriteBytesExport(targetPath, data);
            return targetPath;
        }

        public static void WriteTextExport(string filePath, string text)
        {
            SafePathValidator.ValidateWritableOutputFilePath(filePath);
            try
            {
                using var file = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
                using var writer = new StreamWriter(file, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                writer.Write(text);
            }
            catch
            {
                TryDeletePartialExport(filePath);
                throw;
            }
        }

        public static string WriteTextExportUnderRoot(string exportRoot, string relativePath, string text)
        {
            string targetPath = PrepareSafePathUnderRoot(exportRoot, relativePath);
            WriteTextExport(targetPath, text);
            return targetPath;
        }

        public static bool ExportMeshToObj(Mesh mesh, string objPath)
        {
            SafePathValidator.ValidateWritableOutputFilePath(objPath);
            using var meshLease = mesh.AcquireProcessedDataLease();
            if (mesh.m_VertexCount <= 0 || mesh.m_Vertices == null || mesh.m_Vertices.Length == 0)
            {
                return false;
            }

            var vertexComponentCount = mesh.m_Vertices.Length / mesh.m_VertexCount;
            if (vertexComponentCount < 3)
            {
                return false;
            }

            vertexComponentCount = Math.Min(vertexComponentCount, 4);
            var uvs = mesh.m_UV0;
            var normals = mesh.m_Normals;
            var uvComponentCount = uvs != null && uvs.Length >= mesh.m_VertexCount * 2
                ? Math.Min(uvs.Length / mesh.m_VertexCount, 4)
                : 0;
            var normalComponentCount = normals != null && normals.Length >= mesh.m_VertexCount * 3
                ? Math.Min(normals.Length / mesh.m_VertexCount, 4)
                : 0;
            var hasUvs = uvComponentCount >= 2;
            var hasNormals = normalComponentCount >= 3;

            try
            {
                using var writer = new StreamWriter(
                    objPath,
                    append: false,
                    encoding: new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                    bufferSize: 64 * 1024);
                var groupName = FixObjGroupName(mesh.m_Name);
                writer.Write("g ");
                writer.WriteLine(groupName);

                Span<char> numBuf = stackalloc char[32];

                for (int vertex = 0; vertex < mesh.m_VertexCount; vertex++)
                {
                    int vBase = vertex * vertexComponentCount;
                    writer.Write("v ");
                    WriteCleanFloat(writer, -mesh.m_Vertices[vBase], numBuf);
                    writer.Write(' ');
                    WriteCleanFloat(writer, mesh.m_Vertices[vBase + 1], numBuf);
                    writer.Write(' ');
                    WriteCleanFloat(writer, mesh.m_Vertices[vBase + 2], numBuf);
                    writer.WriteLine();
                }

                if (hasUvs)
                {
                    for (int vertex = 0; vertex < mesh.m_VertexCount; vertex++)
                    {
                        int uvBase = vertex * uvComponentCount;
                        writer.Write("vt ");
                        WriteCleanFloat(writer, uvs![uvBase], numBuf);
                        writer.Write(' ');
                        WriteCleanFloat(writer, uvs[uvBase + 1], numBuf);
                        writer.WriteLine();
                    }
                }

                if (hasNormals)
                {
                    for (int vertex = 0; vertex < mesh.m_VertexCount; vertex++)
                    {
                        int nBase = vertex * normalComponentCount;
                        writer.Write("vn ");
                        WriteCleanFloat(writer, -normals![nBase], numBuf);
                        writer.Write(' ');
                        WriteCleanFloat(writer, normals[nBase + 1], numBuf);
                        writer.Write(' ');
                        WriteCleanFloat(writer, normals[nBase + 2], numBuf);
                        writer.WriteLine();
                    }
                }

                var firstIndex = 0;
                for (var subMeshIndex = 0; subMeshIndex < mesh.m_SubMeshes.Length && firstIndex < mesh.m_Indices.Count; subMeshIndex++)
                {
                    writer.Write("g ");
                    writer.Write(groupName);
                    writer.Write('_');
                    WriteUInt64(writer, (ulong)subMeshIndex, numBuf);
                    writer.WriteLine();

                    var requestedIndexCount = (long)mesh.m_SubMeshes[subMeshIndex].indexCount;
                    var availableIndexCount = mesh.m_Indices.Count - firstIndex;
                    var indexCount = (int)Math.Min(requestedIndexCount, availableIndexCount);
                    var faceCount = indexCount / 3;
                    for (var face = 0; face < faceCount; face++)
                    {
                        var faceStart = firstIndex + face * 3;
                        var first = mesh.m_Indices[faceStart + 2];
                        var second = mesh.m_Indices[faceStart + 1];
                        var third = mesh.m_Indices[faceStart];
                        if (first >= mesh.m_VertexCount || second >= mesh.m_VertexCount || third >= mesh.m_VertexCount)
                        {
                            continue;
                        }

                        writer.Write("f ");
                        WriteObjVertexReference(writer, first, hasUvs, hasNormals, numBuf);
                        writer.Write(' ');
                        WriteObjVertexReference(writer, second, hasUvs, hasNormals, numBuf);
                        writer.Write(' ');
                        WriteObjVertexReference(writer, third, hasUvs, hasNormals, numBuf);
                        writer.WriteLine();
                    }
                    firstIndex += indexCount;
                }

                return true;
            }
            catch
            {
                TryDeletePartialExport(objPath);
                throw;
            }
        }

        private static void WriteObjVertexReference(StreamWriter writer, uint zeroBasedIndex, bool hasUvs, bool hasNormals, Span<char> numBuf)
        {
            ulong oneBased = (ulong)zeroBasedIndex + 1UL;
            if (hasUvs && hasNormals)
            {
                WriteUInt64(writer, oneBased, numBuf);
                writer.Write('/');
                WriteUInt64(writer, oneBased, numBuf);
                writer.Write('/');
                WriteUInt64(writer, oneBased, numBuf);
                return;
            }
            if (hasUvs)
            {
                WriteUInt64(writer, oneBased, numBuf);
                writer.Write('/');
                WriteUInt64(writer, oneBased, numBuf);
                return;
            }
            if (hasNormals)
            {
                WriteUInt64(writer, oneBased, numBuf);
                writer.Write("//");
                WriteUInt64(writer, oneBased, numBuf);
                return;
            }
            WriteUInt64(writer, oneBased, numBuf);
        }

        private static void WriteUInt64(StreamWriter writer, ulong value, Span<char> buffer)
        {
            if (value.TryFormat(buffer, out int written, default, CultureInfo.InvariantCulture))
            {
                writer.Write(buffer[..written]);
            }
            else
            {
                writer.Write(value.ToString(CultureInfo.InvariantCulture));
            }
        }

        private static void WriteCleanFloat(StreamWriter writer, float value, Span<char> buffer)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
            {
                writer.Write('0');
                return;
            }
            if (value.TryFormat(buffer, out int written, default, CultureInfo.InvariantCulture))
            {
                writer.Write(buffer[..written]);
            }
            else
            {
                writer.Write(value.ToString(CultureInfo.InvariantCulture));
            }
        }

        private static string FixObjGroupName(string? name)
        {
            return SanitizeExportFileName(name)
                .Replace(' ', '_')
                .Replace('\t', '_');
        }

        public static HashSet<Texture2D> BuildKnownNormalMapLookup(IReadOnlyList<SerializedFile> filesSnapshot)
        {
            return BuildKnownNormalMapLookupForMaterials(
                filesSnapshot?.SelectMany(file => file.SnapshotObjects()).OfType<Material>() ?? Enumerable.Empty<Material>());
        }

        public static HashSet<(SerializedFile File, long PathId)> BuildKnownNormalMapKeys(IReadOnlyList<SerializedFile> filesSnapshot)
        {
            return BuildKnownNormalMapKeysForMaterials(
                filesSnapshot?.SelectMany(file => file.SnapshotObjects()).OfType<Material>() ?? Enumerable.Empty<Material>());
        }

        internal static HashSet<(SerializedFile File, long PathId)> BuildKnownNormalMapKeysForMaterials(IEnumerable<Material> materials)
        {
            var result = new HashSet<(SerializedFile File, long PathId)>();
            foreach (var material in materials)
            {
                if (material?.m_SavedProperties?.m_TexEnvs is not { } textures)
                {
                    continue;
                }

                foreach (var entry in textures)
                {
                    if (entry.Key == null
                        || (!entry.Key.Contains("Bump", StringComparison.OrdinalIgnoreCase)
                            && !entry.Key.Contains("Normal", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    var texPtr = entry.Value?.m_Texture;
                    if (texPtr == null || texPtr.IsNull)
                    {
                        continue;
                    }

                    if (texPtr.TryGetAssetsFile(out var targetFile) && targetFile != null)
                    {
                        result.Add((targetFile, texPtr.m_PathID));
                    }
                    else if (texPtr.TryGet<Texture2D>(out var texture) && texture?.assetsFile != null)
                    {
                        result.Add((texture.assetsFile, texture.m_PathID));
                    }
                }
            }

            return result;
        }

        internal static HashSet<Texture2D> BuildKnownNormalMapLookupForMaterials(IEnumerable<Material> materials)
        {
            var result = new HashSet<Texture2D>(ReferenceEqualityComparer.Instance);
            foreach (var material in materials)
            {
                if (material.m_SavedProperties?.m_TexEnvs is not { } textures)
                {
                    continue;
                }

                foreach (var entry in textures)
                {
                    if (entry.Key != null
                        && (entry.Key.Contains("Bump", StringComparison.OrdinalIgnoreCase)
                            || entry.Key.Contains("Normal", StringComparison.OrdinalIgnoreCase))
                        && entry.Value?.m_Texture != null
                        && entry.Value.m_Texture.TryGet<Texture2D>(out var texture)
                        && texture != null)
                    {
                        result.Add(texture);
                    }
                }
            }

            return result;
        }

        public static bool ExportMeshToObjUnderRoot(Mesh mesh, string exportRoot, string relativePath, out string writtenPath)
        {
            writtenPath = PrepareSafePathUnderRoot(exportRoot, relativePath);
            return ExportMeshToObj(mesh, writtenPath);
        }

        public static bool ExportTextureToFile(Texture2D texture, string path, ImageFormat format,
            bool isKnownNormalMap, int webpQuality = 90, bool webpLossless = false)
        {
            SafePathValidator.ValidateWritableOutputFilePath(path);
            using var image = texture.ConvertToImage(flip: true, unpackNormalMap: true, forceNormalMapUnpack: isKnownNormalMap);
            if (image == null) return false;
            EnsureParentDirectory(path);
            try
            {
                using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                image.WriteToStream(file, format, webpQuality, webpLossless);
                return true;
            }
            catch
            {
                TryDeletePartialExport(path);
                throw;
            }
        }

        public static bool ExportTextureToFileUnderRoot(
            Texture2D texture,
            string exportRoot,
            string relativePath,
            ImageFormat format,
            bool isKnownNormalMap,
            out string writtenPath,
            int webpQuality = 90,
            bool webpLossless = false)
        {
            writtenPath = PrepareSafePathUnderRoot(exportRoot, relativePath);
            return ExportTextureToFile(texture, writtenPath, format, isKnownNormalMap, webpQuality, webpLossless);
        }

        public static int ExportTextureSlices(Texture2DArrayConverter converter, string name, ImageFormat format,
            Func<string, string?> reservePath, int webpQuality = 90, bool webpLossless = false,
            bool dryRun = false, Action<string>? fileExported = null, CancellationToken cancellationToken = default)
        {
            int exported = 0;
            if (dryRun)
            {
                for (int slice = 0; slice < converter.SliceCount; slice++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string? path = reservePath(converter.GetSliceName(name, slice));
                    if (path == null) continue;
                    fileExported?.Invoke(path);
                    exported++;
                }
                return exported;
            }

            int nextExpectedSlice = 0;
            converter.ForEachDecodedSlice(flip: true, (slice, image) =>
            {
                using (image)
                {
                    if (slice != nextExpectedSlice)
                    {
                        throw new InvalidDataException($"Could not decode '{name}' slice {nextExpectedSlice}.");
                    }

                    if (image == null)
                    {
                        throw new InvalidDataException($"Could not decode '{name}' slice {slice}.");
                    }

                    nextExpectedSlice++;
                    string? path = reservePath(converter.GetSliceName(name, slice));
                    if (path == null) return;
                    SafePathValidator.ValidateWritableOutputFilePath(path);
                    try
                    {
                        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan);
                        image.WriteToStream(file, format, webpQuality, webpLossless);
                    }
                    catch
                    {
                        TryDeletePartialExport(path);
                        throw;
                    }
                    fileExported?.Invoke(path);
                    exported++;
                }
            }, cancellationToken);

            if (nextExpectedSlice < converter.SliceCount)
            {
                throw new InvalidDataException($"Could not decode '{name}' slice {nextExpectedSlice}.");
            }

            return exported;
        }

        public static void ExportShaderToFile(Shader shader, string path) =>
            ExportShaderToFile(shader, path, CancellationToken.None);

        public static void ExportShaderToFile(Shader shader, string path, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(shader);
            SafePathValidator.ValidateWritableOutputFilePath(path);
            EnsureParentDirectory(path);
            try
            {
                using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                using var writer = new StreamWriter(
                    file,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                    bufferSize: 64 * 1024);
                shader.Convert(writer, cancellationToken);
            }
            catch
            {
                TryDeletePartialExport(path);
                throw;
            }
        }

        public static string ExportShaderToFileUnderRoot(Shader shader, string exportRoot, string relativePath) =>
            ExportShaderToFileUnderRoot(shader, exportRoot, relativePath, CancellationToken.None);

        public static string ExportShaderToFileUnderRoot(
            Shader shader,
            string exportRoot,
            string relativePath,
            CancellationToken cancellationToken)
        {
            string targetPath = PrepareSafePathUnderRoot(exportRoot, relativePath);
            ExportShaderToFile(shader, targetPath, cancellationToken);
            return targetPath;
        }
    }
}
