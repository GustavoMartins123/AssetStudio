#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using AssetStudio.Performance;
using AssetStudio.UseCases;

namespace AssetStudio.CLI;

internal static class CliPerformanceDiagnostics
{
    public const string OptionName = "--perf-report";

    private static readonly AsyncLocal<PerfSessionScope?> ActiveScope = new();

    public static bool TryExtractOption(
        string[] args,
        TextWriter stderr,
        out string[] remaining,
        out string? reportOutputPath)
    {
        reportOutputPath = null;
        if (args == null || args.Length == 0)
        {
            remaining = args ?? Array.Empty<string>();
            return true;
        }

        int firstIndex = -1;
        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], OptionName, StringComparison.Ordinal))
            {
                firstIndex = i;
                break;
            }
        }

        if (firstIndex < 0)
        {
            remaining = args;
            return true;
        }

        var kept = new List<string>(args.Length);
        for (int i = 0; i < firstIndex; i++)
        {
            kept.Add(args[i]);
        }

        for (int i = firstIndex; i < args.Length; i++)
        {
            string arg = args[i];
            if (!string.Equals(arg, OptionName, StringComparison.Ordinal))
            {
                kept.Add(arg);
                continue;
            }

            if (i + 1 >= args.Length)
            {
                stderr.WriteLine($"Error: missing value for {OptionName}.");
                remaining = Array.Empty<string>();
                return false;
            }

            string candidate = args[++i];
            if (string.IsNullOrWhiteSpace(candidate))
            {
                stderr.WriteLine($"Error: empty value for {OptionName}.");
                remaining = Array.Empty<string>();
                return false;
            }

            if (reportOutputPath != null)
            {
                stderr.WriteLine($"Error: {OptionName} may only be specified once.");
                remaining = Array.Empty<string>();
                return false;
            }

            try
            {
                string fullPath = Path.GetFullPath(candidate);
                if (Directory.Exists(fullPath))
                {
                    stderr.WriteLine($"Error: {OptionName} path points to an existing directory.");
                    remaining = Array.Empty<string>();
                    return false;
                }

                reportOutputPath = fullPath;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                stderr.WriteLine($"Error: invalid {OptionName} path: {ex.Message}");
                remaining = Array.Empty<string>();
                return false;
            }
        }

        remaining = kept.ToArray();
        return true;
    }

    public static PerfSessionScope BeginScope(string outputPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        return new PerfSessionScope(outputPath);
    }

    public static void RegisterManagerIfActive(AssetsManager manager)
    {
        var scope = ActiveScope.Value;
        if (scope is null)
        {
            return;
        }

        scope.RegisterManager(manager);
    }

    public static void CaptureManagerIfActive(AssetsManager manager)
    {
        var scope = ActiveScope.Value;
        if (scope is null)
        {
            return;
        }

        scope.CaptureManager(manager);
    }

    internal sealed class PerfSessionScope : IDisposable
    {
        private readonly PerfSessionScope? _previousScope;
        private readonly IDisposable _detailedSession;
        private readonly string _outputPath;
        private WeakReference<AssetsManager>? _assetsManagerRef;
        private PerformanceObjectCountsSnapshot? _capturedObjects;
        private int _exported;
        private int _disposed;

        public PerfSessionScope(string outputPath)
        {
            _outputPath = outputPath;
            _previousScope = ActiveScope.Value;
            _detailedSession = PerformanceMetricsHub.Default.BeginDetailedSession();
            ActiveScope.Value = this;
        }

        public void RegisterManager(AssetsManager manager)
        {
            Volatile.Write(ref _assetsManagerRef, new WeakReference<AssetsManager>(manager));
        }

        public void CaptureManager(AssetsManager manager)
        {
            try
            {
                var snapshot = PerformanceDiagnosticsCaptureContext.CaptureObjectCounts(manager);
                Volatile.Write(ref _capturedObjects, snapshot);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public bool CompleteAndExport(TextWriter stderr)
        {
            if (Interlocked.Exchange(ref _exported, 1) != 0)
            {
                return true;
            }

            try
            {
                var managerRef = Volatile.Read(ref _assetsManagerRef);
                var preCaptured = Volatile.Read(ref _capturedObjects);
                var context = new PerformanceDiagnosticsCaptureContext
                {
                    IncludeProcessOsProbes = true,
                    AssetsManagerRef = managerRef,
                    PreCapturedObjects = preCaptured
                };

                string appVersion = ExportBuildIdentity.Resolve(typeof(CliPerformanceDiagnostics).Assembly).DisplayVersion;
                var useCases = new PerformanceDiagnosticsUseCases();
                var report = useCases.BuildRegressionReport(appVersion, context);
                useCases.ExportRegressionReport(report, _outputPath);
                return true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                stderr.WriteLine($"Warning: failed to write performance report ({ex.GetType().Name}).");
                return false;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            ActiveScope.Value = _previousScope;
            _detailedSession.Dispose();
        }
    }
}
