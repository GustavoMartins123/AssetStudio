using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Audio;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Vulkan;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using OpenTK.Audio.OpenAL;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Texture2DDecoder;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia;

class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static int Main(string[] args)
    {
        RegisterCrashHandlers();

        if (MacOsRuntimeVerifier.IsRequested(args))
        {
            return MacOsRuntimeVerifier.RunFromCli(args);
        }

        try
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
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

        if (OperatingSystem.IsWindows())
        {
            var preferredBackend = ShaderPreviewRendererFactory.Default.ResolveStartupPreferredBackend();
            GraphicsRouting.Session.WindowsSurfaceBackend = preferredBackend switch
            {
                ShaderPreviewBackendKind.OpenGL => ShaderPreviewBackendKind.OpenGL,
                ShaderPreviewBackendKind.Vulkan => ShaderPreviewBackendKind.Vulkan,
                _ => ShaderPreviewBackendKind.Direct3D11
            };
            if (preferredBackend == ShaderPreviewBackendKind.OpenGL)
            {
                builder = builder.With(new Win32PlatformOptions
                {
                    RenderingMode = [Win32RenderingMode.Wgl],
                    WglProfiles = [new(global::Avalonia.OpenGL.GlProfileType.OpenGL, 4, 6),
                        new(global::Avalonia.OpenGL.GlProfileType.OpenGL, 4, 5),
                        new(global::Avalonia.OpenGL.GlProfileType.OpenGL, 4, 3),
                        new(global::Avalonia.OpenGL.GlProfileType.OpenGL, 4, 1)]
                });
            }
            else
            {
                builder = builder.With(new Win32PlatformOptions
                {
                    RenderingMode = preferredBackend == ShaderPreviewBackendKind.Vulkan
                        ? [Win32RenderingMode.Vulkan]
                        : [Win32RenderingMode.AngleEgl]
                });
            }
        }

        return builder;
    }

    internal static AppBuilder BuildAvaloniaAppForProbe()
    {
        var builder = BuildAvaloniaApp();
        if (OperatingSystem.IsMacOS())
        {
            builder = builder.With(new MacOSPlatformOptions
            {
                ShowInDock = false
            });
        }

        return builder;
    }
}

internal sealed record MacOsRuntimeVerifyOptions(
    string? ReportPath = null,
    string? ReportJsonPath = null,
    string? ReportMarkdownPath = null,
    bool PrintJsonToStdout = false,
    bool Headless = false,
    bool AllowNonMacOs = false);

internal sealed record MacOsRuntimeHostInfo(
    string OsDescription,
    string OsVersion,
    bool IsMacOs,
    string ProcessArchitecture,
    string OsArchitecture,
    string RuntimeIdentifier,
    string FrameworkDescription,
    string BaseDirectory);

internal sealed record MacOsRuntimeCheckResult(
    string Id,
    string Name,
    string Status,
    long DurationMs,
    string Summary,
    string? Error,
    IReadOnlyDictionary<string, object?> Details);

internal sealed record MacOsRuntimeVerificationReport(
    int SchemaVersion,
    string TimestampUtc,
    string OverallStatus,
    bool Passed,
    int ExitCode,
    bool HeadlessMode,
    MacOsRuntimeHostInfo Host,
    IReadOnlyList<MacOsRuntimeCheckResult> Checks);

internal static class MacOsRuntimeVerifier
{
    internal const string VerifyFlag = "--verify-macos-runtime";
    internal const string StatusPassed = "passed";
    internal const string StatusFailed = "failed";
    internal const string StatusSkippedNoAudioDevice = "skipped-no-audio-device";
    internal const string StatusSkippedHeadless = "skipped-headless";
    internal const string StatusSkippedNonMacOs = "skipped-non-macos";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private const string SmokeVs410 = """
        #version 410 core
        const vec2 pos[3] = vec2[3](
            vec2(-0.8, -0.8),
            vec2( 0.8, -0.8),
            vec2( 0.0,  0.8)
        );
        void main()
        {
            gl_Position = vec4(pos[gl_VertexID], 0.0, 1.0);
        }
        """;

    private const string SmokeFs410 = """
        #version 410 core
        layout(location = 0) out vec4 fragColor;
        void main()
        {
            fragColor = vec4(0.9, 0.6, 0.0, 1.0);
        }
        """;

