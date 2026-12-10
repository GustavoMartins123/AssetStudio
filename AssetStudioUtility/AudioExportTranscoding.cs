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

    internal static byte[] ConvertCompressedClip(AudioClip clip, byte[] data, CancellationToken token,
        AudioTranscodeToWav? transcoder = null, string? tempDirectory = null)
    {
        token.ThrowIfCancellationRequested();
        bool vorbis = UnityAudioDecoder.DetectFsb5Codec(data) == UnityAudioCodec.Vorbis;
        var input = vorbis
            ? UnityAudioDecoder.ConvertToOgg(data, clip.m_SubsoundIndex)
                ?? throw new InvalidDataException($"Could not reconstruct Vorbis subsound {clip.m_SubsoundIndex}.")
            : data;
        string directory = tempDirectory ?? Path.GetTempPath();
        string source = MediaTempFiles.CreateUniquePath(directory, "assetstudio_audio_", vorbis ? ".ogg" : ".fsb");
        string destination = MediaTempFiles.CreateUniquePath(directory, "assetstudio_audio_", ".wav");
        try
        {
            File.WriteAllBytes(source, input);
            var selectedTranscoder = transcoder ?? DefaultTranscoder;
            if (selectedTranscoder == null)
            {
                var result = FFmpegAudioTranscoder.TryTranscodeToPcmWav(source, destination, token,
                    audioStreamIndex: vorbis ? 0 : clip.m_SubsoundIndex);
                if (!result.Success)
                    throw new InvalidDataException($"Audio conversion failed: {result.Error}");
            }
            else if (!selectedTranscoder(source, destination, token) || !File.Exists(destination))
            {
                throw new InvalidDataException("The audio transcoder did not produce a WAV file.");
            }

            token.ThrowIfCancellationRequested();
            var wav = File.ReadAllBytes(destination);
            if (wav.Length <= 44 || !wav.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !wav.AsSpan(8, 4).SequenceEqual("WAVE"u8))
                throw new InvalidDataException("The audio transcoder produced an invalid WAV file.");
            return wav;
        }
        finally
        {
            MediaTempFiles.TryDeleteNow(source);
            MediaTempFiles.TryDeleteNow(destination);
        }
    }
}
