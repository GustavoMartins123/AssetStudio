using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Processes;

namespace AssetStudio.Avalonia.Services.SpirV;

/// <summary>
/// Optional off-frame Khronos <c>spirv-val</c> discovery and execution helper.
/// Probes <c>ASSETSTUDIO_SPIRV_VAL_EXE</c>, <c>PATH</c>, and <c>VULKAN_SDK/Bin</c>.
/// </summary>
internal static class SpirVExternalValidator
{
    internal const string ExecutableOverrideEnvVar = "ASSETSTUDIO_SPIRV_VAL_EXE";
    internal const int DefaultTimeoutMilliseconds = 15_000;

    internal static bool TryFindSpirVVal(out string? path)
    {
        string? explicitOverride = Environment.GetEnvironmentVariable(ExecutableOverrideEnvVar);
        if (!string.IsNullOrWhiteSpace(explicitOverride))
        {
            string trimmed = explicitOverride.Trim();
            if (File.Exists(trimmed))
            {
                path = trimmed;
                return true;
            }
        }

        string[] extensions = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat", ""] : [""];
        var searchDirs = new List<string>();

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            searchDirs.AddRange(pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        string? vulkanSdk = Environment.GetEnvironmentVariable("VULKAN_SDK");
        if (!string.IsNullOrEmpty(vulkanSdk))
        {
            string trimmedSdk = vulkanSdk.Trim();
            searchDirs.Add(Path.Combine(trimmedSdk, "Bin"));
            searchDirs.Add(Path.Combine(trimmedSdk, "bin"));
        }

        for (int d = 0; d < searchDirs.Count; d++)
        {
            string dir = searchDirs[d];
            for (int e = 0; e < extensions.Length; e++)
            {
                string candidate = Path.Combine(dir, "spirv-val" + extensions[e]);
                if (File.Exists(candidate))
                {
                    path = candidate;
                    return true;
                }
            }
        }

        path = null;
        return false;
    }

    internal static bool TryValidateWithSpirVVal(
        ReadOnlySpan<byte> spirv,
        string targetEnv,
        out string? diagnostics,
        out bool toolAvailable,
        CancellationToken cancellationToken = default) =>
        TryValidateWithSpirVVal(spirv, targetEnv, DefaultTimeoutMilliseconds, out diagnostics, out toolAvailable, cancellationToken);

    internal static bool TryValidateWithSpirVVal(
        ReadOnlySpan<byte> spirv,
        string targetEnv,
        int timeoutMilliseconds,
        out string? diagnostics,
        out bool toolAvailable,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!TryFindSpirVVal(out string? spirvValPath) || string.IsNullOrEmpty(spirvValPath))
        {
            toolAvailable = false;
            diagnostics = null;
            return false;
        }

        toolAvailable = true;
        int effectiveTimeoutMs = timeoutMilliseconds == Timeout.Infinite
            ? Timeout.Infinite
            : (timeoutMilliseconds > 0 ? timeoutMilliseconds : DefaultTimeoutMilliseconds);
        DirectoryInfo? tempDir = null;

        try
        {
            tempDir = Directory.CreateTempSubdirectory("AssetStudioSpirVVal-");
            string modulePath = Path.Combine(tempDir.FullName, "module.spv");
            using (var fs = File.Create(modulePath))
            {
                fs.Write(spirv);
            }

            var startInfo = new ProcessStartInfo(spirvValPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = tempDir.FullName,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };

            if (!string.IsNullOrWhiteSpace(targetEnv))
            {
                startInfo.ArgumentList.Add("--target-env");
                startInfo.ArgumentList.Add(targetEnv.Trim());
            }
            startInfo.ArgumentList.Add(modulePath);

            using var process = Process.Start(startInfo);
            if (process == null)
            {
                toolAvailable = false;
                diagnostics = $"Failed to start spirv-val process at '{spirvValPath}'.";
                return false;
            }

            using var processLease = ManagedChildProcessRegistry.Register(process);
            using var cancelRegistration = cancellationToken.CanBeCanceled
                ? cancellationToken.Register(static state =>
                {
                    try { ((Process)state!).Kill(entireProcessTree: true); } catch { }
                }, process)
                : default;

            var stderrTask = process.StandardError.ReadToEndAsync();
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            bool outputsAwaited = false;
            try
            {
                bool exited = effectiveTimeoutMs == Timeout.Infinite
                    ? WaitForExitUnbounded(process)
                    : process.WaitForExit(effectiveTimeoutMs);

                if (cancellationToken.IsCancellationRequested)
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if (!exited)
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    try { process.WaitForExit(); } catch { }
                    diagnostics = $"spirv-val timed out after {effectiveTimeoutMs} ms.";
                    return false;
                }

                string stderr = stderrTask.GetAwaiter().GetResult().Trim();
                string stdout = stdoutTask.GetAwaiter().GetResult().Trim();
                outputsAwaited = true;
                diagnostics = CombineDiagnostics(stderr, stdout);
                return process.ExitCode == 0;
            }
            finally
            {
                if (!outputsAwaited)
                {
                    ObserveOutputTask(stderrTask);
                    ObserveOutputTask(stdoutTask);
                }
            }
        }
        catch (Win32Exception ex)
        {
            toolAvailable = false;
            diagnostics = $"Unable to execute spirv-val at '{spirvValPath}': {ex.Message}";
            return false;
        }
        finally
        {
            if (tempDir != null)
            {
                try { tempDir.Delete(recursive: true); } catch { }
            }
        }
    }

    private static bool WaitForExitUnbounded(Process process)
    {
        process.WaitForExit();
        return true;
    }

    private static void ObserveOutputTask(Task<string> task)
    {
        if (task.IsCompletedSuccessfully || task.IsCanceled)
        {
            return;
        }

        if (task.IsFaulted)
        {
            _ = task.Exception;
            return;
        }

        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    private static string? CombineDiagnostics(string stderr, string stdout)
    {
        bool hasErr = stderr.Length > 0;
        bool hasOut = stdout.Length > 0;
        if (!hasErr && !hasOut) return null;
        if (hasErr && !hasOut) return stderr;
        if (!hasErr) return stdout;
        return string.Concat(stderr, Environment.NewLine, stdout);
    }
}
