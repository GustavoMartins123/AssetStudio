using AssetStudio.Avalonia.Services;
using Avalonia;
using System;
using System.IO;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia;

class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        RegisterCrashHandlers();

        try
        {
            FFmpegRuntime.Initialize();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to initialize FFmpeg: {ex.Message}");
        }

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            WriteCrashLog("Avalonia lifetime exception", ex);
            throw;
        }
    }

    private static void RegisterCrashHandlers()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            WriteCrashLog("Unhandled exception", e.ExceptionObject as Exception);
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            WriteCrashLog("Unobserved task exception", e.Exception);
            e.SetObserved();
        };
    }

    private static readonly Lazy<CrashLogWriter> CrashLog = new(static () =>
    {
        var directory = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        if (!Path.IsPathFullyQualified(directory))
        {
            throw new IOException("The local application data directory is unavailable.");
        }

        return new CrashLogWriter(new[] { Path.Combine(directory, "AssetStudio", "crash.log") });
    });

    internal static string? WriteCrashLog(string title, Exception? exception)
    {
        try
        {
            return CrashLog.Value.Write(title, exception);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not write the AssetStudio crash log: {ex.Message}");
            return null;
        }
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

        if (OperatingSystem.IsWindows() && ShaderPreviewRendererFactory.IsExplicitVulkanRequested)
        {
            builder = builder.With(new Win32PlatformOptions
            {
                RenderingMode = [Win32RenderingMode.Wgl]
            });
        }

        return builder;
    }
}
