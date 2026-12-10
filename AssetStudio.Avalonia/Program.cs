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

        AudioExportTranscoding.DefaultTranscoder = static (inputPath, outputPath, token) =>
            FFmpegAudioTranscoder.TryTranscodeToPcmWav(inputPath, outputPath, token).Success;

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

    private static readonly CrashLogWriter CrashLog = new(new[]
    {
        Path.Combine(AppContext.BaseDirectory, "crash.log"),
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AssetStudio",
            "crash.log")
    });

    internal static string? WriteCrashLog(string title, Exception? exception)
    {
        return CrashLog.Write(title, exception);
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
