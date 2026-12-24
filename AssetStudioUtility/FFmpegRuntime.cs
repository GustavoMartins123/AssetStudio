using AssetStudio.Multimedia;

namespace AssetStudio;

internal static class FFmpegRuntime
{
    public static void Initialize()
    {
        FFmpegNativeBootstrap.Initialize();
    }

    public static FFmpegHardwareAccelCapabilities GetHardwareAccelCapabilities()
    {
        Initialize();
        return FFmpegHardwareAccelProbe.GetCapabilities();
    }
}
