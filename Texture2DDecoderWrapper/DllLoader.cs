using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Texture2DDecoder
{
    internal static class DllLoader
    {
        // TextureDecoder's type initializer runs once before any decoder P/Invoke.
        public static void PreloadDll(string libraryName)
        {
            var architecture = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X86 => "x86",
                Architecture.X64 => "x64",
                Architecture.Arm64 => "arm64",
                var unsupported => throw new PlatformNotSupportedException($"Unsupported decoder architecture: {unsupported}.")
            };
            string fileName;
            if (OperatingSystem.IsWindows()) fileName = libraryName + ".dll";
            else if (OperatingSystem.IsLinux()) fileName = "lib" + libraryName + ".so";
            else if (OperatingSystem.IsMacOS()) fileName = "lib" + libraryName + ".dylib";
            else throw new PlatformNotSupportedException(RuntimeInformation.OSDescription);

            var path = Path.Combine(AppContext.BaseDirectory, architecture, fileName);
            var handle = NativeLibrary.Load(path);
            try
            {
                NativeLibrary.SetDllImportResolver(typeof(TextureDecoder).Assembly,
                    (name, _, _) => name == libraryName ? handle : IntPtr.Zero);
            }
            catch
            {
                NativeLibrary.Free(handle);
                throw;
            }
        }
    }
}
