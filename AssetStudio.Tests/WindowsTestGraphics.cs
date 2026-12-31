using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AssetStudio.Tests;

internal static class WindowsTestGraphics
{
    [ModuleInitializer]
    internal static void LoadTestDrivers()
    {
        if (OperatingSystem.IsWindows() &&
            Environment.GetEnvironmentVariable("ASSETSTUDIO_TEST_GRAPHICS_DIR") is { Length: > 0 } directory)
        {
            if (!Path.IsPathFullyQualified(directory) ||
                Environment.GetEnvironmentVariable("ASSETSTUDIO_TEST_SOFTWARE") != "1")
                throw new InvalidOperationException("Test drivers require an absolute path and the software test profile.");

            // Keep these references for the lifetime of testhost. Windows reuses loaded modules by name.
            foreach (string name in new[] { "vulkan-1.dll", "libgallium_wgl.dll", "opengl32.dll" })
            {
                nint expected = NativeLibrary.Load(Path.Combine(directory, name));
                nint actual = NativeLibrary.Load(name);
                NativeLibrary.Free(actual);
                if (actual != expected)
                    throw new InvalidOperationException($"Testhost already loaded a different {name}.");
            }
        }
    }
}
