#nullable enable
using System.Threading;

namespace AssetStudio.Modding;

public interface IExportProgressReporter
{
    void ReportProgress(
        int completed,
        int total,
        string? currentItem = null,
        int succeeded = 0,
        int skipped = 0,
        int failed = 0,
        bool force = false);
}

public delegate bool AudioTranscodeToWav(string inputPath, string outputPath, CancellationToken cancellationToken);

public static class AudioExportTranscoding
{
    private static AudioTranscodeToWav? s_defaultTranscoder;

    public static AudioTranscodeToWav? DefaultTranscoder
    {
        get => Volatile.Read(ref s_defaultTranscoder);
        set => Volatile.Write(ref s_defaultTranscoder, value);
    }

    public static bool IsFsb5Header(byte[]? data)
    {
        return data != null
            && data.Length >= 4
            && data[0] == (byte)'F'
            && data[1] == (byte)'S'
            && data[2] == (byte)'B'
            && data[3] == (byte)'5';
    }
}
