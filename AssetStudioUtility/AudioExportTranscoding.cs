using System;
using System.IO;
using System.Threading;

namespace AssetStudio.Modding;

public delegate bool AudioTranscodeToWav(string inputPath, string outputPath, CancellationToken cancellationToken);

public static class AudioExportTranscoding
{
    private static AudioTranscodeToWav? s_defaultTranscoder;

    public static AudioTranscodeToWav? DefaultTranscoder
    {
        get => Volatile.Read(ref s_defaultTranscoder);
        set => Volatile.Write(ref s_defaultTranscoder, value);
    }

    public static bool IsFsb5Header(byte[]? data) => data.AsSpan().StartsWith("FSB5"u8);

    public static bool TryTranscodeToWavFile(
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken,
        out string? error,
        int audioStreamIndex = 0,
        AudioTranscodeToWav? transcoder = null)
    {
        error = null;
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            error = $"Audio source file not found: '{sourcePath}'.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            error = "Audio destination path cannot be empty.";
            return false;
        }

        try
        {
            string? parentDir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            var selectedTranscoder = transcoder ?? DefaultTranscoder;
            if (selectedTranscoder == null)
            {
                var result = FFmpegAudioTranscoder.TryTranscodeToPcmWav(
                    sourcePath,
                    destinationPath,
                    cancellationToken,
                    audioStreamIndex: audioStreamIndex);
                if (!result.Success)
                {
                    error = $"Audio conversion failed: {result.Error}";
                    MediaTempFiles.TryDeleteNow(destinationPath);
                    return false;
                }
            }
            else if (!selectedTranscoder(sourcePath, destinationPath, cancellationToken) || !File.Exists(destinationPath))
            {
                error = "The audio transcoder did not produce a WAV file.";
                MediaTempFiles.TryDeleteNow(destinationPath);
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!HasValidWavHeaderOnDisk(destinationPath))
            {
                error = "The audio transcoder produced an invalid WAV file.";
                MediaTempFiles.TryDeleteNow(destinationPath);
                return false;
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            MediaTempFiles.TryDeleteNow(destinationPath);
            throw;
        }
        catch (Exception ex)
        {
            MediaTempFiles.TryDeleteNow(destinationPath);
            error = ex.Message;
            return false;
        }
    }

    internal static bool TryTranscodeCompressedClipToWavFile(
        AudioClip clip,
        string destinationPath,
        CancellationToken token,
        out string? error,
        AudioTranscodeToWav? transcoder = null,
        string? tempDirectory = null)
    {
        error = null;
        token.ThrowIfCancellationRequested();

        var resource = clip?.m_AudioData;
        if (clip == null || resource == null || resource.LongSize <= 0)
        {
            error = "AudioClip has no audio data payload.";
            return false;
        }

        int headerLen = (int)Math.Min(64L, resource.LongSize);
        byte[] header = new byte[headerLen];
        resource.ReadSegment(0, header, 0, headerLen);
        bool vorbis = UnityAudioDecoder.DetectFsb5Codec(header) == UnityAudioCodec.Vorbis;

        string directory = tempDirectory ?? AssetStudio.Storage.TempStorageRouter.Default.ResolveTempDirectory(requireFreeSpace: false);
        string source = MediaTempFiles.CreateUniquePath(directory, "assetstudio_audio_", vorbis ? ".ogg" : ".fsb");
        try
        {
            if (vorbis)
            {
                using var sourceFs = new FileStream(source, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan);
                if (!UnityAudioDecoder.TryReconstructFsb5VorbisToStream(resource, clip.m_SubsoundIndex, sourceFs, out string? vorbisErr, maxDurationSeconds: null, token))
                {
                    error = vorbisErr ?? $"Could not reconstruct Vorbis subsound {clip.m_SubsoundIndex}.";
                    return false;
                }
            }
            else
            {
                var budget = clip.assetsFile?.assetsManager?.MemoryBudget;
                resource.WriteData(source, budget, WorkPriority.Batch, token);
            }

            return TryTranscodeToWavFile(
                source,
                destinationPath,
                token,
                out error,
                audioStreamIndex: vorbis ? 0 : clip.m_SubsoundIndex,
                transcoder: transcoder);
        }
        finally
        {
            MediaTempFiles.TryDeleteNow(source);
        }
    }

    internal static byte[] ConvertCompressedClip(AudioClip clip, byte[] data, CancellationToken token,
        AudioTranscodeToWav? transcoder = null, string? tempDirectory = null)
    {
        token.ThrowIfCancellationRequested();
        bool vorbis = UnityAudioDecoder.DetectFsb5Codec(data) == UnityAudioCodec.Vorbis;
        string directory = tempDirectory ?? AssetStudio.Storage.TempStorageRouter.Default.ResolveTempDirectory(requireFreeSpace: false);
        string source = MediaTempFiles.CreateUniquePath(directory, "assetstudio_audio_", vorbis ? ".ogg" : ".fsb");
        string destination = MediaTempFiles.CreateUniquePath(directory, "assetstudio_audio_", ".wav");
        try
        {
            if (vorbis)
            {
                using var ms = new MemoryStream(data, writable: false);
                if (!UnityAudioDecoder.TryParseFsb5SampleFromStream(ms, clip.m_SubsoundIndex, out _, out var sample, out long sampleOffset, out long sampleSize, out _))
                {
                    throw new InvalidDataException($"Could not reconstruct Vorbis subsound {clip.m_SubsoundIndex}.");
                }

                if (sampleOffset < 0 || sampleSize < 4 || sampleOffset > data.Length - sampleSize)
                {
                    throw new InvalidDataException($"Could not reconstruct Vorbis subsound {clip.m_SubsoundIndex}.");
                }

                using var sourceFs = new FileStream(source, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan);
                if (!Fsb5VorbisReconstructor.ReconstructOggToStream(sample, data.AsSpan((int)sampleOffset, (int)sampleSize), sourceFs, maxDurationSeconds: null, token))
                {
                    throw new InvalidDataException($"Could not reconstruct Vorbis subsound {clip.m_SubsoundIndex}.");
                }
            }
            else
            {
                File.WriteAllBytes(source, data);
            }

            if (!TryTranscodeToWavFile(source, destination, token, out string? error, audioStreamIndex: vorbis ? 0 : clip.m_SubsoundIndex, transcoder: transcoder))
            {
                throw new InvalidDataException(error ?? "Audio conversion failed.");
            }

            token.ThrowIfCancellationRequested();
            return File.ReadAllBytes(destination);
        }
        finally
        {
            MediaTempFiles.TryDeleteNow(source);
            MediaTempFiles.TryDeleteNow(destination);
        }
    }

    private static bool HasValidWavHeaderOnDisk(string wavPath)
    {
        using var fs = new FileStream(wavPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
        if (fs.Length <= 44)
        {
            return false;
        }

        Span<byte> riffHeader = stackalloc byte[12];
        int totalRead = 0;
        while (totalRead < riffHeader.Length)
        {
            int read = fs.Read(riffHeader.Slice(totalRead));
            if (read <= 0)
            {
                break;
            }

            totalRead += read;
        }

        return totalRead == 12
            && riffHeader.Slice(0, 4).SequenceEqual("RIFF"u8)
            && riffHeader.Slice(8, 4).SequenceEqual("WAVE"u8);
    }
}