    internal static bool IsRequested(string[]? args)
    {
        if (args == null || args.Length == 0)
        {
            return false;
        }

        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], VerifyFlag, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool TryParseOptions(string[] args, out MacOsRuntimeVerifyOptions options, out string? error)
    {
        string? reportPath = null;
        string? reportJsonPath = null;
        string? reportMdPath = null;
        bool printJson = false;
        bool headless = false;
        bool allowNonMacOs = false;
        bool sawVerifyFlag = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, VerifyFlag, StringComparison.Ordinal))
            {
                sawVerifyFlag = true;
            }
            else if (string.Equals(arg, "--headless", StringComparison.Ordinal))
            {
                headless = true;
            }
            else if (string.Equals(arg, "--json", StringComparison.Ordinal))
            {
                printJson = true;
            }
            else if (string.Equals(arg, "--allow-non-macos", StringComparison.Ordinal))
            {
                allowNonMacOs = true;
            }
            else if (TryReadValueOption(args, ref i, "--report", out string? val, out error))
            {
                if (error != null)
                {
                    options = default!;
                    return false;
                }
                reportPath = val;
            }
            else if (TryReadValueOption(args, ref i, "--report-json", out val, out error))
            {
                if (error != null)
                {
                    options = default!;
                    return false;
                }
                reportJsonPath = val;
            }
            else if (TryReadValueOption(args, ref i, "--report-md", out val, out error))
            {
                if (error != null)
                {
                    options = default!;
                    return false;
                }
                reportMdPath = val;
            }
            else
            {
                options = default!;
                error = $"Unknown argument '{arg}' for {VerifyFlag}. Supported flags: --report <path>, --report-json <path>, --report-md <path>, --json, --headless, --allow-non-macos.";
                return false;
            }
        }

        if (!sawVerifyFlag)
        {
            options = default!;
            error = $"Missing required {VerifyFlag} flag.";
            return false;
        }

        options = new MacOsRuntimeVerifyOptions(
            ReportPath: reportPath,
            ReportJsonPath: reportJsonPath,
            ReportMarkdownPath: reportMdPath,
            PrintJsonToStdout: printJson,
            Headless: headless,
            AllowNonMacOs: allowNonMacOs);
        error = null;
        return true;
    }

    private static bool TryReadValueOption(string[] args, ref int index, string optionName, out string? value, out string? error)
    {
        string arg = args[index];
        if (string.Equals(arg, optionName, StringComparison.Ordinal))
        {
            if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]) || args[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                value = null;
                error = $"Option '{optionName}' requires a file path value.";
                return true;
            }

            index++;
            value = args[index];
            error = null;
            return true;
        }

        string prefix = optionName + "=";
        if (arg.StartsWith(prefix, StringComparison.Ordinal))
        {
            string val = arg.Substring(prefix.Length);
            if (string.IsNullOrWhiteSpace(val))
            {
                value = null;
                error = $"Option '{optionName}' requires a non-empty file path value.";
                return true;
            }

            value = val;
            error = null;
            return true;
        }

        value = null;
        error = null;
        return false;
    }

    internal static int RunFromCli(string[] args)
    {
        if (!TryParseOptions(args, out var options, out var parseError))
        {
            Console.Error.WriteLine(parseError);
            return 2;
        }

        if (!OperatingSystem.IsMacOS() && !options.AllowNonMacOs)
        {
            Console.Error.WriteLine(
                $"{VerifyFlag} must be run on macOS (current OS: {RuntimeInformation.OSDescription}). Pass --allow-non-macos to run cross-platform probe checks.");
            return 2;
        }

        var report = RunChecks(options);

        try
        {
            WriteReports(report, options);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to write verification report: {ex.Message}");
            return 1;
        }

        if (options.PrintJsonToStdout)
        {
            Console.WriteLine(SerializeJson(report));
        }
        else
        {
            Console.WriteLine(FormatMarkdown(report));
        }

        return report.ExitCode;
    }

    internal static MacOsRuntimeVerificationReport RunChecks(MacOsRuntimeVerifyOptions options)
    {
        var checks = new List<MacOsRuntimeCheckResult>(6)
        {
            RunCglOpenGl41Check(),
            RunShaderFactoryCheck(),
            RunCoreAudioCheck(),
            RunOpenAlCheck(),
            RunTextureDecoderNativeCheck(),
            RunAvaloniaGuiInitCheck(options.Headless)
        };

        return BuildReport(checks, options.Headless);
    }

    internal static MacOsRuntimeVerificationReport BuildReport(
        IReadOnlyList<MacOsRuntimeCheckResult> checks,
        bool headlessMode,
        MacOsRuntimeHostInfo? hostOverride = null)
    {
        bool anyFailed = checks.Any(c => string.Equals(c.Status, StatusFailed, StringComparison.Ordinal));
        bool anySkipped = checks.Any(c => c.Status.StartsWith("skipped-", StringComparison.Ordinal));
        string overall = anyFailed
            ? "failed"
            : anySkipped
                ? "passed-with-skips"
                : "passed";

        var host = hostOverride ?? CaptureHostInfo();
        return new MacOsRuntimeVerificationReport(
            SchemaVersion: 1,
            TimestampUtc: DateTime.UtcNow.ToString("O"),
            OverallStatus: overall,
            Passed: !anyFailed,
            ExitCode: anyFailed ? 1 : 0,
            HeadlessMode: headlessMode,
            Host: host,
            Checks: checks);
    }

    internal static MacOsRuntimeHostInfo CaptureHostInfo() => new(
        OsDescription: RuntimeInformation.OSDescription,
        OsVersion: Environment.OSVersion.VersionString,
        IsMacOs: OperatingSystem.IsMacOS(),
        ProcessArchitecture: RuntimeInformation.ProcessArchitecture.ToString(),
        OsArchitecture: RuntimeInformation.OSArchitecture.ToString(),
        RuntimeIdentifier: RuntimeInformation.RuntimeIdentifier,
        FrameworkDescription: RuntimeInformation.FrameworkDescription,
        BaseDirectory: AppContext.BaseDirectory);

    internal static string SerializeJson(MacOsRuntimeVerificationReport report) =>
        JsonSerializer.Serialize(report, JsonOptions);

    internal static string FormatMarkdown(MacOsRuntimeVerificationReport report)
    {
        var sb = new StringBuilder(2048);
        sb.AppendLine("# AssetStudio macOS Runtime Verification Report");
        sb.AppendLine();
        sb.AppendLine($"- **Overall Status**: `{report.OverallStatus}` (exit code `{report.ExitCode}`)");
        sb.AppendLine($"- **Timestamp (UTC)**: `{report.TimestampUtc}`");
        sb.AppendLine($"- **OS**: `{report.Host.OsDescription}` (`{report.Host.RuntimeIdentifier}`)");
        sb.AppendLine($"- **Architecture**: Process `{report.Host.ProcessArchitecture}` / OS `{report.Host.OsArchitecture}`");
        sb.AppendLine($"- **Runtime**: `{report.Host.FrameworkDescription}`");
        sb.AppendLine($"- **Headless Mode**: `{(report.HeadlessMode ? "true" : "false")}`");
        sb.AppendLine();
        sb.AppendLine("## Check Summary");
        sb.AppendLine();
        sb.AppendLine("| Check | Status | Duration (ms) | Summary |");
        sb.AppendLine("| --- | --- | ---: | --- |");
        foreach (var check in report.Checks)
        {
            string safeSummary = (check.Summary ?? string.Empty).Replace("|", "\\|", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
            sb.AppendLine($"| `{check.Id}` | `{check.Status}` | {check.DurationMs} | {safeSummary} |");
        }

        sb.AppendLine();
        sb.AppendLine("## Check Details");
        foreach (var check in report.Checks)
        {
            sb.AppendLine();
            sb.AppendLine($"### {check.Name} (`{check.Id}`)");
            sb.AppendLine($"- **Status**: `{check.Status}` ({check.DurationMs} ms)");
            sb.AppendLine($"- **Summary**: {check.Summary}");
            if (!string.IsNullOrWhiteSpace(check.Error))
            {
                sb.AppendLine($"- **Error**: `{check.Error}`");
            }

            foreach (var kv in check.Details)
            {
                sb.AppendLine($"- **{kv.Key}**: `{kv.Value ?? "null"}`");
            }
        }

        return sb.ToString();
    }

    internal static void WriteReports(MacOsRuntimeVerificationReport report, MacOsRuntimeVerifyOptions options)
    {
        void WriteFile(string path, string content)
        {
            var fullPath = Path.GetFullPath(path);
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.WriteAllText(fullPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        if (!string.IsNullOrWhiteSpace(options.ReportPath))
        {
            bool isMd = options.ReportPath.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                || options.ReportPath.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase);
            WriteFile(options.ReportPath, isMd ? FormatMarkdown(report) : SerializeJson(report));
        }

        if (!string.IsNullOrWhiteSpace(options.ReportJsonPath))
        {
            WriteFile(options.ReportJsonPath, SerializeJson(report));
        }

        if (!string.IsNullOrWhiteSpace(options.ReportMarkdownPath))
        {
            WriteFile(options.ReportMarkdownPath, FormatMarkdown(report));
        }
    }

    // -------------------------------------------------------------------------
    // Check 1: CGL OpenGL 4.1 Core + DXBC-to-GLSL 410 Render & Readback
    // -------------------------------------------------------------------------

    internal static MacOsRuntimeCheckResult RunCglOpenGl41Check()
    {
        const string id = "cgl-opengl-41";
        const string name = "CGL OpenGL 4.1 Core Context & DXBC-to-GLSL 410 Render";
        var sw = Stopwatch.StartNew();
        var details = new Dictionary<string, object?>();

        if (!OperatingSystem.IsMacOS())
        {
            sw.Stop();
            return new MacOsRuntimeCheckResult(
                id, name, StatusSkippedNonMacOs, sw.ElapsedMilliseconds,
                "Skipped CGL OpenGL 4.1 hardware check on non-macOS host.", null, details);
        }

        try
        {
            using var ctx = OpenGlOffscreenContext.Create();
            var caps = ctx.Capabilities;
            details["contextApi"] = caps.ContextApi;
            details["glVersion"] = caps.VersionString;
            details["majorVersion"] = caps.MajorVersion;
            details["minorVersion"] = caps.MinorVersion;
            details["vendor"] = caps.Vendor;
            details["renderer"] = caps.Renderer;
            details["isSoftwareRenderer"] = caps.IsSoftwareRenderer;

            if (!string.Equals(caps.ContextApi, "CGL Core", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Expected CGL Core context on macOS, got '{caps.ContextApi}'.");
            }
            if (!caps.SupportsGl41)
            {
                throw new InvalidOperationException($"Expected OpenGL >= 4.1 Core on macOS, got {caps.MajorVersion}.{caps.MinorVersion} ({caps.VersionString}).");
            }
            if (string.IsNullOrWhiteSpace(caps.Renderer))
            {
                throw new InvalidOperationException("OpenGL GL_RENDERER string was empty.");
            }

            // 1. Cross-thread GLSL 410 smoke draw & pixel readback
            byte[] smokePixels = Task.Run(() => ctx.ExecuteSmokeDraw(SmokeVs410, SmokeFs410, 64, 64, 0f, 0f, 1f, 1f)).GetAwaiter().GetResult();
            if (smokePixels.Length != 64 * 64 * 4)
            {
                throw new InvalidOperationException($"Unexpected smoke readback byte length: {smokePixels.Length}.");
            }
            if (smokePixels[0] != 0 || smokePixels[1] != 0 || smokePixels[2] != 255 || smokePixels[3] != 255)
            {
                throw new InvalidOperationException($"Unexpected smoke clear corner pixel: ({smokePixels[0]}, {smokePixels[1]}, {smokePixels[2]}, {smokePixels[3]}).");
            }
            int center = (32 * 64 + 32) * 4;
            if (smokePixels[center] <= 180 || smokePixels[center + 1] <= 100 || smokePixels[center + 2] >= 20 || smokePixels[center + 3] != 255)
            {
                throw new InvalidOperationException($"Unexpected smoke triangle center pixel: ({smokePixels[center]}, {smokePixels[center + 1]}, {smokePixels[center + 2]}, {smokePixels[center + 3]}).");
            }
            details["smokeDrawVerified"] = true;

            // 2. Context restoration across nested CGL context creation, scope, and disposal
            using (ctx.EnterScope())
            {
                nint outerHandle = OpenGlOffscreenContext.QueryCurrentMacOsCglContext();
                if (outerHandle == 0)
                {
                    throw new InvalidOperationException("CGLGetCurrentContext returned null while outer CGL context scope was active.");
                }

                using (var inner = OpenGlOffscreenContext.Create())
                {
                    if (OpenGlOffscreenContext.QueryCurrentMacOsCglContext() != outerHandle)
                    {
                        throw new InvalidOperationException("Creating an inner CGL context clobbered the active outer CGL context.");
                    }

                    byte[] innerPixels = inner.ExecuteSmokeDraw(SmokeVs410, SmokeFs410, 16, 16, 0f, 1f, 0f, 1f);
                    if (innerPixels.Length != 16 * 16 * 4)
                    {
                        throw new InvalidOperationException("Inner CGL smoke draw returned unexpected pixel count.");
                    }
                    if (OpenGlOffscreenContext.QueryCurrentMacOsCglContext() != outerHandle)
                    {
                        throw new InvalidOperationException("Inner CGL scope exit failed to restore the outer CGL context.");
                    }
                }

                if (OpenGlOffscreenContext.QueryCurrentMacOsCglContext() != outerHandle)
                {
                    throw new InvalidOperationException("Disposing an inner CGL context unbound the active outer CGL context.");
                }
            }
            details["contextRestoreVerified"] = true;

            // 3. Real DXBC-to-GLSL 410 Core compilation, offscreen render, and pixel readback via OpenGlPreviewDevice
            var dxbcResult = VerifyDxbcGlsl410OffscreenRender(forceGl41Profile: false);
            details["glslProfile"] = dxbcResult.GlslVersion.ToString();
            details["usesNativeGlCompute"] = dxbcResult.UsesNativeGlCompute;
            details["dxbcGlsl410RenderVerified"] = true;
            details["dxbcCenterRgba"] = $"{dxbcResult.CenterR},{dxbcResult.CenterG},{dxbcResult.CenterB},{dxbcResult.CenterA}";

            sw.Stop();
            return new MacOsRuntimeCheckResult(
                id, name, StatusPassed, sw.ElapsedMilliseconds,
                $"OpenGL {caps.MajorVersion}.{caps.MinorVersion} Core ({caps.ContextApi}) on {caps.Renderer}; GLSL {dxbcResult.GlslVersion} DXBC render & readback verified.",
                null, details);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new MacOsRuntimeCheckResult(
                id, name, StatusFailed, sw.ElapsedMilliseconds,
                "CGL OpenGL 4.1 runtime check failed.",
                ex.Message, details);
        }
    }

    internal readonly record struct DxbcRenderProbeResult(
        int GlslVersion,
        bool UsesNativeGlCompute,
        byte CenterR,
        byte CenterG,
        byte CenterB,
        byte CenterA);

    internal static DxbcRenderProbeResult VerifyDxbcGlsl410OffscreenRender(bool forceGl41Profile)
    {
        using var device = new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: forceGl41Profile);
        if (device.TargetProfile.GlslVersion != 410)
        {
            throw new InvalidOperationException(
                $"Expected GLSL 410 Core profile on macOS/GL41 verification, got GLSL {device.TargetProfile.GlslVersion}.");
        }
        if (device.UsesNativeGlCompute)
        {
            throw new InvalidOperationException("OpenGL 4.1 profile must not advertise native GL 4.3 compute shaders.");
        }

        using (device.EnterContextScope())
        {
            const int size = 32;
            var verts = new ProbeQuadVertex[]
            {
                new(new NumericsVector4(-1f, -1f, 0f, 1f), new NumericsVector2(0f, 1f)),
                new(new NumericsVector4( 1f, -1f, 0f, 1f), new NumericsVector2(1f, 1f)),
                new(new NumericsVector4( 1f,  1f, 0f, 1f), new NumericsVector2(1f, 0f)),
                new(new NumericsVector4(-1f,  1f, 0f, 1f), new NumericsVector2(0f, 0f))
            };
            uint[] indices = [0, 1, 2, 0, 2, 3];

            var vb = device.CreateBuffer<ProbeQuadVertex>(verts, PreviewBufferKind.Vertex, mutable: false);
            var ib = device.CreateBuffer<uint>(indices, PreviewBufferKind.Index, mutable: false);
            var rt = device.CreateTexture(new PreviewTextureDesc(
                size, size, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));

            var pipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: new ShaderPreviewStage(ProbeDxbcBuilder.BuildFullscreenQuadVs(), [], []),
                Fragment: new ShaderPreviewStage(ProbeDxbcBuilder.BuildConstantColorPs(0.25f, 0.75f, 0.50f, 1.0f), [], []),
                State: new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Off, ZWrite = false },
                VertexAttributes:
                [
                    new PreviewVertexAttribute("POSITION", SemanticIndex: 0, ByteOffset: 0, ComponentCount: 4),
                    new PreviewVertexAttribute("TEXCOORD", SemanticIndex: 0, ByteOffset: 16, ComponentCount: 2)
                ],
                VertexStride: 24));

            device.ClearColor(rt, NumericsVector4.Zero);
            device.ClearBindings();
            device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipeline, 0, 0, size, size));
            device.SetGeometry(vb, ib, 24, PreviewPrimitiveTopology.TriangleList);
            device.DrawIndexed(6);

            byte[] pixels = device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);
            if (pixels.Length != size * size * 4)
            {
                throw new InvalidOperationException($"Unexpected DXBC render readback length: {pixels.Length}.");
            }

            int center = (size / 2 * size + size / 2) * 4;
            byte r = pixels[center];
            byte g = pixels[center + 1];
            byte b = pixels[center + 2];
            byte a = pixels[center + 3];
            if (r is < 58 or > 70 || g is < 185 or > 198 || b is < 122 or > 134 || a != 255)
            {
                throw new InvalidOperationException(
                    $"DXBC-to-GLSL 410 offscreen render produced unexpected center RGBA ({r}, {g}, {b}, {a}); expected ~(64, 191, 128, 255).");
            }

            return new DxbcRenderProbeResult(device.TargetProfile.GlslVersion, device.UsesNativeGlCompute, r, g, b, a);
        }
    }

    // -------------------------------------------------------------------------
    // Check 2: ShaderPreviewRendererFactory Selection & Vulkan Absence Safety
    // -------------------------------------------------------------------------

    internal static MacOsRuntimeCheckResult RunShaderFactoryCheck()
    {
        const string id = "shader-factory";
        const string name = "Shader Preview Renderer Selection";
        var sw = Stopwatch.StartNew();
        var details = new Dictionary<string, object?>();

        try
        {
            var factory = ShaderPreviewRendererFactory.Default;
            bool available = factory.IsAvailable;
            var preferred = factory.PreferredBackend;
            var preferredName = factory.PreferredBackendName;

            bool vulkanAvailable = VulkanPreviewDevice.IsAvailable(out string? vulkanReason);
            details["isAvailable"] = available;
            details["preferredBackend"] = preferred?.ToString() ?? "None";
            details["preferredBackendName"] = preferredName ?? "None";
            details["vulkanAvailable"] = vulkanAvailable;
            details["vulkanProbeMessage"] = vulkanReason ?? "available";

            if (!available)
            {
                throw new InvalidOperationException("ShaderPreviewRendererFactory reported no available shader preview backend.");
            }

            sw.Stop();
            return new MacOsRuntimeCheckResult(
                id, name, StatusPassed, sw.ElapsedMilliseconds,
                $"Selected {preferredName} ({preferred}); Vulkan probe safe (available={vulkanAvailable}).",
                null, details);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new MacOsRuntimeCheckResult(
                id, name, StatusFailed, sw.ElapsedMilliseconds,
                "Shader preview backend selection check failed.",
                ex.Message, details);
        }
    }

    // -------------------------------------------------------------------------
    // Check 3: CoreAudio AudioQueue PCM & Streaming
    // -------------------------------------------------------------------------

    internal static MacOsRuntimeCheckResult RunCoreAudioCheck()
    {
        const string id = "coreaudio";
        const string name = "CoreAudio AudioQueue PCM & Streaming";
        var sw = Stopwatch.StartNew();
        var details = new Dictionary<string, object?>();

        if (!OperatingSystem.IsMacOS())
        {
            sw.Stop();
            return new MacOsRuntimeCheckResult(
                id, name, StatusSkippedNonMacOs, sw.ElapsedMilliseconds,
                "Skipped CoreAudio runtime check on non-macOS host.", null, details);
        }

        try
        {
            var deviceProbe = CoreAudioPcmSink.ProbeDefaultOutputDevice();
            details["frameworkLoaded"] = deviceProbe.FrameworkLoaded;
            details["hasDefaultOutputDevice"] = deviceProbe.HasOutputDevice;
            details["defaultOutputDeviceId"] = deviceProbe.DeviceId;
            details["probeOsStatus"] = deviceProbe.OsStatus;

            if (!deviceProbe.FrameworkLoaded)
            {
                throw new InvalidOperationException(deviceProbe.Error ?? "CoreAudio framework could not be loaded.");
            }

            if (!deviceProbe.HasOutputDevice)
            {
                sw.Stop();
                return new MacOsRuntimeCheckResult(
                    id, name, StatusSkippedNoAudioDevice, sw.ElapsedMilliseconds,
                    deviceProbe.Error ?? "No CoreAudio default output device attached (headless host).",
                    null, details);
            }

            var format = new PcmWaveFormat(44100, 2, 16);
            var silentChunk = new byte[format.AlignByteCount(format.ByteRate / 25)]; // 40ms silence

            if (!CoreAudioPcmSink.TryOpen(format, out var sink, out var openError) || sink == null)
            {
                throw new InvalidOperationException(openError ?? "CoreAudioPcmSink.TryOpen failed despite an attached output device.");
            }

            using (sink)
            {
                sink.SetVolume(0.25f);
                if (!sink.Write(silentChunk))
                {
                    throw new InvalidOperationException(sink.LastError ?? "CoreAudioPcmSink.Write returned false.");
                }

                sink.Pause();
                sink.Resume();
                long latency = sink.GetLatencyMs();
                details["sinkLatencyMs"] = latency;
                if (latency < 0)
                {
                    throw new InvalidOperationException($"CoreAudioPcmSink returned negative latency {latency} ms.");
                }

                sink.Flush();
                if (!sink.Write(silentChunk))
                {
                    throw new InvalidOperationException(sink.LastError ?? "CoreAudioPcmSink.Write after Flush returned false.");
                }
                sink.Drain();
                if (!string.IsNullOrEmpty(sink.LastError))
                {
                    throw new InvalidOperationException(sink.LastError);
                }
            }

            // Full BufferedPcmAudioPlayer lifecycle over CoreAudio (play / seek / pause / resume / volume / stop / natural completion)
            using (var player = new BufferedPcmAudioPlayer(
                "CoreAudio PCM",
                static fmt => CoreAudioPcmSink.TryOpen(fmt, out var s, out _) ? s : null))
            {
                var wav160 = BuildSilentWaveData(44100, 2, 16, durationMs: 160);
                if (!player.Load(wav160))
                {
                    throw new InvalidOperationException("BufferedPcmAudioPlayer(CoreAudio) failed to load 160ms PCM wave.");
                }

                player.SetVolume(35);
                player.Play(0);
                player.Seek(50);
                player.Pause();
                if (!player.IsPaused)
                {
                    throw new InvalidOperationException("BufferedPcmAudioPlayer(CoreAudio) did not enter paused state.");
                }

                player.Resume();
                player.Stop();

                var wav80 = BuildSilentWaveData(44100, 2, 16, durationMs: 80);
                if (!player.Load(wav80))
                {
                    throw new InvalidOperationException("BufferedPcmAudioPlayer(CoreAudio) failed to load 80ms PCM wave.");
                }

                player.Play(0);
                if (!WaitUntil(() => player.IsCompleted, TimeSpan.FromSeconds(3)))
                {
                    throw new InvalidOperationException("BufferedPcmAudioPlayer(CoreAudio) did not reach natural completion within 3s.");
                }
            }
            details["pcmLifecycleVerified"] = true;

            // Streaming player lifecycle over CoreAudio
            if (!CoreAudioPcmSink.TryOpen(format, out var streamSink, out var streamErr) || streamSink == null)
            {
                throw new InvalidOperationException(streamErr ?? "CoreAudio streaming sink creation failed.");
            }
            using (var streaming = new SinkStreamingAudioPlayer(44100, 2, streamSink))
            {
                streaming.SetVolume(0.4f);
                streaming.QueueSamples(new float[4410 * 2]); // 100ms stereo silence
                WaitUntil(() => streaming.GetPlaybackTime() >= 0.0, TimeSpan.FromSeconds(1));
                streaming.Pause();
                streaming.Resume();
                streaming.Stop();
            }
            details["streamingLifecycleVerified"] = true;

            sw.Stop();
            return new MacOsRuntimeCheckResult(
                id, name, StatusPassed, sw.ElapsedMilliseconds,
                $"CoreAudio AudioQueue verified on output device #{deviceProbe.DeviceId} (PCM + streaming lifecycle).",
                null, details);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new MacOsRuntimeCheckResult(
                id, name, StatusFailed, sw.ElapsedMilliseconds,
                "CoreAudio AudioQueue runtime verification failed.",
                ex.Message, details);
        }
    }

    // -------------------------------------------------------------------------
    // Check 4: OpenAL PCM & Streaming
    // -------------------------------------------------------------------------

    internal static MacOsRuntimeCheckResult RunOpenAlCheck()
    {
        const string id = "openal";
        const string name = "OpenAL PCM & Streaming";
        var sw = Stopwatch.StartNew();
        var details = new Dictionary<string, object?>();

        try
        {
            if (!OpenAlPcmAudioPlayer.TryCreate(out var pcmPlayer, out var openError) || pcmPlayer == null)
            {
                details["libraryPath"] = OpenAlContextManager.ResolvedLibraryPath;
                if (OpenAlContextManager.LastFailureWasNoAudioDevice)
                {
                    sw.Stop();
                    return new MacOsRuntimeCheckResult(
                        id, name, StatusSkippedNoAudioDevice, sw.ElapsedMilliseconds,
                        openError ?? "OpenAL loaded cleanly but no audio output device is attached.",
                        null, details);
                }

                if (!OperatingSystem.IsMacOS())
                {
                    sw.Stop();
                    return new MacOsRuntimeCheckResult(
                        id, name, StatusSkippedNonMacOs, sw.ElapsedMilliseconds,
                        openError ?? "OpenAL unavailable on non-macOS host.",
                        null, details);
                }

                throw new InvalidOperationException(openError ?? "OpenAL PCM player creation failed.");
            }

            using (pcmPlayer)
            {
                var diag = OpenAlContextManager.QueryDiagnostics();
                details["libraryPath"] = diag.ResolvedLibraryPath ?? "default";
                details["deviceSpecifier"] = diag.DeviceSpecifier ?? "default";
                details["vendor"] = diag.Vendor ?? "unknown";
                details["renderer"] = diag.Renderer ?? "unknown";
                details["version"] = diag.Version ?? "unknown";

                var wav200 = BuildSilentWaveData(44100, 2, 16, durationMs: 200);
                if (!pcmPlayer.Load(wav200))
                {
                    throw new InvalidOperationException("OpenAL PCM player failed to load 200ms wave.");
                }

                pcmPlayer.SetVolume(40);
                pcmPlayer.Play(0);
                pcmPlayer.Seek(80);
                pcmPlayer.Pause();
                if (!pcmPlayer.IsPaused)
                {
                    throw new InvalidOperationException("OpenAL PCM player failed to pause.");
                }

                long pausedMs = pcmPlayer.GetPositionMs();
                Thread.Sleep(30);
                if (pcmPlayer.GetPositionMs() != pausedMs)
                {
                    throw new InvalidOperationException("OpenAL PCM player position drifted while paused.");
                }

                pcmPlayer.Resume();
                pcmPlayer.Stop();
                if (pcmPlayer.GetPositionMs() != 0)
                {
                    throw new InvalidOperationException("OpenAL PCM player position did not reset to 0 after Stop.");
                }

                // Simultaneous OpenAL streaming player sharing context
                if (!OpenAlStreamingAudioPlayer.TryCreate(44100, 2, out var streamingPlayer, out var streamError) || streamingPlayer == null)
                {
                    throw new InvalidOperationException(streamError ?? "OpenAL streaming player creation failed.");
                }

                using (streamingPlayer)
                {
                    streamingPlayer.SetVolume(0.4f);
                    PcmSampleConverter.QueueSamplesS16Span(streamingPlayer, new short[2205 * 2]); // 50ms silence
                    streamingPlayer.QueueSamples(new float[2205 * 2]); // 50ms silence
                    streamingPlayer.Pause();
                    streamingPlayer.Resume();
                    streamingPlayer.Stop();
                    // Queue live buffers immediately prior to Dispose to exercise teardown without Stop()
                    PcmSampleConverter.QueueSamplesS16Span(streamingPlayer, new short[2205 * 2]);
                }

                if (streamingPlayer.LastDisposeError != ALError.NoError)
                {
                    throw new InvalidOperationException($"OpenAL streaming player reported AL error '{streamingPlayer.LastDisposeError}' on Dispose.");
                }
                details["streamingLifecycleVerified"] = true;

                // Natural completion of short silent clip
                var wav60 = BuildSilentWaveData(44100, 2, 16, durationMs: 60);
                if (!pcmPlayer.Load(wav60))
                {
                    throw new InvalidOperationException("OpenAL PCM player failed to load 60ms completion wave.");
                }

                pcmPlayer.Play(0);
                if (!WaitUntil(() => pcmPlayer.IsCompleted, TimeSpan.FromSeconds(3)))
                {
                    throw new InvalidOperationException("OpenAL PCM player did not reach natural completion within 3s.");
                }
                details["pcmLifecycleVerified"] = true;
            }

            sw.Stop();
            return new MacOsRuntimeCheckResult(
                id, name, StatusPassed, sw.ElapsedMilliseconds,
                $"OpenAL verified ({details["libraryPath"]}, {details["renderer"]}, {details["version"]}).",
                null, details);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new MacOsRuntimeCheckResult(
                id, name, StatusFailed, sw.ElapsedMilliseconds,
                "OpenAL runtime verification failed.",
                ex.Message, details);
        }
    }

    // -------------------------------------------------------------------------
    // Check 5: Texture2DDecoderNative (.dylib load + BC1 / BC7 / ASTC / ETC2)
    // -------------------------------------------------------------------------

    internal static MacOsRuntimeCheckResult RunTextureDecoderNativeCheck()
    {
        const string id = "texture2d-decoder-native";
        const string name = "Texture2DDecoderNative (.dylib BC1/BC7/ASTC/ETC2)";
        var sw = Stopwatch.StartNew();
        var details = new Dictionary<string, object?>();

        try
        {
            byte[] bgra = new byte[4 * 4 * 4];

            // 1. BC1 (DXT1): color0 = RGB565 pure red (0xF800), color1 = RGB565 pure green (0x07E0), all indices = 0 -> solid red BGRA (0, 0, 255, 255)
            ReadOnlySpan<byte> bc1RedBlock = [0x00, 0xF8, 0xE0, 0x07, 0x00, 0x00, 0x00, 0x00];
            Array.Clear(bgra);
            if (!TextureDecoder.DecodeDXT1(bc1RedBlock, 4, 4, bgra))
            {
                throw new InvalidOperationException("TextureDecoder.DecodeDXT1 returned false.");
            }
            if (bgra[0] != 0 || bgra[1] != 0 || bgra[2] != 255 || bgra[3] != 255)
            {
                throw new InvalidOperationException($"BC1 decode pixel mismatch: got BGRA({bgra[0]}, {bgra[1]}, {bgra[2]}, {bgra[3]}), expected (0, 0, 255, 255).");
            }
            details["loadedLibraryPath"] = TextureDecoderNativeLoader.LoadedLibraryPath ?? "unknown";
            details["bc1Verified"] = true;

            // 2. BC7: Mode 6 (byte 0 bit 6 = 0x40), all remaining bits 1 -> valid opaque white/bright block
            ReadOnlySpan<byte> bc7WhiteBlock = [0x40, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];
            Array.Clear(bgra);
            if (!TextureDecoder.DecodeBC7(bc7WhiteBlock, 4, 4, bgra))
            {
                throw new InvalidOperationException("TextureDecoder.DecodeBC7 returned false.");
            }
            if (bgra[0] < 200 || bgra[1] < 200 || bgra[2] < 200 || bgra[3] < 200)
            {
                throw new InvalidOperationException($"BC7 decode pixel mismatch: got BGRA({bgra[0]}, {bgra[1]}, {bgra[2]}, {bgra[3]}).");
            }
            details["bc7Verified"] = true;

            // 3. ASTC 4x4: Void-extent LDR constant-color block -> RGBA16 (R=0xFFFF, G=0x8000, B=0x0000, A=0xFFFF) => BGRA(0, 128, 255, 255)
            ReadOnlySpan<byte> astcVoidExtentOrange =
            [
                0xFC, 0xFD, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
                0xFF, 0xFF, 0x00, 0x80, 0x00, 0x00, 0xFF, 0xFF
            ];
            Array.Clear(bgra);
            if (!TextureDecoder.DecodeASTC(astcVoidExtentOrange, 4, 4, 4, 4, bgra))
            {
                throw new InvalidOperationException("TextureDecoder.DecodeASTC(4x4) returned false.");
            }
            if (bgra[0] > 2 || bgra[1] is < 126 or > 130 || bgra[2] < 253 || bgra[3] != 255)
            {
                throw new InvalidOperationException($"ASTC 4x4 decode pixel mismatch: got BGRA({bgra[0]}, {bgra[1]}, {bgra[2]}, {bgra[3]}), expected ~(0, 128, 255, 255).");
            }
            details["astcVerified"] = true;

            // 4. ETC2: Individual mode block (diff bit = 0) with bright base colors -> opaque non-zero BGRA pixels
            ReadOnlySpan<byte> etc2Block = [0xFF, 0xFF, 0xFF, 0x00, 0x00, 0x00, 0x00, 0x00];
            Array.Clear(bgra);
            if (!TextureDecoder.DecodeETC2(etc2Block, 4, 4, bgra))
            {
                throw new InvalidOperationException("TextureDecoder.DecodeETC2 returned false.");
            }
            if (bgra[3] != 255 || (bgra[0] == 0 && bgra[1] == 0 && bgra[2] == 0))
            {
                throw new InvalidOperationException($"ETC2 decode pixel mismatch: got BGRA({bgra[0]}, {bgra[1]}, {bgra[2]}, {bgra[3]}).");
            }
            details["etc2Verified"] = true;

            sw.Stop();
            return new MacOsRuntimeCheckResult(
                id, name, StatusPassed, sw.ElapsedMilliseconds,
                $"Loaded '{details["loadedLibraryPath"]}' and verified BC1, BC7, ASTC 4x4, and ETC2 decodes.",
                null, details);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new MacOsRuntimeCheckResult(
                id, name, StatusFailed, sw.ElapsedMilliseconds,
                "Texture2DDecoderNative verification failed.",
                ex.Message, details);
        }
    }

    // -------------------------------------------------------------------------
    // Check 6: Avalonia Native GUI Initialization Sanity Check
    // -------------------------------------------------------------------------

    internal static MacOsRuntimeCheckResult RunAvaloniaGuiInitCheck(bool headlessMode)
    {
        const string id = "avalonia-gui-init";
        const string name = "Avalonia macOS Native GUI Initialization";
        var sw = Stopwatch.StartNew();
        var details = new Dictionary<string, object?>();

        if (!OperatingSystem.IsMacOS())
        {
            sw.Stop();
            return new MacOsRuntimeCheckResult(
                id, name, StatusSkippedNonMacOs, sw.ElapsedMilliseconds,
                "Skipped macOS Avalonia native GUI initialization check on non-macOS host.",
                null, details);
        }

        try
        {
            if (Application.Current == null)
            {
                Program.BuildAvaloniaAppForProbe().SetupWithoutStarting();
            }

            var app = Application.Current ?? throw new InvalidOperationException("Avalonia Application.Current remained null after SetupWithoutStarting().");
            var fontManager = FontManager.Current;
            var defaultFontName = fontManager.DefaultFontFamily?.Name ?? string.Empty;

            var probeWindow = new Window
            {
                Width = 240,
                Height = 160,
                Title = "AssetStudio macOS Runtime Probe"
            };
            var platformImpl = probeWindow.PlatformImpl;
            details["applicationType"] = app.GetType().FullName;
            details["platformInitialized"] = true;
            details["windowingPlatform"] = platformImpl?.GetType().Name ?? "null";
            details["fontManager"] = fontManager.GetType().Name;
            details["defaultFontFamily"] = defaultFontName;
            details["probeWindowCreated"] = platformImpl != null;
            probeWindow.Close();

            if (platformImpl == null)
            {
                throw new InvalidOperationException("Avalonia Window.PlatformImpl was null on macOS.");
            }
            if (string.IsNullOrWhiteSpace(defaultFontName))
            {
                throw new InvalidOperationException("Avalonia FontManager.Current.DefaultFontFamily was empty.");
            }

            sw.Stop();
            return new MacOsRuntimeCheckResult(
                id, name, StatusPassed, sw.ElapsedMilliseconds,
                $"Avalonia initialized ({details["windowingPlatform"]}, font '{defaultFontName}'); native probe Window created & closed.",
                null, details);
        }
        catch (Exception ex) when (headlessMode)
        {
            sw.Stop();
            details["headlessFailureReason"] = ex.Message;
            return new MacOsRuntimeCheckResult(
                id, name, StatusSkippedHeadless, sw.ElapsedMilliseconds,
                $"Skipped Avalonia GUI window check in --headless mode ({ex.Message}).",
                null, details);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new MacOsRuntimeCheckResult(
                id, name, StatusFailed, sw.ElapsedMilliseconds,
                "Avalonia macOS native GUI initialization failed.",
                ex.Message, details);
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static PcmWaveData BuildSilentWaveData(int sampleRate, int channels, int bitsPerSample, int durationMs)
    {
        var format = new PcmWaveFormat(sampleRate, channels, bitsPerSample);
        int byteCount = format.AlignByteCount((int)((long)format.ByteRate * durationMs / 1000L));
        var payload = new byte[Math.Max(format.BlockAlign, byteCount)];
        if (bitsPerSample == 8)
        {
            Array.Fill(payload, (byte)128);
        }
        return new PcmWaveData(format, payload);
    }

    private static bool WaitUntil(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            if (predicate())
            {
                return true;
            }
            Thread.Sleep(10);
        }
        return predicate();
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct ProbeQuadVertex(NumericsVector4 Position, NumericsVector2 Uv);

    private static class ProbeDxbcBuilder
    {
        private sealed record SigSpec(string Name, uint Index, DxbcSystemValue Sv, DxbcComponentType CompType, uint Register, byte Mask);

        private static uint FloatBits(float value) => BitConverter.SingleToUInt32Bits(value);

        internal static byte[] BuildFullscreenQuadVs()
        {
            var inputs = new List<SigSpec>
            {
                new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Input, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0x3), OpSrc(DxbcOperandType.Input, 1)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Vertex, 5, 0, inputs, outputs, body);
        }

        internal static byte[] BuildConstantColorPs(float r, float g, float b, float a)
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpImm4(FloatBits(r), FloatBits(g), FloatBits(b), FloatBits(a))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        private static uint[] OpReg(DxbcOperandType type, uint reg, byte mask) =>
            [2u | ((uint)mask << 4) | ((uint)type << 12) | (1u << 20), reg];

        private static uint[] OpSrc(DxbcOperandType type, uint reg) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)type << 12) | (1u << 20), reg];

        private static uint[] OpImm4(uint x, uint y, uint z, uint w) =>
            [2u | ((uint)DxbcOperandType.Immediate32 << 12), x, y, z, w];

        private static void EmitInst(List<uint> body, uint opcode, uint controls, params object[] parts)
        {
            var words = new List<uint> { 0u };
            foreach (var p in parts)
            {
                if (p is uint u) words.Add(u);
                else if (p is uint[] arr) words.AddRange(arr);
            }
            words[0] = (opcode & 0x7FFu) | ((controls & 0x1FFFu) << 11) | ((uint)words.Count << 24);
            body.AddRange(words);
        }

        private static byte[] Assemble(DxbcShaderStage stage, int major, int minor, List<SigSpec> inputs, List<SigSpec> outputs, List<uint> body)
        {
            var chunks = new List<(string FourCc, byte[] Payload)>();
            if (inputs.Count > 0) chunks.Add(("ISGN", BuildSigChunk(inputs)));
            if (outputs.Count > 0) chunks.Add(("OSGN", BuildSigChunk(outputs)));

            var shex = new byte[(2 + body.Count) * 4];
            BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan(0), ((uint)stage << 16) | ((uint)major << 4) | (uint)minor);
            BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan(4), (uint)(2 + body.Count));
            for (int i = 0; i < body.Count; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan((2 + i) * 4), body[i]);
            }
            chunks.Add((major >= 5 ? "SHEX" : "SHDR", shex));

            int headerSize = 32 + chunks.Count * 4;
            int totalSize = headerSize + chunks.Sum(c => 8 + c.Payload.Length);
            var result = new byte[totalSize];
            Encoding.ASCII.GetBytes("DXBC", result.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(20), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(24), (uint)totalSize);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(28), (uint)chunks.Count);

            int cursor = headerSize;
            for (int i = 0; i < chunks.Count; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(32 + i * 4), (uint)cursor);
                Encoding.ASCII.GetBytes(chunks[i].FourCc, result.AsSpan(cursor, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(cursor + 4), (uint)chunks[i].Payload.Length);
                chunks[i].Payload.CopyTo(result.AsSpan(cursor + 8));
                cursor += 8 + chunks[i].Payload.Length;
            }
            return result;
        }

        private static byte[] BuildSigChunk(List<SigSpec> specs)
        {
            var stringTable = new List<byte>();
            var offsets = new int[specs.Count];
            int entriesEnd = 8 + specs.Count * 24;
            for (int i = 0; i < specs.Count; i++)
            {
                offsets[i] = entriesEnd + stringTable.Count;
                stringTable.AddRange(Encoding.ASCII.GetBytes(specs[i].Name));
                stringTable.Add(0);
            }
            while ((entriesEnd + stringTable.Count) % 4 != 0) stringTable.Add(0);

            var data = new byte[entriesEnd + stringTable.Count];
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0), (uint)specs.Count);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 8u);
            for (int i = 0; i < specs.Count; i++)
            {
                int pos = 8 + i * 24;
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 0), (uint)offsets[i]);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 4), specs[i].Index);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 8), (uint)specs[i].Sv);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 12), (uint)specs[i].CompType);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 16), specs[i].Register);
                data[pos + 20] = specs[i].Mask;
                data[pos + 21] = specs[i].Mask;
            }
            stringTable.CopyTo(data, entriesEnd);
            return data;
        }
    }
}
