using FFmpegVideoPlayer.Core;
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace AssetStudio;

internal static class FFmpegRuntime
{
    private static readonly object InitLock = new();

    public static void Initialize()
    {
        if (FFmpegInitializer.IsInitialized)
            return;

        lock (InitLock)
        {
            if (FFmpegInitializer.IsInitialized)
                return;

            var localPath = FindBundledPath();
            FFmpegInitializer.Initialize(localPath, autoInstall: false, useBundledBinaries: true);
        }
    }

    private static string? FindBundledPath()
    {
        var baseDir = AppContext.BaseDirectory;

        foreach (var candidate in GetCandidateDirectories(baseDir))
        {
            if (HasRequiredLibraries(candidate))
                return candidate;
        }

        return null;
    }

    private static System.Collections.Generic.IEnumerable<string> GetCandidateDirectories(string baseDir)
    {
        foreach (var envVar in new[] { "ASSETSTUDIO_FFMPEG_DIR", "FFMPEG_LINUX_DIR", "ASSETSTUDIO_FFMPEG_SOURCE_DIR" })
        {
            var overrideDir = Environment.GetEnvironmentVariable(envVar);
            if (!string.IsNullOrWhiteSpace(overrideDir))
                yield return overrideDir.Trim();
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            yield return baseDir;
            yield return Path.Combine(baseDir, Environment.Is64BitProcess ? "x64" : "x86");
            yield return Path.Combine(baseDir, "ffmpeg");
            yield return Path.Combine(baseDir, "runtimes", Environment.Is64BitProcess ? "win-x64" : "win-x86", "native");
            yield break;
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            string archFolder = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
            string ridFolder = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "linux-arm64" : "linux-x64";

            yield return baseDir;
            yield return Path.Combine(baseDir, archFolder, "ffmpeg");
            yield return Path.Combine(baseDir, "x64", "ffmpeg");
            yield return Path.Combine(baseDir, "ffmpeg");
            yield return Path.Combine(baseDir, "runtimes", ridFolder, "native");
            yield return Path.Combine(baseDir, "runtimes", "linux-x64", "native");
            yield return Path.Combine(baseDir, "runtimes", "linux-arm64", "native");
            yield return "/usr/lib/x86_64-linux-gnu";
            yield return "/usr/lib/aarch64-linux-gnu";
            yield return "/usr/lib64";
            yield return "/usr/lib";
            yield return "/usr/local/lib";
            yield break;
        }

        yield return baseDir;
        yield return Path.Combine(baseDir, "ffmpeg");
        yield return Path.Combine(baseDir, "runtimes", "osx-x64", "native");
        yield return Path.Combine(baseDir, "runtimes", "osx-arm64", "native");
    }

    private static bool HasRequiredLibraries(string directory)
    {
        if (!Directory.Exists(directory))
            return false;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return File.Exists(Path.Combine(directory, "avcodec-62.dll"));

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return File.Exists(Path.Combine(directory, "libavcodec.so.62"));

        return File.Exists(Path.Combine(directory, "libavcodec.62.dylib"));
    }
}
