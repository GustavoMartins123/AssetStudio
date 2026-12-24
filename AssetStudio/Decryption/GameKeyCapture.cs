#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio
{
    public sealed class GameCaptureTarget
    {
        private const int MaxSampleFiles = 16;
        private const int MaxProbeFiles = 64;
        internal const int MinimumSampleFileBytes = 64;

        internal GameCaptureTarget(string gameDirectory, string executablePath, string sourceDirectory, IReadOnlyList<string> sampleFiles, IReadOnlyList<string>? allSampleFiles = null)
        {
            GameDirectory = gameDirectory;
            ExecutablePath = executablePath;
            SourceDirectory = sourceDirectory;
            SampleFiles = sampleFiles;
            AllSampleFiles = allSampleFiles ?? sampleFiles;
        }

        public string GameDirectory { get; }
        public string ExecutablePath { get; }
        public string SourceDirectory { get; }
        public IReadOnlyList<string> SampleFiles { get; }
        internal IReadOnlyList<string> AllSampleFiles { get; }
        public string GameName => Path.GetFileNameWithoutExtension(ExecutablePath);

        public static GameCaptureTarget? TryResolve(string encryptedFilePath)
        {
            if (string.IsNullOrWhiteSpace(encryptedFilePath) || !File.Exists(encryptedFilePath))
            {
                return null;
            }

            try
            {
                string fullPath = Path.GetFullPath(encryptedFilePath);
                string? dataDirectory = FindDataDirectory(Path.GetDirectoryName(fullPath));
                if (dataDirectory == null)
                {
                    return null;
                }

                string? executable = FindGameExecutable(Path.GetDirectoryName(dataDirectory)!, Path.GetFileName(dataDirectory)[..^5]);
                return executable == null ? null : Create(executable, fullPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }

        public static GameCaptureTarget? FromExecutable(string? executablePath, string encryptedFilePath)
        {
            if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath) || string.IsNullOrWhiteSpace(encryptedFilePath))
            {
                return null;
            }

            try
            {
                return Create(Path.GetFullPath(executablePath), Path.GetFullPath(encryptedFilePath));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }

        public static GameCaptureTarget? FromExecutable(string? executablePath, IEnumerable<string>? candidateEncryptedFiles)
        {
            if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath) || candidateEncryptedFiles == null)
            {
                return null;
            }

            string fullExecutable;
            try
            {
                fullExecutable = Path.GetFullPath(executablePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }

            foreach (string rawPath in candidateEncryptedFiles)
            {
                if (string.IsNullOrWhiteSpace(rawPath) || !File.Exists(rawPath))
                {
                    continue;
                }

                try
                {
                    GameCaptureTarget? target = Create(fullExecutable, Path.GetFullPath(rawPath));
                    if (target != null)
                    {
                        return target;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                }
            }

            return null;
        }

        public static string? TryFindGameDirectoryFromPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            try
            {
                string fullPath = Path.GetFullPath(path);
                string? startDir = Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath);
                if (string.IsNullOrWhiteSpace(startDir))
                {
                    return null;
                }

                string? dataDir = FindDataDirectory(startDir);
                if (dataDir != null)
                {
                    return Path.GetDirectoryName(dataDir) ?? startDir;
                }

                return startDir;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }

        public static string? TryFindGameExecutableInDirectory(string? rootDirectory)
        {
            string? gameDirectory = TryFindGameDirectoryFromPath(rootDirectory);
            if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
            {
                return null;
            }

            try
            {
                string? dataDir = Directory.EnumerateDirectories(gameDirectory)
                    .FirstOrDefault(static dir => Path.GetFileName(dir).EndsWith("_Data", StringComparison.OrdinalIgnoreCase));
                string stem = dataDir != null
                    ? Path.GetFileName(dataDir)[..^5]
                    : Path.GetFileName(gameDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                return FindGameExecutable(gameDirectory, stem);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }

        private static GameCaptureTarget? Create(string executablePath, string encryptedFilePath)
        {
            if (!File.Exists(encryptedFilePath))
            {
                return null;
            }

            string sourceDirectory = Path.GetDirectoryName(encryptedFilePath) ?? string.Empty;
            if (sourceDirectory.Length == 0)
            {
                return null;
            }

            string extension = Path.GetExtension(encryptedFilePath);
            var seedInfo = new FileInfo(encryptedFilePath);
            bool seedAligned = seedInfo.Length >= MinimumSampleFileBytes && seedInfo.Length % 16 == 0;

            FileInfo[] candidates = Directory.GetFiles(sourceDirectory)
                .Where(path => extension.Length == 0 || string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase))
                .Select(path => new FileInfo(path))
                .Where(info => info.Length >= MinimumSampleFileBytes)
                .ToArray();

            if (candidates.Length == 0)
            {
                return null;
            }

            FileInfo[] aligned = candidates
                .Where(info => info.Length % 16 == 0)
                .OrderByDescending(info => info.Length)
                .Take(MaxSampleFiles)
                .ToArray();

            string[] samples;
            if ((seedAligned || seedInfo.Length < MinimumSampleFileBytes) && aligned.Length > 0)
            {
                samples = aligned.Select(info => info.FullName).ToArray();
            }
            else
            {
                List<FileInfo> prioritized = candidates
                    .OrderBy(info => info.Length % 16 == 0 ? 0 : 1)
                    .ThenByDescending(info => info.Length)
                    .Take(MaxSampleFiles)
                    .ToList();
                if (seedInfo.Length >= MinimumSampleFileBytes
                    && !prioritized.Any(info => string.Equals(info.FullName, seedInfo.FullName, StringComparison.OrdinalIgnoreCase)))
                {
                    if (prioritized.Count >= MaxSampleFiles)
                    {
                        prioritized[^1] = seedInfo;
                    }
                    else
                    {
                        prioritized.Add(seedInfo);
                    }
                }

                samples = prioritized.Select(info => info.FullName).ToArray();
            }

            var allSamples = new List<string>(Math.Min(MaxProbeFiles, candidates.Length));
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string sample in samples)
            {
                if (seen.Add(sample))
                {
                    allSamples.Add(sample);
                }
            }

            foreach (FileInfo info in candidates.OrderByDescending(static info => info.Length))
            {
                if (allSamples.Count >= MaxProbeFiles)
                {
                    break;
                }

                if (seen.Add(info.FullName))
                {
                    allSamples.Add(info.FullName);
                }
            }

            string gameDirectory = Path.GetDirectoryName(executablePath) ?? sourceDirectory;
            string? current = gameDirectory;
            for (int depth = 0; current != null && depth < 3; depth++, current = Path.GetDirectoryName(current))
            {
                if (Directory.EnumerateDirectories(current).Any(static dir => Path.GetFileName(dir).EndsWith("_Data", StringComparison.OrdinalIgnoreCase)))
                {
                    gameDirectory = current;
                    break;
                }
            }
            return samples.Length == 0 ? null : new GameCaptureTarget(gameDirectory, executablePath, sourceDirectory, samples, allSamples);
        }

        private static string? FindDataDirectory(string? directory)
        {
            string? current = directory;
            for (int depth = 0; depth < 8 && current != null; depth++)
            {
                if (Path.GetFileName(current).EndsWith("_Data", StringComparison.OrdinalIgnoreCase))
                {
                    return current;
                }

                current = Path.GetDirectoryName(current);
            }

            return null;
        }

        private static string? FindGameExecutable(string gameDirectory, string dataStem)
        {
            if (OperatingSystem.IsWindows())
            {
                string[] executables = Directory.GetFiles(gameDirectory, "*.exe", SearchOption.TopDirectoryOnly);
                return executables.FirstOrDefault(path => string.Equals(Path.GetFileNameWithoutExtension(path), dataStem, StringComparison.OrdinalIgnoreCase))
                    ?? executables.Where(path => !IsAuxiliaryExecutable(path)).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            }

            if (!OperatingSystem.IsLinux())
            {
                return null;
            }

            return Directory.EnumerateFiles(gameDirectory)
                .Where(IsLinuxExecutableCandidate)
                .OrderBy(path => Path.GetFileName(path) == dataStem ? 0 : string.Equals(Path.GetFileNameWithoutExtension(path), dataStem, StringComparison.OrdinalIgnoreCase) ? 1 : 2)
                .ThenBy(path => IsAuxiliaryExecutable(path) ? 1 : 0)
                .ThenBy(path => HasExecutablePermission(path, ExecutePermission) == 0 ? 0 : 1)
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }

        private const int ExecutePermission = 1;

        [DllImport("libc", EntryPoint = "access", SetLastError = true)]
        private static extern int HasExecutablePermission(string path, int mode);

        private static bool IsLinuxExecutableCandidate(string path)
        {
            string name = Path.GetFileName(path);
            return !name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                && !name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                && !name.EndsWith(".so", StringComparison.OrdinalIgnoreCase)
                && !name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                && !name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsAuxiliaryExecutable(string? pathOrName)
        {
            if (string.IsNullOrWhiteSpace(pathOrName))
            {
                return false;
            }

            string name = Path.GetFileNameWithoutExtension(pathOrName);
            return name.StartsWith("UnityCrashHandler", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("UnityShaderCompiler", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("UnityPackageManager", StringComparison.OrdinalIgnoreCase);
        }
    }

    public enum GameCaptureStatus
    {
        Succeeded,
        AntiCheatDetected,
        UnsupportedPlatform,
        NoSuitableFiles,
        AlreadyRunning,
        LaunchFailed,
        ExitedEarly,
        TimedOut,
        UnconfirmedKey,
        Cancelled,
    }

    public sealed class GameCaptureResult
    {
        internal GameCaptureResult(GameCaptureStatus status, string message, DecryptionProfile? profile = null, int validatedFiles = 0, int checkedFiles = 0, int verifiedMaskBytes = 0)
        {
            Status = status;
            Message = message;
            Profile = profile;
            ValidatedFiles = validatedFiles;
            CheckedFiles = checkedFiles;
            VerifiedMaskBytes = verifiedMaskBytes;
        }

        public GameCaptureStatus Status { get; }
        public string Message { get; }
        public DecryptionProfile? Profile { get; }
        public int ValidatedFiles { get; }
        public int CheckedFiles { get; }
        public int VerifiedMaskBytes { get; }
    }

    public readonly record struct GameCaptureProgress(string Message, double Percent);

    internal readonly record struct CapturedProcessInfo(int Id, string Name, string? MainPath, long WorkingSetBytes);

    internal interface IGameCaptureRuntime : IDisposable
    {
        bool IsSupported { get; }
        TimeSpan EarlyExitGrace { get; }
        TimeSpan PollDelay { get; }
        TimeSpan EmptyProcessPollDelay { get; }
        TimeSpan AccessDeniedRetryDelay { get; }
        bool TryDetectAntiCheat(string gameDirectory, out string reason);
        bool IsAlreadyRunning(GameCaptureTarget target);
        bool TryLaunch(GameCaptureTarget target, out int launchedId, out string? error);
        IReadOnlyList<CapturedProcessInfo> RefreshOwned();
        bool IsProcessAlive(int processId);
        bool IsProcessExitedError(int nativeErrorCode);
        bool IsAccessDeniedError(int nativeErrorCode);
        GameMemoryScanResult ScanProcess(int processId, KeyValidationContext validation, int maxDumpBytes, CancellationToken cancellationToken);
        Task CloseAllAsync();
    }

    public static class GameKeyCapture
    {
        public const string CapturedProfilePrefix = "captured-";
        internal const int RequiredConsecutiveAccessDeniedChecks = 3;
        private static readonly TimeSpan EarlyExitGrace = TimeSpan.FromSeconds(45);
        private static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan DefaultPollDelay = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan DefaultAccessDeniedRetryDelay = TimeSpan.FromMilliseconds(500);

        public static TimeSpan DefaultTimeout { get; } = TimeSpan.FromSeconds(150);
        public static bool IsSupported => OperatingSystem.IsWindows() || OperatingSystem.IsLinux();

        public static bool IsRunning(GameCaptureTarget target)
        {
            if (!IsSupported)
            {
                return false;
            }

            string prefix = Path.GetFullPath(target.GameDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            Process[] processes = Process.GetProcesses();
            try
            {
                foreach (Process process in processes)
                {
                    string? path = TryGetMainPath(process);
                    if (path != null
                        && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        && !GameCaptureTarget.IsAuxiliaryExecutable(path))
                    {
                        return true;
                    }
                }

                return false;
            }
            finally
            {
                foreach (Process process in processes)
                {
                    process.Dispose();
                }
            }
        }

        public static DecryptionProfile BuildProfile(GameCaptureTarget target, CapturedCipher cipher)
        {
            CapturedKey key = cipher.Key;
            string algorithm = key.Kind switch
            {
                CapturedCipherKind.Rijndael256 => "rijndael-cbc",
                CapturedCipherKind.ChaCha20 => "chacha20",
                CapturedCipherKind.Xor => "xor",
                _ => key.Mode == CapturedCipherMode.Cbc ? "aes-cbc"
                    : key.Mode == CapturedCipherMode.Ecb ? "aes-ecb"
                    : "aes-ctr",
            };
            var profile = new DecryptionProfile
            {
                Id = CapturedProfilePrefix + algorithm + "-" + ScopeFingerprint(target),
                Algorithm = algorithm,
                Padding = key.Padding ? "pkcs7" : "none",
                ValidateUnityHeader = true,
            };

            if (key.Kind == CapturedCipherKind.Xor)
            {
                profile.XorKeyHex = Convert.ToHexString(key.Key);
            }
            else
            {
                profile.KeyHex = Convert.ToHexString(key.Key);
            }

            string extension = Path.GetExtension(target.SampleFiles[0]);
            profile.FileNamePattern = extension.Length == 0 ? "*" : "*" + extension;
            string pathPattern = BuildPathPattern(target);
            if (pathPattern.Length > 0)
            {
                profile.PathPattern = pathPattern;
            }

            if (key.Kind == CapturedCipherKind.Rijndael256)
            {
                profile.BlockSizeBits = 256;
            }

            if (key.Kind == CapturedCipherKind.ChaCha20)
            {
                if (cipher.IvFromStreamPrefix)
                {
                    profile.IvFromStreamPrefix = true;
                }
                else
                {
                    byte[] nonce = cipher.FixedIv.Length == 12 ? cipher.FixedIv : new byte[12];
                    profile.NonceHex = Convert.ToHexString(nonce);
                }

                profile.CounterStart = key.CounterStart;
            }
            else if (key.Kind != CapturedCipherKind.Xor)
            {
                if (cipher.IvFromStreamPrefix)
                {
                    profile.IvFromStreamPrefix = true;
                }
                else if (key.Mode != CapturedCipherMode.Ecb)
                {
                    profile.IvHex = Convert.ToHexString(cipher.FixedIv);
                }

                if (key.Mode == CapturedCipherMode.Ctr)
                {
                    profile.CounterStart = key.CounterStart;
                    profile.CounterLittleEndian = key.CounterLittleEndian;
                }
            }

            if (cipher.Mask.Length > 0)
            {
                profile.HeaderMask = new HeaderMaskProfile
                {
                    Type = "raw",
                    Length = cipher.Mask.Length,
                    DataBase64 = Convert.ToBase64String(cipher.Mask),
                };
            }

            return profile;
        }

        public static string SaveProfile(DecryptionProfile profile, string? directoryOverride = null)
        {
            foreach (DecryptionProfile existing in DecryptionHelper.GetRegisteredProfiles())
            {
                if (IsSupersededCapture(existing, profile))
                {
                    DecryptionHelper.RemoveProfile(existing.Id, deleteUserFile: directoryOverride == null);
                    if (directoryOverride != null)
                    {
                        TryDeleteFile(Path.Combine(directoryOverride, existing.Id + ".json"));
                    }
                }
            }

            return DecryptionHelper.SaveProfileToUserDirectory(profile, directoryOverride);
        }

        public static bool IsCapturedProfile(DecryptionProfile profile)
            => profile.Id.StartsWith(CapturedProfilePrefix, StringComparison.OrdinalIgnoreCase);

        private static bool IsSupersededCapture(DecryptionProfile existing, DecryptionProfile replacement)
            => IsCapturedProfile(existing)
                && !string.Equals(existing.Id, replacement.Id, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(replacement.PathPattern)
                && string.Equals(existing.PathPattern, replacement.PathPattern, StringComparison.OrdinalIgnoreCase);

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        private static string ScopeFingerprint(GameCaptureTarget target)
        {
            string scope = Path.GetExtension(target.SampleFiles[0]) + "\n" + BuildPathPattern(target);
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)))[..12].ToLowerInvariant();
        }

        public static Task<GameCaptureResult> RunAsync(
            GameCaptureTarget target,
            IProgress<GameCaptureProgress>? progress = null,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
            => RunAsync(target, progress, timeout, cancellationToken, runtimeOverride: null);

        internal static async Task<GameCaptureResult> RunAsync(
            GameCaptureTarget target,
            IProgress<GameCaptureProgress>? progress,
            TimeSpan? timeout,
            CancellationToken cancellationToken,
            IGameCaptureRuntime? runtimeOverride)
        {
            ArgumentNullException.ThrowIfNull(target);
            using IGameCaptureRuntime? ownedRuntime = runtimeOverride == null ? new DefaultGameCaptureRuntime(target) : null;
            IGameCaptureRuntime runtime = runtimeOverride ?? ownedRuntime!;

            if (!runtime.IsSupported)
            {
                return new GameCaptureResult(GameCaptureStatus.UnsupportedPlatform, "Capturing keys from a running game is only available on Windows and Linux.");
            }

            if (runtime.TryDetectAntiCheat(target.GameDirectory, out string antiCheat))
            {
                return new GameCaptureResult(GameCaptureStatus.AntiCheatDetected, antiCheat);
            }

            if (runtime.IsAlreadyRunning(target))
            {
                return new GameCaptureResult(GameCaptureStatus.AlreadyRunning,
                    $"{target.GameName} is already running. Close it first: the key is only present in memory while the game starts up.");
            }

            IReadOnlyList<string> probeFiles = target.AllSampleFiles.Count > 0 ? target.AllSampleFiles : target.SampleFiles;
            if (!HasSuitableEncryptedFiles(probeFiles))
            {
                return new GameCaptureResult(GameCaptureStatus.NoSuitableFiles,
                    "No suitable encrypted files (>= 64 bytes) were found to validate a captured key.");
            }

            List<FileTail> tails = KeyValidationContext.LoadTails(probeFiles);
            List<FileHeadSample> fileHeads = KeyValidationContext.LoadFileHeads(probeFiles);
            KeyValidationContext validation = KeyValidationContext.Create(tails, probeFiles, null, fileHeads);

            TimeSpan limit = timeout ?? DefaultTimeout;
            TimeSpan exitGrace = runtime.EarlyExitGrace;
            var clock = Stopwatch.StartNew();
            double lastPercent = 0;
            void Report(string message, double percent)
            {
                lastPercent = Math.Max(lastPercent, percent);
                progress?.Report(new GameCaptureProgress(message, lastPercent));
            }

            Report($"Launching {target.GameName}…", 3);
            if (!runtime.TryLaunch(target, out _, out string? launchError))
            {
                return new GameCaptureResult(GameCaptureStatus.LaunchFailed, "Could not start the game: " + (launchError ?? "unknown launch error."));
            }

            const int maxAccumulatedIvCandidates = 512;
            var status = GameCaptureStatus.TimedOut;
            var message = "The key was not found in the game memory before the timeout.";
            CapturedCipher? cipher = null;
            DecryptionProfile? profile = null;
            int validated = 0;
            int checkedCount = 0;
            var foundKeys = new Dictionary<string, CapturedKey>(StringComparer.Ordinal);
            var foundDumps = new Dictionary<string, PlaintextBundleDump>(StringComparer.Ordinal);
            var foundIvs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            bool hasSeenMainProcess = false;
            int consecutiveAccessDeniedPid = 0;
            int consecutiveAccessDeniedCount = 0;
            try
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    IReadOnlyList<CapturedProcessInfo> owned = runtime.RefreshOwned();
                    CapturedProcessInfo? primary = SelectPrimaryProcess(owned, target.GameName);
                    if (primary == null)
                    {
                        consecutiveAccessDeniedPid = 0;
                        consecutiveAccessDeniedCount = 0;
                        if (clock.Elapsed > exitGrace)
                        {
                            status = GameCaptureStatus.ExitedEarly;
                            message = "The game closed before its keys could be captured.";
                            break;
                        }

                        if (clock.Elapsed > limit)
                        {
                            if (hasSeenMainProcess)
                            {
                                status = GameCaptureStatus.ExitedEarly;
                                message = "The game closed before its keys could be captured.";
                            }

                            break;
                        }

                        Report(hasSeenMainProcess ? "Waiting for the game to restart…" : "Waiting for the game to start…", hasSeenMainProcess ? 6 : 5);
                        await Task.Delay(runtime.EmptyProcessPollDelay, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    hasSeenMainProcess = true;
                    if (clock.Elapsed > limit)
                    {
                        break;
                    }

                    CapturedProcessInfo activePrimary = primary.Value;
                    double elapsedPercent = 8 + 70 * clock.Elapsed.TotalSeconds / Math.Max(1.0, limit.TotalSeconds);
                    Report(foundKeys.Count > 0
                        ? $"Testing {foundKeys.Count} key candidate(s) against encrypted bundles ({clock.Elapsed.TotalSeconds:0}s)…"
                        : $"Reading game memory ({clock.Elapsed.TotalSeconds:0}s)…", elapsedPercent);
                    GameMemoryScanResult scan;
                    try
                    {
                        scan = await Task.Run(() => runtime.ScanProcess(activePrimary.Id, validation, GameMemoryCapture.DefaultDumpBytes, cancellationToken), cancellationToken).ConfigureAwait(false);
                        consecutiveAccessDeniedPid = 0;
                        consecutiveAccessDeniedCount = 0;
                    }
                    catch (GameMemoryAccessException ex)
                    {
                        bool processExited = ex.ProcessExited
                            || runtime.IsProcessExitedError(ex.NativeErrorCode)
                            || !runtime.IsProcessAlive(activePrimary.Id);

                        if (processExited || !runtime.IsAccessDeniedError(ex.NativeErrorCode))
                        {
                            consecutiveAccessDeniedPid = 0;
                            consecutiveAccessDeniedCount = 0;
                            if (clock.Elapsed > limit)
                            {
                                break;
                            }

                            Report("Waiting for the game to restart…", 6);
                            await Task.Delay(runtime.EmptyProcessPollDelay, cancellationToken).ConfigureAwait(false);
                            continue;
                        }

                        if (consecutiveAccessDeniedPid == activePrimary.Id)
                        {
                            consecutiveAccessDeniedCount++;
                        }
                        else
                        {
                            consecutiveAccessDeniedPid = activePrimary.Id;
                            consecutiveAccessDeniedCount = 1;
                        }

                        if (consecutiveAccessDeniedCount >= RequiredConsecutiveAccessDeniedChecks)
                        {
                            status = GameCaptureStatus.AntiCheatDetected;
                            message = $"The game does not allow its memory to be read (OS error {ex.NativeErrorCode}), so it is treated as protected. Capture aborted.";
                            break;
                        }

                        Report($"Verifying game memory access (OS error {ex.NativeErrorCode})…", elapsedPercent);
                        await Task.Delay(runtime.AccessDeniedRetryDelay, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    foreach (CapturedKey key in scan.Keys)
                    {
                        foundKeys[key.Id] = key;
                    }

                    bool newDumps = false;
                    foreach (PlaintextBundleDump dump in scan.Dumps)
                    {
                        newDumps |= !foundDumps.ContainsKey(dump.Id);
                        foundDumps[dump.Id] = dump;
                    }

                    bool newIvs = false;
                    foreach (byte[] iv in scan.IvCandidates)
                    {
                        if (iv.Length is not (12 or 16) || foundIvs.Count >= maxAccumulatedIvCandidates)
                        {
                            continue;
                        }

                        if (foundIvs.TryAdd(Convert.ToHexString(iv), iv))
                        {
                            newIvs = true;
                        }
                    }

                    if (newDumps || newIvs)
                    {
                        validation = KeyValidationContext.Create(
                            tails,
                            probeFiles,
                            foundDumps.Count > 0 ? foundDumps.Values.ToArray() : null,
                            fileHeads,
                            foundIvs.Count > 0 ? foundIvs.Values.ToArray() : null);
                    }

                    if (foundKeys.Count > 0)
                    {
                        Report("Key candidate found. Testing directly against encrypted bundles…", 85);
                        CapturedCipher? best = null;
                        int bestValidated = 0;
                        int bestChecked = 0;
                        byte[][] candidateIvs = foundIvs.Count > 0 ? foundIvs.Values.ToArray() : Array.Empty<byte[]>();
                        PlaintextBundleDump[]? dumpsArray = foundDumps.Count > 0 ? foundDumps.Values.ToArray() : null;

                        foreach (CapturedKey key in foundKeys.Values)
                        {
                            if (RuntimeCipherRecovery.TryRecoverDirect(key, probeFiles, candidateIvs, out CapturedCipher? directCandidate)
                                && directCandidate != null)
                            {
                                int files = RuntimeCipherRecovery.ValidateOnFiles(directCandidate, probeFiles, out int filesChecked);
                                if (IsBetterCipherCandidate(directCandidate, files, filesChecked, best, bestValidated, bestChecked))
                                {
                                    bestValidated = files;
                                    bestChecked = filesChecked;
                                    best = directCandidate;
                                }
                            }

                            if (dumpsArray != null
                                && RuntimeCipherRecovery.TryRecover(key, probeFiles, dumpsArray, out CapturedCipher? dumpCandidate)
                                && dumpCandidate != null)
                            {
                                int files = RuntimeCipherRecovery.ValidateOnFiles(dumpCandidate, probeFiles, out int filesChecked);
                                if (IsBetterCipherCandidate(dumpCandidate, files, filesChecked, best, bestValidated, bestChecked))
                                {
                                    bestValidated = files;
                                    bestChecked = filesChecked;
                                    best = dumpCandidate;
                                }
                            }
                        }

                        if (best != null && bestValidated > 0)
                        {
                            validated = bestValidated;
                            checkedCount = bestChecked;
                            cipher = best;
                            profile = BuildProfile(target, best);
                            status = GameCaptureStatus.Succeeded;
                            message = $"Captured {best.Key.DisplayName} ({best.Key.Key.Length * 8}-bit) validated on {validated} of {checkedCount} file(s).";
                            break;
                        }

                        Report("Key candidate(s) found, but direct decryption is not confirmed yet. Scanning again…", 85);
                    }

                    await Task.Delay(runtime.PollDelay, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                status = GameCaptureStatus.Cancelled;
                message = "Capture cancelled.";
            }
            finally
            {
                Report("Closing the game…", 95);
                await runtime.CloseAllAsync().ConfigureAwait(false);
            }

            if (status == GameCaptureStatus.TimedOut && foundKeys.Count > 0)
            {
                status = GameCaptureStatus.UnconfirmedKey;
                message = "Key candidate(s) were found in memory, but none could decrypt the encrypted bundles directly (an unknown IV or custom header mask may be in use).";
            }

            Report(status == GameCaptureStatus.Succeeded ? "Done. The game was closed." : message, status == GameCaptureStatus.Succeeded ? 100 : 0);
            return new GameCaptureResult(status, message, profile, validated, checkedCount, cipher?.VerifiedBytes ?? 0);
        }

        private static bool IsBetterCipherCandidate(
            CapturedCipher candidate,
            int candidateValidated,
            int candidateChecked,
            CapturedCipher? currentBest,
            int currentValidated,
            int currentChecked)
        {
            if (candidateValidated <= 0)
            {
                return false;
            }

            if (currentBest == null)
            {
                return true;
            }

            if (candidateValidated != currentValidated)
            {
                return candidateValidated > currentValidated;
            }

            if (candidate.VerifiedBytes != currentBest.VerifiedBytes)
            {
                return candidate.VerifiedBytes > currentBest.VerifiedBytes;
            }

            return candidateChecked > currentChecked;
        }

        internal static CapturedProcessInfo? SelectPrimaryProcess(IReadOnlyList<CapturedProcessInfo> owned, string mainProcessName)
        {
            CapturedProcessInfo? best = null;
            int bestPriority = int.MaxValue;
            foreach (CapturedProcessInfo candidate in owned)
            {
                if (IsAuxiliaryProcess(candidate))
                {
                    continue;
                }

                int priority = string.Equals(candidate.Name, mainProcessName, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(candidate.MainPath)
                        && string.Equals(Path.GetFileNameWithoutExtension(candidate.MainPath), mainProcessName, StringComparison.OrdinalIgnoreCase))
                    ? 0
                    : 1;

                if (best == null
                    || priority < bestPriority
                    || (priority == bestPriority && candidate.WorkingSetBytes > best.Value.WorkingSetBytes)
                    || (priority == bestPriority && candidate.WorkingSetBytes == best.Value.WorkingSetBytes && candidate.Id < best.Value.Id))
                {
                    best = candidate;
                    bestPriority = priority;
                }
            }

            return best;
        }

        internal static bool IsAuxiliaryProcess(CapturedProcessInfo process)
            => GameCaptureTarget.IsAuxiliaryExecutable(process.Name)
                || GameCaptureTarget.IsAuxiliaryExecutable(process.MainPath);

        private static bool HasSuitableEncryptedFiles(IReadOnlyList<string> files)
        {
            foreach (string file in files)
            {
                try
                {
                    if (File.Exists(file) && new FileInfo(file).Length >= GameCaptureTarget.MinimumSampleFileBytes)
                    {
                        return true;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            return false;
        }

        private static string BuildPathPattern(GameCaptureTarget target)
        {
            string relative = Path.GetRelativePath(target.GameDirectory, target.SourceDirectory).Replace('\\', '/');
            string pattern = relative == "." ? $"*/{Path.GetFileName(target.GameDirectory)}/*"
                : relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)
                    ? target.SourceDirectory.Replace('\\', '/') + "/*"
                    : $"*/{Path.GetFileName(target.GameDirectory)}/{relative}/*";
            return pattern.IndexOfAny(new[] { ';', ',' }) >= 0 ? string.Empty : pattern;
        }

        internal static string? TryGetMainPath(Process process)
        {
            try
            {
                return process.MainModule?.FileName;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
            {
                return null;
            }
        }

        private static long WorkingSet(Process process)
        {
            try
            {
                return process.WorkingSet64;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                return 0;
            }
        }

        private static string SafeProcessName(Process process)
        {
            try
            {
                return process.ProcessName;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                return string.Empty;
            }
        }

        private static bool HasProcessExited(Process process)
        {
            try
            {
                return process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
            catch (Win32Exception)
            {
                // Access denied while querying exit status means the process still exists (e.g., protected/elevated).
                return false;
            }
        }

        private sealed class DefaultGameCaptureRuntime : IGameCaptureRuntime
        {
            private readonly OwnedProcessTracker tracker;

            public DefaultGameCaptureRuntime(GameCaptureTarget target)
            {
                tracker = new OwnedProcessTracker(target);
            }

            public bool IsSupported => GameKeyCapture.IsSupported;
            public TimeSpan EarlyExitGrace => GameKeyCapture.EarlyExitGrace;
            public TimeSpan PollDelay => DefaultPollDelay;
            public TimeSpan EmptyProcessPollDelay => DefaultPollDelay;
            public TimeSpan AccessDeniedRetryDelay => DefaultAccessDeniedRetryDelay;

            public bool TryDetectAntiCheat(string gameDirectory, out string reason)
                => AntiCheatDetector.TryDetect(gameDirectory, out reason);

            public bool IsAlreadyRunning(GameCaptureTarget target)
                => GameKeyCapture.IsRunning(target);

            public bool TryLaunch(GameCaptureTarget target, out int launchedId, out string? error)
            {
                launchedId = 0;
                error = null;
                try
                {
                    using Process? launched = Process.Start(new ProcessStartInfo(target.ExecutablePath)
                    {
                        WorkingDirectory = target.GameDirectory,
                        UseShellExecute = true,
                    });
                    launchedId = launched?.Id ?? 0;
                    tracker.MarkLaunched(launchedId);
                    return true;
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
                {
                    error = ex.Message;
                    return false;
                }
            }

            public IReadOnlyList<CapturedProcessInfo> RefreshOwned()
            {
                return tracker.RefreshOwned();
            }

            public bool IsProcessAlive(int processId)
                => ProcessMemoryReader.IsProcessAlive(processId);

            public bool IsProcessExitedError(int nativeErrorCode)
                => ProcessMemoryReader.IsProcessExitedError(nativeErrorCode);

            public bool IsAccessDeniedError(int nativeErrorCode)
                => ProcessMemoryReader.IsAccessDeniedError(nativeErrorCode);

            public GameMemoryScanResult ScanProcess(int processId, KeyValidationContext validation, int maxDumpBytes, CancellationToken cancellationToken)
                => GameMemoryCapture.ScanProcess(processId, validation, maxDumpBytes, cancellationToken);

            public Task CloseAllAsync()
                => tracker.CloseAllAsync();

            public void Dispose()
                => tracker.Dispose();
        }

        private sealed class OwnedProcessTracker : IDisposable
        {
            private readonly string prefix;
            private readonly string mainProcessName;
            private readonly HashSet<int> baseline = new();
            private readonly List<Process> owned = new();
            private readonly List<IDisposable> registryLeases = new();
            private DateTime? launchUtc;
            private int launchedId;

            public OwnedProcessTracker(GameCaptureTarget target)
            {
                prefix = Path.GetFullPath(target.GameDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                mainProcessName = Path.GetFileNameWithoutExtension(target.ExecutablePath);
                foreach (Process process in Process.GetProcesses())
                {
                    using (process)
                    {
                        try
                        {
                            baseline.Add(process.Id);
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                        {
                        }
                    }
                }
            }

            public void MarkLaunched(int processId)
            {
                launchUtc = DateTime.UtcNow;
                launchedId = processId;
            }

            public IReadOnlyList<CapturedProcessInfo> RefreshOwned()
            {
                Process[] snapshot = RefreshOwnedProcessesCore();
                var result = new List<CapturedProcessInfo>(snapshot.Length);
                foreach (Process process in snapshot)
                {
                    try
                    {
                        result.Add(new CapturedProcessInfo(
                            process.Id,
                            SafeProcessName(process),
                            TryGetMainPath(process),
                            WorkingSet(process)));
                    }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                    {
                    }
                }

                return result;
            }

            private Process[] RefreshOwnedProcessesCore()
            {
                var current = new List<Process>();
                foreach (Process process in Process.GetProcesses())
                {
                    if (IsOwned(process))
                    {
                        current.Add(process);
                    }
                    else
                    {
                        process.Dispose();
                    }
                }

                ReleaseRegistryLeases();
                foreach (Process stale in owned)
                {
                    stale.Dispose();
                }

                owned.Clear();
                owned.AddRange(current.OrderBy(process => IsAuxiliaryProcess(process) ? 1 : 0));
                foreach (Process process in owned)
                {
                    registryLeases.Add(AssetStudio.Processes.ManagedChildProcessRegistry.Register(process));
                }
                return owned.Count == 0 ? Array.Empty<Process>() : owned.ToArray();
            }

            private static bool IsAuxiliaryProcess(Process process)
                => GameCaptureTarget.IsAuxiliaryExecutable(SafeProcessName(process))
                    || GameCaptureTarget.IsAuxiliaryExecutable(TryGetMainPath(process));

            public async Task CloseAllAsync()
            {
                foreach (Process process in RefreshOwnedProcessesCore())
                {
                    try
                    {
                        if (!process.HasExited)
                        {
                            RequestGracefulExit(process);
                        }
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                    {
                    }
                }

                var deadline = DateTime.UtcNow + CloseGrace;
                while (DateTime.UtcNow < deadline)
                {
                    if (RefreshOwnedProcessesCore().Length == 0)
                    {
                        return;
                    }

                    await Task.Delay(500).ConfigureAwait(false);
                }

                foreach (Process process in RefreshOwnedProcessesCore())
                {
                    try
                    {
                        process.Kill(entireProcessTree: true);
                    }
                    catch (NotSupportedException)
                    {
                        try
                        {
                            process.Kill();
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                        {
                        }
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                    {
                    }
                }
            }

            private const int Sigterm = 15;

            [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
            private static extern int SendSignal(int processId, int signal);

            private static void RequestGracefulExit(Process process)
            {
                if (OperatingSystem.IsWindows())
                {
                    process.CloseMainWindow();
                }
                else if (OperatingSystem.IsLinux())
                {
                    SendSignal(process.Id, Sigterm);
                }
            }

            private bool IsOwned(Process process)
            {
                try
                {
                    if (baseline.Contains(process.Id) || HasProcessExited(process))
                    {
                        return false;
                    }

                    if (process.Id == launchedId && StartedAfterLaunch(process))
                    {
                        return true;
                    }

                    string? path = TryGetMainPath(process);
                    if (path != null)
                    {
                        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
                    }

                    return StartedAfterLaunch(process)
                        && string.Equals(process.ProcessName, mainProcessName, StringComparison.OrdinalIgnoreCase);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    return false;
                }
            }

            private bool StartedAfterLaunch(Process process)
                => launchUtc != null && process.StartTime.ToUniversalTime() >= launchUtc.Value.AddSeconds(-1);

            private void ReleaseRegistryLeases()
            {
                foreach (IDisposable lease in registryLeases)
                {
                    lease.Dispose();
                }

                registryLeases.Clear();
            }

            public void Dispose()
            {
                ReleaseRegistryLeases();
                foreach (Process process in owned)
                {
                    process.Dispose();
                }

                owned.Clear();
            }
        }
    }
}
