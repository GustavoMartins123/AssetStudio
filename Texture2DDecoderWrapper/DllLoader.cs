using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace Texture2DDecoder
{
    public static class TextureDecoderNativeLoader
    {
        public static string? LoadedLibraryPath => DllLoader.LoadedLibraryPath;

        public static IReadOnlyList<string> GetCandidatePaths(
            string baseDirectory,
            OSPlatform platform,
            Architecture architecture) =>
            DllLoader.GetCandidatePaths(baseDirectory, T2DDll.DllName, platform, architecture);

        public static string GetLibraryFileName(OSPlatform platform) =>
            DllLoader.GetLibraryFileName(T2DDll.DllName, platform);
    }

    internal static class DllLoader
    {
        internal static string? LoadedLibraryPath { get; private set; }

        internal static string GetLibraryFileName(string libraryName, OSPlatform platform)
        {
            if (platform == OSPlatform.Windows) return libraryName + ".dll";
            if (platform == OSPlatform.Linux) return "lib" + libraryName + ".so";
            if (platform == OSPlatform.OSX) return "lib" + libraryName + ".dylib";
            throw new PlatformNotSupportedException($"Unsupported decoder OS platform: {platform}.");
        }

        internal static string GetArchitectureDirectory(Architecture architecture) => architecture switch
        {
            Architecture.X86 => "x86",
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            var unsupported => throw new PlatformNotSupportedException($"Unsupported decoder architecture: {unsupported}.")
        };

        internal static string GetRuntimeIdentifier(OSPlatform platform, Architecture architecture)
        {
            var arch = GetArchitectureDirectory(architecture);
            if (platform == OSPlatform.Windows) return $"win-{arch}";
            if (platform == OSPlatform.Linux) return $"linux-{arch}";
            if (platform == OSPlatform.OSX) return $"osx-{arch}";
            throw new PlatformNotSupportedException($"Unsupported decoder OS platform: {platform}.");
        }

        internal static IReadOnlyList<string> GetCandidatePaths(
            string baseDirectory,
            string libraryName,
            OSPlatform platform,
            Architecture architecture)
        {
            var archDir = GetArchitectureDirectory(architecture);
            var fileName = GetLibraryFileName(libraryName, platform);
            var rid = GetRuntimeIdentifier(platform, architecture);

            var candidates = new List<string>(4);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            void Add(string path)
            {
                if (!string.IsNullOrWhiteSpace(path) && seen.Add(path))
                {
                    candidates.Add(path);
                }
            }

            if (!string.IsNullOrWhiteSpace(baseDirectory))
            {
                // 1. Primary layout: <dir>/<arch>/libTexture2DDecoderNative.dylib (or .so / .dll)
                Add(Path.Combine(baseDirectory, archDir, fileName));

                // 2. Flat publish / Contents/MacOS layout: <dir>/libTexture2DDecoderNative.dylib
                Add(Path.Combine(baseDirectory, fileName));

                // 3. Standard .NET RID native layout: <dir>/runtimes/<rid>/native/<fileName>
                Add(Path.Combine(baseDirectory, "runtimes", rid, "native", fileName));

                // 4. macOS .app bundle Frameworks directory: Contents/MacOS/../Frameworks/<fileName>
                if (platform == OSPlatform.OSX)
                {
                    Add(Path.GetFullPath(Path.Combine(baseDirectory, "..", "Frameworks", fileName)));
                }
            }

            return candidates;
        }

        // TextureDecoder's type initializer runs once before any decoder P/Invoke.
        public static void PreloadDll(string libraryName)
        {
            OSPlatform platform;
            if (OperatingSystem.IsWindows()) platform = OSPlatform.Windows;
            else if (OperatingSystem.IsLinux()) platform = OSPlatform.Linux;
            else if (OperatingSystem.IsMacOS()) platform = OSPlatform.OSX;
            else throw new PlatformNotSupportedException(RuntimeInformation.OSDescription);

            var architecture = RuntimeInformation.ProcessArchitecture;
            var fileName = GetLibraryFileName(libraryName, platform);
            var candidates = GetCandidatePaths(AppContext.BaseDirectory, libraryName, platform, architecture);

            nint handle = 0;
            string? resolvedPath = null;
            List<string>? loadErrors = null;

            foreach (var candidate in candidates)
            {
                if (!File.Exists(candidate))
                {
                    continue;
                }

                try
                {
                    handle = NativeLibrary.Load(candidate);
                    resolvedPath = candidate;
                    break;
                }
                catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException)
                {
                    loadErrors ??= new List<string>();
                    loadErrors.Add($"{candidate}: {ex.Message}");
                }
            }

            if (handle == 0 && NativeLibrary.TryLoad(fileName, typeof(TextureDecoder).Assembly, DllImportSearchPath.SafeDirectories, out handle))
            {
                resolvedPath = fileName;
            }

            if (handle == 0)
            {
                var probed = string.Join(", ", candidates);
                var details = loadErrors != null && loadErrors.Count > 0
                    ? $" Load errors: {string.Join(" | ", loadErrors)}."
                    : string.Empty;
                throw new DllNotFoundException(
                    $"Could not load native texture decoder '{fileName}' for {GetRuntimeIdentifier(platform, architecture)}. Probed: {probed}.{details}");
            }

            try
            {
                NativeLibrary.SetDllImportResolver(typeof(TextureDecoder).Assembly,
                    (name, _, _) => name == libraryName ? handle : IntPtr.Zero);
                LoadedLibraryPath = resolvedPath;
            }
            catch
            {
                NativeLibrary.Free(handle);
                throw;
            }
        }
    }
}
