using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Analysis;

namespace AssetStudio.Avalonia.Services.Decryption
{
    public sealed record DecryptionProfileEditorInput(
        string ProfileId,
        int AlgorithmIndex,
        string KeyInput,
        int KeyFormatIndex,
        string IvInput,
        int IvModeIndex,
        int PaddingIndex,
        string FileNamePattern,
        string PathPattern,
        bool ValidateUnityHeader,
        string SkipBytesText,
        string RangeStartText,
        string RangeLengthText,
        string MagicHex,
        string MagicOffsetText,
        int KdfIndex,
        string SaltInput,
        int SaltFormatIndex,
        string KdfIterationsText,
        int DerivedKeyLengthIndex,
        string CounterStartText,
        bool CounterLittleEndian,
        string Block512CatalogPath,
        string Block512Token);

    public sealed record DetectedAlgorithmCandidateSpec(
        string SchemeId,
        int AlgorithmIndex,
        string DisplayName,
        double Confidence,
        int MatchedFileCount,
        string FilePattern,
        string EvidenceSummary,
        long SuggestedSkipBytes,
        long SuggestedRangeStart,
        long SuggestedRangeLength,
        int SuggestedPaddingIndex,
        int SuggestedIvModeIndex,
        bool SuggestedIvFromPrefix,
        string? SuggestedCatalogPath);

    public sealed record VariantAdapterOptionSpec(
        string? AdapterId,
        string DisplayLabel,
        string DetailText);

    public sealed record DecryptionRegistrySnapshot(
        IReadOnlyList<DecryptionProfile> Profiles,
        string PluginsSummaryText,
        IReadOnlyList<VariantAdapterOptionSpec> VariantAdapterOptions,
        string? SelectedVariantAdapterId,
        string VariantAdaptersSummaryText);

    public sealed record TestKeyCandidateOption(
        int CandidateIndex,
        string SchemeId,
        int AlgorithmIndex,
        string DisplayName,
        string FilePattern,
        long SuggestedSkipBytes,
        long SuggestedRangeStart,
        long SuggestedRangeLength,
        int SuggestedPaddingIndex,
        int SuggestedIvModeIndex);

    public sealed record TestKeyCandidateWin(
        int CandidateIndex,
        string MatchedFilePath,
        long SkipBytes,
        long RangeStart,
        long RangeLength,
        int PaddingIndex,
        int IvModeIndex);

    public sealed record TestKeyWorkflowResult(
        bool Succeeded,
        string StatusMessage,
        string ValidationError,
        bool AutoEnabledStreamPrefixIv = false,
        TestKeyCandidateWin? MatchedCandidateWin = null);

    public sealed record GameKeyCaptureWorkflowResult(
        GameCaptureStatus Status,
        bool ProfileSaved,
        string StatusMessage,
        string ValidationError,
        string CaptureStatusText,
        string CaptureAntiCheatText);

    public sealed class DecryptionKeyWorkflowService
    {
        public static IReadOnlyList<string> DefaultAlgorithmOptions { get; } = new[]
        {
            "AES-CBC",
            "AES-CTR",
            "AES-ECB",
            "ChaCha20",
            "XOR",
            "Offset Skip (None)",
            "Custom ChaCha (512B Block XOR)",
            "Rijndael-CBC"
        };

        public static IReadOnlyList<string> DefaultKeyFormatOptions { get; } = new[]
        {
            "Hex",
            "UTF-8 Text"
        };

        public static IReadOnlyList<string> DefaultIvModeOptions { get; } = new[]
        {
            "Hex",
            "UTF-8 Text",
            "Read from Stream Prefix",
            "None (All Zeros)",
            "Derive from Filename (MD5)"
        };

        public static IReadOnlyList<string> DefaultPaddingOptions { get; } = new[]
        {
            "None",
            "PKCS7"
        };

        public static IReadOnlyList<string> DefaultKdfOptions { get; } = new[]
        {
            "None",
            "SHA-256",
            "MD5",
            "PBKDF2-SHA256",
            "PBKDF2-SHA1",
            "PBKDF1-SHA1"
        };

        public static IReadOnlyList<string> DefaultSaltFormatOptions { get; } = new[]
        {
            "UTF-8 Text",
            "Hex"
        };

        public static IReadOnlyList<string> DefaultDerivedKeyLengthOptions { get; } = new[]
        {
            "Auto (32 bytes)",
            "16 bytes (128-bit)",
            "24 bytes (192-bit)",
            "32 bytes (256-bit)"
        };

        private static readonly HashSet<string> SkippedSampleExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".dll", ".pdb", ".so", ".dylib", ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".ico", ".webp", ".svg",
            ".txt", ".md", ".json", ".xml", ".yaml", ".yml", ".ini", ".cfg", ".config", ".info", ".log", ".meta", ".cs", ".h", ".cpp",
            ".shader", ".hlsl", ".cginc", ".ttf", ".otf", ".wav", ".mp3", ".ogg", ".mp4", ".webm", ".db", ".db-wal", ".db-shm",
            ".ress", ".resource"
        };

        public bool IsGameKeyCaptureSupported => GameKeyCapture.IsSupported;

        public string DeriveDefaultFilePattern(IReadOnlyList<StreamEncryptionBarrier>? detectedBarriers)
        {
            return DeriveFilePatternFromPaths(
                detectedBarriers?
                    .Where(static b => !UnityHeaderProbe.IsNonStreamDiagnosticHint(b.ProviderId))
                    .Select(static b => b.FilePath));
        }

        public string DeriveFilePatternFromPaths(IEnumerable<string>? paths)
        {
            if (paths == null)
            {
                return string.Empty;
            }

            var patterns = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var rawPath in paths)
            {
                if (string.IsNullOrWhiteSpace(rawPath))
                {
                    continue;
                }

                var fileName = Path.GetFileName(rawPath.Replace('\\', '/'));
                if (string.IsNullOrWhiteSpace(fileName))
                {
                    continue;
                }

                var ext = Path.GetExtension(fileName);
                string pattern = !string.IsNullOrWhiteSpace(ext) ? "*" + ext : fileName;
                if (seen.Add(pattern))
                {
                    patterns.Add(pattern);
                }
            }

            return string.Join(";", patterns);
        }

        public List<string> CollectInitialCaptureCandidates(
            IReadOnlyList<StreamEncryptionBarrier>? detectedBarriers,
            int encryptedFileCount,
            string? projectRoot)
        {
            var candidates = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var blockAligned = new List<string>();
            var others = new List<string>();

            foreach (var barrier in detectedBarriers ?? Array.Empty<StreamEncryptionBarrier>())
            {
                if (UnityHeaderProbe.IsNonStreamDiagnosticHint(barrier.ProviderId))
                {
                    continue;
                }

                var path = barrier.FilePath;
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || !seen.Add(path))
                {
                    continue;
                }

                var ext = Path.GetExtension(path);
                if (string.Equals(ext, ".json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (IsBlockAlignedSampleFile(path))
                {
                    blockAligned.Add(path);
                }
                else if (IsMinimumSizedSampleFile(path))
                {
                    others.Add(path);
                }
            }

            candidates.AddRange(blockAligned);
            candidates.AddRange(others);

            if (blockAligned.Count == 0
                && encryptedFileCount > 0
                && !string.IsNullOrWhiteSpace(projectRoot)
                && Directory.Exists(projectRoot))
            {
                var found = TryFindEncryptedSampleFileInDirectory(projectRoot);
                if (!string.IsNullOrWhiteSpace(found) && seen.Add(found))
                {
                    if (candidates.Count == 0 || IsBlockAlignedSampleFile(found))
                    {
                        candidates.Insert(0, found);
                    }
                    else
                    {
                        candidates.Add(found);
                    }
                }
            }

            return candidates;
        }

        public (GameCaptureTarget? Target, string? SelectedExecutablePath) ResolveInitialCaptureTarget(
            string? knownGameExecutablePath,
            string? projectRoot,
            List<string> captureCandidateFiles,
            ref string? captureSourceFile)
        {
            ArgumentNullException.ThrowIfNull(captureCandidateFiles);

            captureSourceFile = captureCandidateFiles.FirstOrDefault();
            string? selectedExecutablePath = null;
            GameCaptureTarget? captureTarget = null;

            if (!string.IsNullOrWhiteSpace(knownGameExecutablePath) && File.Exists(knownGameExecutablePath))
            {
                selectedExecutablePath = Path.GetFullPath(knownGameExecutablePath);
                captureTarget = TryBuildCaptureTargetForExecutable(
                    selectedExecutablePath,
                    projectRoot,
                    captureCandidateFiles,
                    ref captureSourceFile,
                    out _);
            }

            if (captureTarget == null && captureSourceFile != null)
            {
                captureTarget = GameCaptureTarget.TryResolve(captureSourceFile);
                if (captureTarget != null)
                {
                    selectedExecutablePath = captureTarget.ExecutablePath;
                }
            }

            return (captureTarget, selectedExecutablePath);
        }

        public GameCaptureTarget? TryBuildCaptureTargetForExecutable(
            string? executablePath,
            string? projectRoot,
            List<string> captureCandidateFiles,
            ref string? captureSourceFile,
            out string failureReason)
        {
            ArgumentNullException.ThrowIfNull(captureCandidateFiles);

            failureReason = string.Empty;
            if (string.IsNullOrWhiteSpace(executablePath))
            {
                failureReason = "No executable was selected.";
                return null;
            }

            if (!File.Exists(executablePath))
            {
                failureReason = "The selected file cannot be used as the game executable for these encrypted files.";
                return null;
            }

            var target = GameCaptureTarget.FromExecutable(executablePath, captureCandidateFiles);
            if (target != null)
            {
                return target;
            }

            var searchDirs = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot))
            {
                searchDirs.Add(projectRoot);
            }

            var exeDir = Path.GetDirectoryName(Path.GetFullPath(executablePath));
            if (!string.IsNullOrWhiteSpace(exeDir)
                && Directory.Exists(exeDir)
                && !searchDirs.Contains(exeDir, StringComparer.OrdinalIgnoreCase))
            {
                searchDirs.Add(exeDir);
            }

            foreach (var dir in searchDirs)
            {
                var discovered = TryFindEncryptedSampleFileInDirectory(dir);
                if (!string.IsNullOrWhiteSpace(discovered))
                {
                    if (!captureCandidateFiles.Contains(discovered, StringComparer.OrdinalIgnoreCase))
                    {
                        captureCandidateFiles.Insert(0, discovered);
                    }

                    captureSourceFile ??= discovered;
                    target = GameCaptureTarget.FromExecutable(executablePath, discovered);
                    if (target != null)
                    {
                        return target;
                    }
                }
            }

            failureReason = "The selected executable could not be paired with an encrypted bundle (>= 64 bytes) for runtime key capture.";
            return null;
        }

        public string? ResolveExecutablePickerStartDirectory(
            GameCaptureTarget? captureTarget,
            string? selectedExecutablePath,
            string? knownGameExecutablePath,
            string? projectRoot,
            string? captureSourceFile)
        {
            foreach (var candidateExe in new[] { captureTarget?.ExecutablePath, selectedExecutablePath, knownGameExecutablePath })
            {
                if (!string.IsNullOrWhiteSpace(candidateExe))
                {
                    var dir = Directory.Exists(candidateExe) ? candidateExe : Path.GetDirectoryName(candidateExe);
                    if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                    {
                        return dir;
                    }
                }
            }

            var fromProjectRoot = GameCaptureTarget.TryFindGameDirectoryFromPath(projectRoot);
            if (!string.IsNullOrWhiteSpace(fromProjectRoot) && Directory.Exists(fromProjectRoot))
            {
                return fromProjectRoot;
            }

            var fromSample = GameCaptureTarget.TryFindGameDirectoryFromPath(captureSourceFile);
            if (!string.IsNullOrWhiteSpace(fromSample) && Directory.Exists(fromSample))
            {
                return fromSample;
            }

            return !string.IsNullOrWhiteSpace(captureSourceFile) ? Path.GetDirectoryName(captureSourceFile) : null;
        }

        public async Task<GameKeyCaptureWorkflowResult> RunGameKeyCaptureAsync(
            GameCaptureTarget target,
            IProgress<GameCaptureProgress>? progress,
            string? userProfilesDirectoryOverride,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(target);

            GameCaptureResult result = await GameKeyCapture.RunAsync(target, progress, cancellationToken: cancellationToken);
            if (result.Status == GameCaptureStatus.Succeeded && result.Profile != null)
            {
                try
                {
                    GameKeyCapture.SaveProfile(result.Profile, userProfilesDirectoryOverride);
                    return new GameKeyCaptureWorkflowResult(
                        Status: result.Status,
                        ProfileSaved: true,
                        StatusMessage: $"Captured the key from {target.GameName} and saved profile '{result.Profile.Id}' ({result.ValidatedFiles} of {result.CheckedFiles} files validated).",
                        ValidationError: string.Empty,
                        CaptureStatusText: string.Empty,
                        CaptureAntiCheatText: string.Empty);
                }
                catch (Exception ex)
                {
                    return new GameKeyCaptureWorkflowResult(
                        Status: result.Status,
                        ProfileSaved: false,
                        StatusMessage: string.Empty,
                        ValidationError: $"The key was captured but the profile could not be saved: {ex.Message}",
                        CaptureStatusText: string.Empty,
                        CaptureAntiCheatText: string.Empty);
                }
            }

            if (result.Status == GameCaptureStatus.AntiCheatDetected)
            {
                return new GameKeyCaptureWorkflowResult(
                    Status: result.Status,
                    ProfileSaved: false,
                    StatusMessage: string.Empty,
                    ValidationError: string.Empty,
                    CaptureStatusText: "Capture aborted: the game is protected by anti-cheat.",
                    CaptureAntiCheatText: result.Message);
            }

            return new GameKeyCaptureWorkflowResult(
                Status: result.Status,
                ProfileSaved: false,
                StatusMessage: string.Empty,
                ValidationError: string.Empty,
                CaptureStatusText: result.Message,
                CaptureAntiCheatText: string.Empty);
        }

        public bool HasPendingEditorInput(DecryptionProfileEditorInput input)
        {
            ArgumentNullException.ThrowIfNull(input);

            if (input.AlgorithmIndex == 5)
            {
                return long.TryParse((input.SkipBytesText ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var skip) && skip > 0;
            }

            if (input.AlgorithmIndex == 6)
            {
                return !string.IsNullOrWhiteSpace(input.Block512CatalogPath) || !string.IsNullOrWhiteSpace(input.Block512Token);
            }

            return !string.IsNullOrWhiteSpace(input.KeyInput);
        }

        public bool TryBuildProfile(
            DecryptionProfileEditorInput input,
            out DecryptionProfile? profile,
            out string? error)
        {
            ArgumentNullException.ThrowIfNull(input);

            profile = null;
            error = null;

            if (!long.TryParse(string.IsNullOrWhiteSpace(input.SkipBytesText) ? "0" : input.SkipBytesText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var skipBytes) || skipBytes < 0)
            {
                error = "Skip Bytes must be a non-negative integer.";
                return false;
            }

            if (!long.TryParse(string.IsNullOrWhiteSpace(input.RangeStartText) ? "0" : input.RangeStartText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var rangeStart) || rangeStart < 0)
            {
                error = "Range Start must be a non-negative integer.";
                return false;
            }

            if (!long.TryParse(string.IsNullOrWhiteSpace(input.RangeLengthText) ? "-1" : input.RangeLengthText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var rangeLength) || rangeLength < -1)
            {
                error = "Range Length must be -1 (full file) or a non-negative integer.";
                return false;
            }

            return TryBuildProfileForSettings(
                input,
                input.AlgorithmIndex,
                skipBytes,
                rangeStart,
                rangeLength,
                input.PaddingIndex,
                input.IvModeIndex,
                out profile,
                out error);
        }

        public bool TryBuildProfileForSettings(
            DecryptionProfileEditorInput input,
            int algorithmIndex,
            long skipBytes,
            long rangeStart,
            long rangeLength,
            int paddingIndex,
            int ivModeIndex,
            out DecryptionProfile? profile,
            out string? error)
        {
            ArgumentNullException.ThrowIfNull(input);

            profile = null;
            error = null;

            string algoName = AlgorithmIndexToSchemeId(algorithmIndex);

            if (!int.TryParse(string.IsNullOrWhiteSpace(input.MagicOffsetText) ? "0" : input.MagicOffsetText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var magicOffset) || magicOffset < 0)
            {
                error = "Magic Offset must be a non-negative integer.";
                return false;
            }

            if (!uint.TryParse(string.IsNullOrWhiteSpace(input.CounterStartText) ? "0" : input.CounterStartText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var counterStart))
            {
                error = "Counter Start must be a non-negative 32-bit integer.";
                return false;
            }

            if (!int.TryParse(string.IsNullOrWhiteSpace(input.KdfIterationsText) ? "1000" : input.KdfIterationsText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var kdfIterations) || kdfIterations <= 0)
            {
                error = "KDF Iterations must be a positive integer.";
                return false;
            }

            bool isBlock512 = algorithmIndex == 6;
            bool usesKey = algorithmIndex != 5 && !isBlock512;
            bool usesIv = algorithmIndex is 0 or 1 or 3 or 7;
            bool usesPadding = algorithmIndex is 0 or 2 or 7;
            bool usesKdfSalt = usesKey && input.KdfIndex is 3 or 4 or 5;

            var candidate = new DecryptionProfile
            {
                Id = string.IsNullOrWhiteSpace(input.ProfileId)
                    ? $"{algoName}-{DateTime.UtcNow:yyyyMMdd-HHmmss}"
                    : input.ProfileId.Trim(),
                Enabled = true,
                Algorithm = algoName,
                FileNamePattern = string.IsNullOrWhiteSpace(input.FileNamePattern) ? null : input.FileNamePattern.Trim(),
                PathPattern = string.IsNullOrWhiteSpace(input.PathPattern) ? null : input.PathPattern.Trim(),
                MagicHex = string.IsNullOrWhiteSpace(input.MagicHex) ? null : input.MagicHex.Trim(),
                MagicOffset = magicOffset,
                SkipBytes = skipBytes,
                RangeStart = rangeStart,
                RangeLength = rangeLength,
                ValidateUnityHeader = input.ValidateUnityHeader,
                Padding = usesPadding && paddingIndex == 1 ? "pkcs7" : "none",
                CounterStart = counterStart,
                CounterLittleEndian = input.CounterLittleEndian
            };

            DecryptionProfile? registered = DecryptionHelper.GetRegisteredProfiles()
                .FirstOrDefault(p => string.Equals(p.Id, candidate.Id, StringComparison.OrdinalIgnoreCase));
            if (registered != null)
            {
                candidate.BlockSizeBits = registered.BlockSizeBits;
                candidate.HeaderMask = registered.HeaderMask?.Clone();
            }

            if (isBlock512)
            {
                candidate.CatalogPath = string.IsNullOrWhiteSpace(input.Block512CatalogPath) ? null : input.Block512CatalogPath.Trim();
                candidate.Block512Token = string.IsNullOrWhiteSpace(input.Block512Token) ? null : input.Block512Token.Trim();
                if (candidate.SkipBytes == 0)
                {
                    candidate.SkipBytes = 26;
                }
            }

            if (usesKey)
            {
                if (input.KeyFormatIndex == 0)
                {
                    candidate.KeyHex = (input.KeyInput ?? string.Empty).Trim();
                }
                else
                {
                    candidate.KeyUtf8 = input.KeyInput ?? string.Empty;
                }

                string? kdf = input.KdfIndex switch
                {
                    1 => "sha256",
                    2 => "md5",
                    3 => "pbkdf2-sha256",
                    4 => "pbkdf2-sha1",
                    5 => "pbkdf1-sha1",
                    _ => null
                };
                if (kdf != null)
                {
                    candidate.KeyDerivation = kdf;
                    candidate.KdfIterations = kdfIterations;
                    candidate.DerivedKeyLength = input.DerivedKeyLengthIndex switch
                    {
                        1 => 16,
                        2 => 24,
                        3 => 32,
                        _ => 0
                    };
                    if (usesKdfSalt && !string.IsNullOrEmpty(input.SaltInput))
                    {
                        if (input.SaltFormatIndex == 1)
                        {
                            candidate.SaltHex = input.SaltInput.Trim();
                        }
                        else
                        {
                            candidate.SaltUtf8 = input.SaltInput;
                        }
                    }
                }
            }

            if (usesIv)
            {
                switch (ivModeIndex)
                {
                    case 0:
                        if (!string.IsNullOrWhiteSpace(input.IvInput))
                        {
                            if (algorithmIndex == 3)
                            {
                                candidate.NonceHex = input.IvInput.Trim();
                            }
                            else
                            {
                                candidate.IvHex = input.IvInput.Trim();
                            }
                        }
                        break;
                    case 1:
                        if (!string.IsNullOrEmpty(input.IvInput))
                        {
                            candidate.IvUtf8 = input.IvInput;
                        }
                        break;
                    case 2:
                        candidate.IvFromStreamPrefix = true;
                        break;
                    case 3:
                        break;
                    case 4:
                        candidate.IvFromFileNameHash = "md5";
                        break;
                }
            }

            if (!candidate.Validate(out error))
            {
                return false;
            }

            profile = candidate;
            return true;
        }

        public DecryptionProfileEditorInput ProjectProfileToEditorState(DecryptionProfile profile)
        {
            ArgumentNullException.ThrowIfNull(profile);

            StreamCipherAlgorithm algo;
            try
            {
                algo = profile.ResolveAlgorithm();
            }
            catch
            {
                algo = StreamCipherAlgorithm.AesCbc;
            }

            int algorithmIndex = StreamCipherAlgorithmToIndex(algo, fallbackIndex: 0);

            int keyFormatIndex;
            string keyInput;
            if (!string.IsNullOrWhiteSpace(profile.KeyHex))
            {
                keyFormatIndex = 0;
                keyInput = profile.KeyHex!;
            }
            else if (!string.IsNullOrEmpty(profile.KeyUtf8))
            {
                keyFormatIndex = 1;
                keyInput = profile.KeyUtf8!;
            }
            else if (!string.IsNullOrWhiteSpace(profile.XorKeyHex))
            {
                keyFormatIndex = 0;
                keyInput = profile.XorKeyHex!;
            }
            else
            {
                keyFormatIndex = 0;
                keyInput = string.Empty;
            }

            int ivModeIndex;
            string ivInput;
            if (profile.IvFromStreamPrefix)
            {
                ivModeIndex = 2;
                ivInput = string.Empty;
            }
            else if (!string.IsNullOrWhiteSpace(profile.IvFromFileNameHash))
            {
                ivModeIndex = 4;
                ivInput = string.Empty;
            }
            else if (!string.IsNullOrWhiteSpace(profile.IvHex) || !string.IsNullOrWhiteSpace(profile.NonceHex))
            {
                ivModeIndex = 0;
                ivInput = profile.IvHex ?? profile.NonceHex ?? string.Empty;
            }
            else if (!string.IsNullOrEmpty(profile.IvUtf8))
            {
                ivModeIndex = 1;
                ivInput = profile.IvUtf8!;
            }
            else
            {
                ivModeIndex = 3;
                ivInput = string.Empty;
            }

            int paddingIndex = string.Equals(profile.Padding?.Trim(), "pkcs7", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

            int kdfIndex = (profile.KeyDerivation ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "sha256" or "sha-256" => 1,
                "md5" => 2,
                "pbkdf2" or "pbkdf2-sha256" => 3,
                "pbkdf2-sha1" => 4,
                "pbkdf1" or "pbkdf1-sha1" or "password-derive-bytes" => 5,
                _ => 0
            };

            int saltFormatIndex;
            string saltInput;
            if (!string.IsNullOrWhiteSpace(profile.SaltHex))
            {
                saltFormatIndex = 1;
                saltInput = profile.SaltHex!;
            }
            else
            {
                saltFormatIndex = 0;
                saltInput = profile.SaltUtf8 ?? string.Empty;
            }

            int derivedKeyLengthIndex = profile.DerivedKeyLength switch
            {
                16 => 1,
                24 => 2,
                32 => 3,
                _ => 0
            };

            return new DecryptionProfileEditorInput(
                ProfileId: profile.Id ?? string.Empty,
                AlgorithmIndex: algorithmIndex,
                KeyInput: keyInput,
                KeyFormatIndex: keyFormatIndex,
                IvInput: ivInput,
                IvModeIndex: ivModeIndex,
                PaddingIndex: paddingIndex,
                FileNamePattern: profile.FileNamePattern ?? string.Empty,
                PathPattern: profile.PathPattern ?? string.Empty,
                ValidateUnityHeader: profile.ValidateUnityHeader,
                SkipBytesText: profile.SkipBytes.ToString(CultureInfo.InvariantCulture),
                RangeStartText: profile.RangeStart.ToString(CultureInfo.InvariantCulture),
                RangeLengthText: profile.RangeLength.ToString(CultureInfo.InvariantCulture),
                MagicHex: profile.MagicHex ?? string.Empty,
                MagicOffsetText: profile.MagicOffset.ToString(CultureInfo.InvariantCulture),
                KdfIndex: kdfIndex,
                SaltInput: saltInput,
                SaltFormatIndex: saltFormatIndex,
                KdfIterationsText: (profile.KdfIterations > 0 ? profile.KdfIterations : 1000).ToString(CultureInfo.InvariantCulture),
                DerivedKeyLengthIndex: derivedKeyLengthIndex,
                CounterStartText: profile.CounterStart.ToString(CultureInfo.InvariantCulture),
                CounterLittleEndian: profile.CounterLittleEndian,
                Block512CatalogPath: profile.CatalogPath ?? string.Empty,
                Block512Token: profile.Block512Token ?? string.Empty);
        }

        public DecryptionRegistrySnapshot GetProfilesAndPluginsSnapshot()
        {
            var profiles = DecryptionHelper.GetRegisteredProfiles();
            var customProviders = DecryptionHelper.GetCustomProviders();
            var variantAdapters = DecryptionHelper.GetRegisteredVariantAdapters();

            string pluginsSummaryText = customProviders.Count == 0
                ? "External plugins: none loaded (drop IStreamTransformProvider or IGameVariantAdapter DLLs in Plugins/Decryption)"
                : $"External plugins loaded ({customProviders.Count}): {string.Join(", ", customProviders.Select(static p => p.Id))}";

            var adapterOptions = new List<VariantAdapterOptionSpec>(variantAdapters.Count + 1)
            {
                new(
                    AdapterId: null,
                    DisplayLabel: "Auto (match non-standard containers only)",
                    DetailText: "Standard plaintext Unity bundles and serialized files bypass modular adapters completely.")
            };

            foreach (var adapter in variantAdapters)
            {
                string minVer = string.IsNullOrWhiteSpace(adapter.SupportedVersions.MinUnityVersion) ? "*" : adapter.SupportedVersions.MinUnityVersion!;
                string maxVer = string.IsNullOrWhiteSpace(adapter.SupportedVersions.MaxUnityVersion) ? "*" : adapter.SupportedVersions.MaxUnityVersion!;
                string label = $"{adapter.DisplayName} ({adapter.Id} v{adapter.AdapterVersion})";
                string detail = $"Adapter '{adapter.Id}' v{adapter.AdapterVersion} | Unity {minVer}..{maxVer} | Priority {adapter.Priority}";
                adapterOptions.Add(new VariantAdapterOptionSpec(adapter.Id, label, detail));
            }

            string variantAdaptersSummaryText = variantAdapters.Count == 0
                ? "No modular game variant adapters registered. Standard Unity files never invoke variant adapters; drop IGameVariantAdapter DLLs in Plugins/Decryption to extend."
                : $"{variantAdapters.Count} modular game variant adapter(s) registered.";

            return new DecryptionRegistrySnapshot(
                Profiles: profiles,
                PluginsSummaryText: pluginsSummaryText,
                VariantAdapterOptions: adapterOptions,
                SelectedVariantAdapterId: DecryptionHelper.SelectedVariantAdapterId,
                VariantAdaptersSummaryText: variantAdaptersSummaryText);
        }

        public bool TrySetSelectedVariantAdapter(string? adapterId)
        {
            if (string.Equals(DecryptionHelper.SelectedVariantAdapterId, adapterId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            DecryptionHelper.SelectedVariantAdapterId = adapterId;
            return true;
        }

        public void SaveProfile(DecryptionProfile profile, string? userProfilesDirectoryOverride)
        {
            ArgumentNullException.ThrowIfNull(profile);
            DecryptionHelper.SaveProfileToUserDirectory(profile, userProfilesDirectoryOverride);
        }

        public bool DeleteProfile(string profileId, string? userProfilesDirectoryOverride)
        {
            if (string.IsNullOrWhiteSpace(profileId))
            {
                return false;
            }

            if (!DecryptionHelper.RemoveProfile(profileId, deleteUserFile: userProfilesDirectoryOverride == null))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(userProfilesDirectoryOverride))
            {
                var expected = Path.Combine(userProfilesDirectoryOverride, profileId + ".json");
                if (File.Exists(expected))
                {
                    try
                    {
                        File.Delete(expected);
                    }
                    catch
                    {
                    }
                }
            }

            return true;
        }

        public int ImportProfilesFromFiles(IEnumerable<string> files, string? userProfilesDirectoryOverride)
        {
            ArgumentNullException.ThrowIfNull(files);

            int totalImported = 0;
            foreach (var file in files)
            {
                totalImported += DecryptionHelper.ImportProfilesFromFile(
                    file,
                    saveToUserDirectory: true,
                    userDirectory: userProfilesDirectoryOverride);
            }

            return totalImported;
        }

        public string EnsureUserProfilesDirectory(string? userProfilesDirectoryOverride)
        {
            var dir = string.IsNullOrWhiteSpace(userProfilesDirectoryOverride)
                ? DecryptionHelper.GetUserDecryptionProfilesDirectory()
                : userProfilesDirectoryOverride;
            Directory.CreateDirectory(dir);
            return dir;
        }

        public string EnsureUserPluginsDirectory()
        {
            var dir = DecryptionHelper.GetUserDecryptionPluginsDirectory();
            Directory.CreateDirectory(dir);
            return dir;
        }

        public (int ProfilesCount, int PluginsCount) ReloadLocalProfilesAndPlugins(string? projectRoot)
        {
            return DecryptionHelper.ReloadLocalProfilesAndPlugins(projectRoot);
        }

        public int FindMatchingProfileIndex(IReadOnlyList<DecryptionProfile> profiles, int primaryAlgorithmIndex)
        {
            if (profiles == null || profiles.Count == 0)
            {
                return -1;
            }

            for (int i = 0; i < profiles.Count; i++)
            {
                var profile = profiles[i];
                if (profile == null || !profile.Enabled)
                {
                    continue;
                }

                try
                {
                    var algo = profile.ResolveAlgorithm();
                    int idx = StreamCipherAlgorithmToIndex(algo, fallbackIndex: -1);
                    if (idx == primaryAlgorithmIndex)
                    {
                        return i;
                    }
                }
                catch
                {
                }
            }

            return -1;
        }

        public IReadOnlyList<DetectedAlgorithmCandidateSpec> DiscoverAlgorithmCandidates(
            IReadOnlyList<StreamEncryptionBarrier>? detectedBarriers,
            IReadOnlyList<DecryptionHintEntry>? catalogHints,
            string defaultBarrierPattern)
        {
            var accumulators = new Dictionary<string, CandidateAccumulator>(StringComparer.OrdinalIgnoreCase);

            void RecordCandidate(DetectedCipherCandidate candidate, string? sourceFilePath, string? catalogPath)
            {
                int algoIndex = SchemeIdToAlgorithmIndex(candidate.SchemeId);
                if (algoIndex < 0)
                {
                    return;
                }

                if (!accumulators.TryGetValue(candidate.SchemeId, out var acc))
                {
                    acc = new CandidateAccumulator(candidate, algoIndex);
                    accumulators[candidate.SchemeId] = acc;
                }
                else
                {
                    bool replaceBest = candidate.Confidence > acc.BestCandidate.Confidence
                        || (Math.Abs(candidate.Confidence - acc.BestCandidate.Confidence) < 0.0001
                            && HasMoreSpecificStructure(candidate, acc.BestCandidate));
                    if (replaceBest)
                    {
                        acc.BestCandidate = candidate;
                        acc.PrimaryVariantFilePaths.Clear();
                    }
                }

                acc.HitCount++;
                if (!string.IsNullOrWhiteSpace(sourceFilePath))
                {
                    acc.MatchedFilePaths.Add(sourceFilePath);
                    if (candidate.SuggestedSkipBytes == acc.BestCandidate.SuggestedSkipBytes
                        && candidate.SuggestedRangeStart == acc.BestCandidate.SuggestedRangeStart
                        && candidate.SuggestedRangeLength == acc.BestCandidate.SuggestedRangeLength)
                    {
                        acc.PrimaryVariantFilePaths.Add(sourceFilePath);
                    }
                }

                if (string.IsNullOrWhiteSpace(acc.SuggestedCatalogPath)
                    && !string.IsNullOrWhiteSpace(catalogPath)
                    && File.Exists(catalogPath))
                {
                    acc.SuggestedCatalogPath = catalogPath;
                }
            }

            var streamBarriers = (detectedBarriers ?? Array.Empty<StreamEncryptionBarrier>())
                .Where(static b => !UnityHeaderProbe.IsNonStreamDiagnosticHint(b.ProviderId))
                .ToList();
            var hasFileBarriers = streamBarriers.Count > 0;
            if (hasFileBarriers)
            {
                foreach (var barrier in streamBarriers)
                {
                    var barrierCandidates = barrier.CandidateAlgorithms;
                    if (barrierCandidates == null || barrierCandidates.Count == 0)
                    {
                        barrierCandidates = AnalyzeBarrierFallback(barrier);
                    }

                    if (barrierCandidates != null)
                    {
                        foreach (var candidate in barrierCandidates)
                        {
                            RecordCandidate(candidate, barrier.FilePath, catalogPath: null);
                        }
                    }
                }
            }

            if (catalogHints != null && catalogHints.Count > 0)
            {
                var streamCatalogHints = catalogHints
                    .Where(static h => !UnityHeaderProbe.IsNonStreamDiagnosticHint(h.Provider))
                    .ToList();

                bool anyExplicitCatalogHint = false;
                foreach (var hint in streamCatalogHints)
                {
                    var explicitCandidates = UnityHeaderProbe.AnalyzeExplicitProviderHint(hint.Provider, hint.Reason);
                    if (explicitCandidates.Count > 0)
                    {
                        anyExplicitCatalogHint = true;
                        var sourcePath = !string.IsNullOrWhiteSpace(hint.Bundle) ? hint.Bundle : null;
                        foreach (var candidate in explicitCandidates)
                        {
                            RecordCandidate(candidate, sourcePath, hint.CatalogPath);
                        }
                    }
                }

                if (!hasFileBarriers && !anyExplicitCatalogHint)
                {
                    foreach (var hint in streamCatalogHints)
                    {
                        var sourcePath = !string.IsNullOrWhiteSpace(hint.Bundle) ? hint.Bundle : hint.CatalogPath;
                        var fallbackCandidates = UnityHeaderProbe.AnalyzeEncryptionCandidates(
                            ReadOnlySpan<byte>.Empty,
                            totalStreamLength: 0,
                            filePath: sourcePath,
                            providerHint: hint.Provider,
                            reasonHint: hint.Reason);
                        foreach (var candidate in fallbackCandidates)
                        {
                            RecordCandidate(candidate, !string.IsNullOrWhiteSpace(hint.Bundle) ? hint.Bundle : null, hint.CatalogPath);
                        }
                    }
                }
            }

            var ordered = accumulators.Values
                .OrderByDescending(static a => a.BestCandidate.Confidence)
                .ThenByDescending(static a => Math.Max(a.MatchedFilePaths.Count, a.HitCount))
                .ThenBy(static a => a.AlgorithmIndex)
                .ToList();

            var results = new List<DetectedAlgorithmCandidateSpec>(ordered.Count);
            foreach (var acc in ordered)
            {
                var best = acc.BestCandidate;
                var patternPaths = acc.PrimaryVariantFilePaths.Count > 0
                    ? acc.PrimaryVariantFilePaths
                    : acc.MatchedFilePaths;
                var candidatePattern = DeriveFilePatternFromPaths(patternPaths);
                if (string.IsNullOrWhiteSpace(candidatePattern))
                {
                    candidatePattern = defaultBarrierPattern;
                }

                int suggestedPaddingIndex = best.SuggestedPkcs7.HasValue
                    ? (best.SuggestedPkcs7.Value ? 1 : 0)
                    : -1;
                int suggestedIvModeIndex = best.SuggestedIvFromPrefix ? 2 : -1;

                results.Add(new DetectedAlgorithmCandidateSpec(
                    SchemeId: best.SchemeId,
                    AlgorithmIndex: acc.AlgorithmIndex,
                    DisplayName: best.DisplayName,
                    Confidence: best.Confidence,
                    MatchedFileCount: Math.Max(acc.MatchedFilePaths.Count, 1),
                    FilePattern: candidatePattern,
                    EvidenceSummary: best.Evidence,
                    SuggestedSkipBytes: best.SuggestedSkipBytes,
                    SuggestedRangeStart: best.SuggestedRangeStart,
                    SuggestedRangeLength: best.SuggestedRangeLength,
                    SuggestedPaddingIndex: suggestedPaddingIndex,
                    SuggestedIvModeIndex: suggestedIvModeIndex,
                    SuggestedIvFromPrefix: best.SuggestedIvFromPrefix,
                    SuggestedCatalogPath: acc.SuggestedCatalogPath));
            }

            return results;
        }

        public TestKeyWorkflowResult TestKey(
            IReadOnlyList<StreamEncryptionBarrier>? detectedBarriers,
            DecryptionProfileEditorInput editorInput,
            IReadOnlyList<TestKeyCandidateOption> checkedOtherCandidates)
        {
            ArgumentNullException.ThrowIfNull(editorInput);
            ArgumentNullException.ThrowIfNull(checkedOtherCandidates);

            var sampleEntries = SelectRepresentativeSampleBarriers(detectedBarriers, editorInput.FileNamePattern, maxSamples: 8);

            if (sampleEntries.Length == 0)
            {
                if (!TryBuildProfile(editorInput, out _, out var syntaxError))
                {
                    return new TestKeyWorkflowResult(
                        Succeeded: false,
                        StatusMessage: string.Empty,
                        ValidationError: syntaxError ?? "Invalid decryption profile.");
                }

                return new TestKeyWorkflowResult(
                    Succeeded: true,
                    StatusMessage: "Parameters are valid. No accessible sample encrypted file on disk to test against — click Apply & Re-analyze to test on load.",
                    ValidationError: string.Empty);
            }

            int testedAttempts = 0;

            bool currentValid = TryBuildProfile(editorInput, out var currentProfile, out var currentError);
            if (currentValid && currentProfile != null)
            {
                testedAttempts++;
                string currentAlgorithmName = GetAlgorithmDisplayName(editorInput.AlgorithmIndex);
                var orderedForCurrent = OrderSampleBarriersForPattern(sampleEntries, editorInput.FileNamePattern);
                foreach (var entry in orderedForCurrent)
                {
                    if (DecryptionHelper.TryTestProfileOnFile(currentProfile, entry.FilePath, out var unlockedHeader))
                    {
                        return new TestKeyWorkflowResult(
                            Succeeded: true,
                            StatusMessage: $"Key verified! Unlocked '{Path.GetFileName(entry.FilePath)}' as {unlockedHeader} using {currentAlgorithmName}.",
                            ValidationError: string.Empty);
                    }
                }

                if (editorInput.AlgorithmIndex is 0 or 1 or 3 or 7
                    && editorInput.IvModeIndex == 0
                    && string.IsNullOrWhiteSpace(editorInput.IvInput))
                {
                    var prefixProbe = currentProfile.Clone();
                    prefixProbe.IvFromStreamPrefix = true;
                    foreach (var entry in orderedForCurrent)
                    {
                        if (DecryptionHelper.TryTestProfileOnFile(prefixProbe, entry.FilePath, out var unlockedHeader))
                        {
                            return new TestKeyWorkflowResult(
                                Succeeded: true,
                                StatusMessage: $"Key verified (auto-enabled Stream Prefix IV)! Unlocked '{Path.GetFileName(entry.FilePath)}' as {unlockedHeader} using {currentAlgorithmName}.",
                                ValidationError: string.Empty,
                                AutoEnabledStreamPrefixIv: true);
                        }
                    }
                }
            }

            foreach (var candidate in checkedOtherCandidates)
            {
                var orderedForCandidate = OrderSampleBarriersForPattern(sampleEntries, candidate.FilePattern);
                foreach (var entry in orderedForCandidate)
                {
                    var barrierMatch = FindMatchingCandidateForBarrier(entry, candidate.SchemeId);
                    long trialSkip = barrierMatch?.SuggestedSkipBytes ?? candidate.SuggestedSkipBytes;
                    long trialRangeStart = barrierMatch?.SuggestedRangeStart ?? candidate.SuggestedRangeStart;
                    long trialRangeLength = barrierMatch?.SuggestedRangeLength ?? candidate.SuggestedRangeLength;
                    int trialPadding = barrierMatch?.SuggestedPkcs7 is bool barrierPkcs7
                        ? (barrierPkcs7 ? 1 : 0)
                        : (candidate.SuggestedPaddingIndex >= 0 ? candidate.SuggestedPaddingIndex : editorInput.PaddingIndex);
                    int trialIvMode = barrierMatch?.SuggestedIvFromPrefix == true
                        ? 2
                        : (candidate.SuggestedIvModeIndex >= 0 ? candidate.SuggestedIvModeIndex : editorInput.IvModeIndex);

                    if (!TryBuildProfileForSettings(
                        editorInput,
                        candidate.AlgorithmIndex,
                        trialSkip,
                        trialRangeStart,
                        trialRangeLength,
                        trialPadding,
                        trialIvMode,
                        out var trialProfile,
                        out _) || trialProfile == null)
                    {
                        continue;
                    }

                    testedAttempts++;
                    if (DecryptionHelper.TryTestProfileOnFile(trialProfile, entry.FilePath, out var winnerHeader))
                    {
                        return new TestKeyWorkflowResult(
                            Succeeded: true,
                            StatusMessage: $"Auto-selected {candidate.DisplayName}! Key verified on '{Path.GetFileName(entry.FilePath)}' ({winnerHeader}).",
                            ValidationError: string.Empty,
                            MatchedCandidateWin: new TestKeyCandidateWin(
                                candidate.CandidateIndex,
                                entry.FilePath,
                                trialSkip,
                                trialRangeStart,
                                trialRangeLength,
                                trialPadding,
                                trialIvMode));
                    }

                    if (candidate.AlgorithmIndex is 0 or 1 or 3 or 7
                        && trialIvMode == 0
                        && string.IsNullOrWhiteSpace(editorInput.IvInput))
                    {
                        var prefixTrial = trialProfile.Clone();
                        prefixTrial.IvFromStreamPrefix = true;
                        if (DecryptionHelper.TryTestProfileOnFile(prefixTrial, entry.FilePath, out var prefixHeader))
                        {
                            return new TestKeyWorkflowResult(
                                Succeeded: true,
                                StatusMessage: $"Auto-selected {candidate.DisplayName} (Stream Prefix IV)! Key verified on '{Path.GetFileName(entry.FilePath)}' ({prefixHeader}).",
                                ValidationError: string.Empty,
                                MatchedCandidateWin: new TestKeyCandidateWin(
                                    candidate.CandidateIndex,
                                    entry.FilePath,
                                    trialSkip,
                                    trialRangeStart,
                                    trialRangeLength,
                                    trialPadding,
                                    IvModeIndex: 2));
                        }
                    }
                }
            }

            if (!currentValid && !string.IsNullOrWhiteSpace(currentError))
            {
                return new TestKeyWorkflowResult(
                    Succeeded: false,
                    StatusMessage: string.Empty,
                    ValidationError: currentError);
            }

            return new TestKeyWorkflowResult(
                Succeeded: false,
                StatusMessage: string.Empty,
                ValidationError: $"Key did not unlock a valid Unity header on '{Path.GetFileName(sampleEntries[0].FilePath)}' (tested {Math.Max(1, testedAttempts)} algorithm(s)). Check key, IV/nonce, range, or padding.");
        }

        public static int SchemeIdToAlgorithmIndex(string? schemeId)
        {
            return (schemeId ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "aes-cbc" => 0,
                "aes-ctr" => 1,
                "aes-ecb" => 2,
                "chacha20" => 3,
                "xor" => 4,
                "none" => 5,
                "block512" or "block-512" or "block_512" or "chacha-512b-xor" or "custom-chacha-512b" => 6,
                "rijndael" or "rijndael-cbc" or "rijndaelcbc" or "rijndael_cbc" => 7,
                _ => -1
            };
        }

        public static string AlgorithmIndexToSchemeId(int algorithmIndex)
        {
            return algorithmIndex switch
            {
                0 => "aes-cbc",
                1 => "aes-ctr",
                2 => "aes-ecb",
                3 => "chacha20",
                4 => "xor",
                5 => "none",
                6 => "block512",
                7 => "rijndael-cbc",
                _ => "aes-cbc"
            };
        }

        public static int StreamCipherAlgorithmToIndex(StreamCipherAlgorithm algorithm, int fallbackIndex = 0)
        {
            return algorithm switch
            {
                StreamCipherAlgorithm.AesCbc => 0,
                StreamCipherAlgorithm.AesCtr => 1,
                StreamCipherAlgorithm.AesEcb => 2,
                StreamCipherAlgorithm.ChaCha20 => 3,
                StreamCipherAlgorithm.Xor => 4,
                StreamCipherAlgorithm.None => 5,
                StreamCipherAlgorithm.Block512 => 6,
                StreamCipherAlgorithm.RijndaelCbc => 7,
                _ => fallbackIndex
            };
        }

        private static string GetAlgorithmDisplayName(int algorithmIndex)
        {
            return algorithmIndex >= 0 && algorithmIndex < DefaultAlgorithmOptions.Count
                ? DefaultAlgorithmOptions[algorithmIndex]
                : DefaultAlgorithmOptions[0];
        }

        private static bool IsBlockAlignedSampleFile(string path)
        {
            try
            {
                var length = new FileInfo(path).Length;
                return length >= 64 && length % 16 == 0;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsMinimumSizedSampleFile(string path)
        {
            try
            {
                return new FileInfo(path).Length >= 64;
            }
            catch
            {
                return false;
            }
        }

        private static string? TryFindEncryptedSampleFileInDirectory(string rootDirectory)
        {
            const int maxScannedFiles = 32_768;
            var scanned = 0;
            var visitedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var priorityDirs = new List<string>(4);

            try
            {
                var fullRoot = Path.GetFullPath(rootDirectory);
                foreach (var dir in Directory.EnumerateDirectories(fullRoot, "*_Data", SearchOption.TopDirectoryOnly))
                {
                    var sa = Path.Combine(dir, "StreamingAssets");
                    if (Directory.Exists(sa))
                    {
                        priorityDirs.Add(sa);
                    }

                    priorityDirs.Add(dir);
                }

                var directSa = Path.Combine(fullRoot, "StreamingAssets");
                if (Directory.Exists(directSa))
                {
                    priorityDirs.Add(directSa);
                }

                var directAa = Path.Combine(fullRoot, "aa");
                if (Directory.Exists(directAa))
                {
                    priorityDirs.Add(directAa);
                }

                priorityDirs.Add(fullRoot);

                foreach (var searchRoot in priorityDirs)
                {
                    if (scanned >= maxScannedFiles || !Directory.Exists(searchRoot) || !visitedDirs.Add(searchRoot))
                    {
                        continue;
                    }

                    string? unalignedFallback = null;
                    foreach (var file in Directory.EnumerateFiles(searchRoot, "*", new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        IgnoreInaccessible = true
                    }))
                    {
                        if (++scanned > maxScannedFiles)
                        {
                            break;
                        }

                        var ext = Path.GetExtension(file);
                        if (!string.IsNullOrEmpty(ext) && SkippedSampleExtensions.Contains(ext))
                        {
                            continue;
                        }

                        if (LooksLikeEncryptedBundleCandidate(file, out bool isBlockAligned))
                        {
                            if (isBlockAligned)
                            {
                                return file;
                            }

                            unalignedFallback ??= file;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(unalignedFallback))
                    {
                        return unalignedFallback;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }

            return null;
        }

        private static bool LooksLikeEncryptedBundleCandidate(string path, out bool isBlockAligned)
        {
            isBlockAligned = false;
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long length = stream.Length;
                if (length < 64)
                {
                    return false;
                }

                isBlockAligned = length % 16 == 0;

                Span<byte> header = stackalloc byte[512];
                int read = 0;
                while (read < header.Length)
                {
                    int count = stream.Read(header.Slice(read));
                    if (count <= 0)
                    {
                        break;
                    }

                    read += count;
                }

                ReadOnlySpan<byte> probe = header.Slice(0, read);
                return !UnityHeaderProbe.TryParseUnityBundleHeader(probe, 0, length, out _, out _, out _, out _)
                    && !UnityHeaderProbe.IsSerializedFileHeader(probe, length);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        private static IReadOnlyList<DetectedCipherCandidate> AnalyzeBarrierFallback(StreamEncryptionBarrier barrier)
        {
            if (!string.IsNullOrWhiteSpace(barrier.FilePath) && File.Exists(barrier.FilePath))
            {
                try
                {
                    using var fs = new FileStream(barrier.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    int probeLen = (int)Math.Min(UnityHeaderProbe.DefaultProbeBufferSize, fs.Length);
                    if (probeLen >= 26)
                    {
                        var buf = new byte[probeLen];
                        int read = 0;
                        while (read < probeLen)
                        {
                            int n = fs.Read(buf, read, probeLen - read);
                            if (n <= 0)
                            {
                                break;
                            }

                            read += n;
                        }

                        return UnityHeaderProbe.AnalyzeEncryptionCandidates(
                            buf.AsSpan(0, read),
                            fs.Length,
                            barrier.FilePath,
                            barrier.ProviderId,
                            barrier.Reason);
                    }
                }
                catch
                {
                }
            }

            return UnityHeaderProbe.AnalyzeEncryptionCandidates(
                ReadOnlySpan<byte>.Empty,
                totalStreamLength: 0,
                filePath: barrier.FilePath,
                providerHint: barrier.ProviderId,
                reasonHint: barrier.Reason);
        }

        private static DetectedCipherCandidate? FindMatchingCandidateForBarrier(StreamEncryptionBarrier barrier, string schemeId)
        {
            var list = barrier.CandidateAlgorithms;
            if (list == null || list.Count == 0)
            {
                return null;
            }

            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i].SchemeId, schemeId, StringComparison.OrdinalIgnoreCase))
                {
                    return list[i];
                }
            }

            return null;
        }

        private static StreamEncryptionBarrier[] SelectRepresentativeSampleBarriers(
            IReadOnlyList<StreamEncryptionBarrier>? detectedBarriers,
            string? activeFileNamePattern,
            int maxSamples)
        {
            var accessibleBarriers = new List<StreamEncryptionBarrier>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var barrier in detectedBarriers ?? Array.Empty<StreamEncryptionBarrier>())
            {
                if (UnityHeaderProbe.IsNonStreamDiagnosticHint(barrier.ProviderId)
                    || string.IsNullOrWhiteSpace(barrier.FilePath)
                    || !File.Exists(barrier.FilePath))
                {
                    continue;
                }

                if (seenPaths.Add(barrier.FilePath))
                {
                    accessibleBarriers.Add(barrier);
                }
            }

            if (accessibleBarriers.Count == 0)
            {
                return Array.Empty<StreamEncryptionBarrier>();
            }

            var selected = new List<StreamEncryptionBarrier>(Math.Min(maxSamples, accessibleBarriers.Count));
            var selectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var coveredGroups = new HashSet<(string ProviderId, string ExtensionKey)>();

            static (string ProviderId, string ExtensionKey) BuildGroupKey(StreamEncryptionBarrier b)
            {
                var fileName = Path.GetFileName(b.FilePath.Replace('\\', '/'));
                var ext = Path.GetExtension(fileName);
                var extKey = string.IsNullOrWhiteSpace(ext) ? "(no-ext)" : ext.ToLowerInvariant();
                return ((b.ProviderId ?? string.Empty).ToLowerInvariant(), extKey);
            }

            if (!string.IsNullOrWhiteSpace(activeFileNamePattern))
            {
                foreach (var barrier in accessibleBarriers)
                {
                    if (selected.Count >= maxSamples)
                    {
                        break;
                    }

                    var fileName = Path.GetFileName(barrier.FilePath.Replace('\\', '/'));
                    if (!MatchesPatternList(fileName, activeFileNamePattern))
                    {
                        continue;
                    }

                    var groupKey = BuildGroupKey(barrier);
                    if (coveredGroups.Add(groupKey) && selectedPaths.Add(barrier.FilePath))
                    {
                        selected.Add(barrier);
                    }
                }
            }

            foreach (var barrier in accessibleBarriers)
            {
                if (selected.Count >= maxSamples)
                {
                    break;
                }

                var groupKey = BuildGroupKey(barrier);
                if (coveredGroups.Add(groupKey) && selectedPaths.Add(barrier.FilePath))
                {
                    selected.Add(barrier);
                }
            }

            foreach (var barrier in accessibleBarriers)
            {
                if (selected.Count >= maxSamples)
                {
                    break;
                }

                if (selectedPaths.Add(barrier.FilePath))
                {
                    selected.Add(barrier);
                }
            }

            return selected.ToArray();
        }

        private static StreamEncryptionBarrier[] OrderSampleBarriersForPattern(StreamEncryptionBarrier[] samples, string? patternList)
        {
            if (samples.Length <= 1 || string.IsNullOrWhiteSpace(patternList))
            {
                return samples;
            }

            var matching = new List<StreamEncryptionBarrier>(samples.Length);
            var others = new List<StreamEncryptionBarrier>(samples.Length);
            foreach (var barrier in samples)
            {
                var fileName = Path.GetFileName(barrier.FilePath.Replace('\\', '/'));
                if (MatchesPatternList(fileName, patternList))
                {
                    matching.Add(barrier);
                }
                else
                {
                    others.Add(barrier);
                }
            }

            if (matching.Count == 0 || others.Count == 0)
            {
                return samples;
            }

            matching.AddRange(others);
            return matching.ToArray();
        }

        private static bool MatchesPatternList(string fileName, string patternList)
        {
            if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(patternList))
            {
                return false;
            }

            var parts = patternList.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                var pattern = parts[i].Trim();
                if (pattern.Length > 0 && FileSystemName.MatchesSimpleExpression(pattern, fileName, ignoreCase: true))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool HasMoreSpecificStructure(DetectedCipherCandidate candidate, DetectedCipherCandidate existing)
        {
            static int Score(DetectedCipherCandidate c)
                => (c.SuggestedSkipBytes > 0 ? 1 : 0)
                   + (c.SuggestedRangeLength > 0 ? 2 : 0)
                   + (c.SuggestedRangeStart > 0 ? 1 : 0)
                   + (c.SuggestedIvFromPrefix ? 1 : 0);

            return Score(candidate) > Score(existing);
        }

        private sealed class CandidateAccumulator
        {
            public CandidateAccumulator(DetectedCipherCandidate initial, int algorithmIndex)
            {
                BestCandidate = initial;
                AlgorithmIndex = algorithmIndex;
            }

            public DetectedCipherCandidate BestCandidate { get; set; }
            public int AlgorithmIndex { get; }
            public HashSet<string> MatchedFilePaths { get; } = new(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> PrimaryVariantFilePaths { get; } = new(StringComparer.OrdinalIgnoreCase);
            public string? SuggestedCatalogPath { get; set; }
            public int HitCount { get; set; }
        }
    }
}
