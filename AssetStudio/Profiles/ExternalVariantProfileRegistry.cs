#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Text;
using AssetStudio.Containers;

namespace AssetStudio.Profiles
{
    public sealed record RegisteredExternalVariantProfile(
        ExternalVariantProfile Profile,
        string? SourcePath,
        string? ProfileRootDirectory,
        ExternalVariantProfileValidationResult Validation);

    public sealed record ExternalVariantProfileProbeResult(
        string ProfileId,
        string InputPath,
        bool Matched,
        string HeaderKind,
        string? BundleSignature,
        uint? BundleVersion,
        string? UnityVersion,
        long? DeclaredBundleSize,
        bool IsSerializedFile,
        long SourceLength,
        long TransformedLength,
        IReadOnlyList<string> AppliedStages,
        long ElapsedMs,
        IReadOnlyList<ExternalVariantProfileDiagnostic> Diagnostics);

    public sealed class ExternalVariantProfileRegistry
    {
        private readonly object _sync = new();
        private readonly Dictionary<string, RegisteredExternalVariantProfile> _profiles = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (string? ChunkedVfsProfileId, IDisposable? ObfuscatedBundleRegistration)> _containerRegistrations =
            new(StringComparer.OrdinalIgnoreCase);

        public static string GetDefaultProfilesDirectory()
            => Path.Combine(DecryptionHelper.GetUserDataDirectory(), "VariantProfiles");

        public ExternalVariantProfileValidationResult Register(
            ExternalVariantProfile profile,
            string? sourcePath = null,
            string? profileRootDirectory = null)
        {
            ArgumentNullException.ThrowIfNull(profile);

            string? rootDir = !string.IsNullOrWhiteSpace(profileRootDirectory)
                ? Path.GetFullPath(profileRootDirectory)
                : (!string.IsNullOrWhiteSpace(sourcePath) ? Path.GetDirectoryName(Path.GetFullPath(sourcePath)) : null);

            ExternalVariantProfileValidationResult validation = profile.Validate(rootDir);
            if (!validation.IsValid)
            {
                return validation;
            }

            string? oldVfsId = null;
            IDisposable? oldBundleReg = null;
            string? newVfsId = null;
            IDisposable? newBundleReg = null;

            lock (_sync)
            {
                if (_containerRegistrations.Remove(profile.Id, out var prev))
                {
                    oldVfsId = prev.ChunkedVfsProfileId;
                    oldBundleReg = prev.ObfuscatedBundleRegistration;
                }

                _profiles[profile.Id] = new RegisteredExternalVariantProfile(
                    profile,
                    sourcePath is null ? null : Path.GetFullPath(sourcePath),
                    rootDir,
                    validation);
            }

            if (!string.IsNullOrEmpty(oldVfsId))
            {
                ChunkedCatalogVfsRegistry.UnregisterProfile(oldVfsId);
            }
            oldBundleReg?.Dispose();

            if (profile.Enabled)
            {
                if (profile.ChunkedCatalogVfs is { Enabled: true } vfsProfile)
                {
                    var vfsCopy = vfsProfile.Clone();
                    if (string.IsNullOrWhiteSpace(vfsCopy.ProfileId))
                    {
                        vfsCopy.ProfileId = profile.Id;
                    }
                    ChunkedCatalogVfsRegistry.RegisterProfile(vfsCopy);
                    newVfsId = vfsCopy.ProfileId;
                }

                if (profile.ObfuscatedBundleContainer is { Enabled: true } bundleProfile)
                {
                    var bundleCopy = bundleProfile.Clone();
                    if (string.IsNullOrWhiteSpace(bundleCopy.Id))
                    {
                        bundleCopy.Id = profile.Id;
                    }
                    newBundleReg = ObfuscatedBundleRegistry.RegisterProfile(bundleCopy);
                }

                if (!string.IsNullOrEmpty(newVfsId) || newBundleReg != null)
                {
                    lock (_sync)
                    {
                        _containerRegistrations[profile.Id] = (newVfsId, newBundleReg);
                    }
                }
            }

            return validation;
        }

        public bool Unregister(string profileId)
        {
            if (string.IsNullOrWhiteSpace(profileId))
            {
                return false;
            }

            string key = profileId.Trim();
            bool removed;
            string? vfsId = null;
            IDisposable? bundleReg = null;

            lock (_sync)
            {
                removed = _profiles.Remove(key);
                if (_containerRegistrations.Remove(key, out var reg))
                {
                    vfsId = reg.ChunkedVfsProfileId;
                    bundleReg = reg.ObfuscatedBundleRegistration;
                }
            }

            if (!string.IsNullOrEmpty(vfsId))
            {
                ChunkedCatalogVfsRegistry.UnregisterProfile(vfsId);
            }
            bundleReg?.Dispose();

            return removed;
        }

        public bool TryGet(string profileId, out RegisteredExternalVariantProfile? entry)
        {
            entry = null;
            if (string.IsNullOrWhiteSpace(profileId))
            {
                return false;
            }

            lock (_sync)
            {
                return _profiles.TryGetValue(profileId.Trim(), out entry);
            }
        }

        public IReadOnlyList<RegisteredExternalVariantProfile> GetAll()
        {
            lock (_sync)
            {
                return _profiles.Values
                    .OrderBy(static e => e.Profile.Priority)
                    .ThenBy(static e => e.Profile.Id, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
        }

        public IReadOnlyList<ExternalVariantProfileValidationResult> LoadFromDirectory(string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(directoryPath))
            {
                throw new ArgumentException("Directory path is required.", nameof(directoryPath));
            }

            string fullDir = Path.GetFullPath(directoryPath);
            if (!Directory.Exists(fullDir))
            {
                return Array.Empty<ExternalVariantProfileValidationResult>();
            }

            string[] files = Directory.GetFiles(fullDir, "*.json", SearchOption.TopDirectoryOnly);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);

            var results = new List<ExternalVariantProfileValidationResult>(files.Length);
            for (int i = 0; i < files.Length; i++)
            {
                results.Add(LoadFromFile(files[i]));
            }

            return results;
        }

        public ExternalVariantProfileValidationResult LoadFromFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return new ExternalVariantProfileValidationResult(
                    false,
                    string.Empty,
                    new[]
                    {
                        new ExternalVariantProfileDiagnostic(
                            "PROFILE_PATH_MISSING",
                            ExternalVariantProfileDiagnosticSeverity.Error,
                            "Profile file path is required.")
                    });
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(filePath);
            }
            catch (Exception ex)
            {
                return new ExternalVariantProfileValidationResult(
                    false,
                    string.Empty,
                    new[]
                    {
                        new ExternalVariantProfileDiagnostic(
                            "PROFILE_PATH_INVALID",
                            ExternalVariantProfileDiagnosticSeverity.Error,
                            $"Invalid profile path '{filePath}': {ex.Message}")
                    });
            }

            if (!File.Exists(fullPath))
            {
                return new ExternalVariantProfileValidationResult(
                    false,
                    string.Empty,
                    new[]
                    {
                        new ExternalVariantProfileDiagnostic(
                            "PROFILE_FILE_NOT_FOUND",
                            ExternalVariantProfileDiagnosticSeverity.Error,
                            $"Profile file does not exist: '{fullPath}'.")
                    });
            }

            try
            {
                ExternalVariantProfile profile = ExternalVariantProfile.LoadFromFile(fullPath);
                return Register(profile, sourcePath: fullPath, profileRootDirectory: Path.GetDirectoryName(fullPath));
            }
            catch (Exception ex)
            {
                return new ExternalVariantProfileValidationResult(
                    false,
                    string.Empty,
                    new[]
                    {
                        new ExternalVariantProfileDiagnostic(
                            "PROFILE_PARSE_ERROR",
                            ExternalVariantProfileDiagnosticSeverity.Error,
                            $"Failed to parse profile '{fullPath}': {ex.Message}")
                    });
            }
        }

        public IStreamTransformProvider CreateStreamTransformProvider(string providerId = "ExternalVariantProfileRegistry", int priority = 180)
            => new ExternalVariantProfileTransformProvider(this, providerId, priority);

        public static bool TryCreateTransformedStream(
            ExternalVariantProfile profile,
            Stream sourceStream,
            bool leaveSourceOpen,
            out Stream? transformedStream,
            out List<string> appliedStages,
            out string? error)
        {
            ArgumentNullException.ThrowIfNull(profile);
            ArgumentNullException.ThrowIfNull(sourceStream);

            transformedStream = null;
            appliedStages = new List<string>();
            error = null;

            if (!sourceStream.CanRead || !sourceStream.CanSeek)
            {
                error = "Input stream must be readable and seekable.";
                return false;
            }

            ExternalVariantStreamTransform? spec = profile.StreamTransform;
            if (spec is null)
            {
                transformedStream = new SubStream(sourceStream, 0, sourceStream.Length, leaveOpen: leaveSourceOpen);
                appliedStages.Add("passthrough");
                return true;
            }

            if (!ExternalVariantProfile.TryParseAlgorithm(spec.Algorithm, out StreamCipherAlgorithm algorithm))
            {
                error = $"Unsupported stream transform algorithm '{spec.Algorithm}'.";
                return false;
            }

            long offsetShift = Math.Max(0, spec.OffsetShift);
            if (offsetShift >= sourceStream.Length && sourceStream.Length > 0)
            {
                error = $"offsetShift ({offsetShift}) exceeds or equals source length ({sourceStream.Length}).";
                return false;
            }

            long originalSourcePosition = sourceStream.Position;
            Stream current = sourceStream;
            bool ownsCurrent = false;

            try
            {
                if (offsetShift > 0)
                {
                    current = new SubStream(current, offsetShift, sourceStream.Length - offsetShift, leaveOpen: !ownsCurrent);
                    ownsCurrent = true;
                    appliedStages.Add($"offset-shift:{offsetShift}");
                }

                byte[] keyBytes = Array.Empty<byte>();
                if (algorithm != StreamCipherAlgorithm.None
                    || !string.IsNullOrWhiteSpace(spec.XorKeyHex)
                    || !string.IsNullOrWhiteSpace(spec.KeyHex)
                    || !string.IsNullOrEmpty(spec.KeyUtf8))
                {
                    ExternalVariantProfile.TryResolveKeyBytes(spec, out keyBytes, out string? keyErr);
                    if (keyErr is not null || (algorithm != StreamCipherAlgorithm.None && keyBytes.Length == 0))
                    {
                        error = keyErr ?? "Missing or invalid key for stream transform.";
                        CleanupFailedPipeline(current, sourceStream, ownsCurrent, originalSourcePosition);
                        return false;
                    }
                }

                if (spec.HeaderMask is not null && spec.HeaderMask.ApplyBeforeCipher)
                {
                    if (!TryWrapHeaderMask(current, spec.HeaderMask, keyBytes, !ownsCurrent, out Stream? masked, out string? maskErr)
                        || masked is null)
                    {
                        error = maskErr ?? "Failed to apply pre-cipher header mask.";
                        CleanupFailedPipeline(current, sourceStream, ownsCurrent, originalSourcePosition);
                        return false;
                    }

                    current = masked;
                    ownsCurrent = true;
                    appliedStages.Add($"header-mask:{spec.HeaderMask.Type}(pre)");
                }

                if (algorithm == StreamCipherAlgorithm.Xor)
                {
                    var xorStream = new XorTransformStream(
                        current,
                        keyBytes,
                        headerSkipBytes: 0,
                        rangeStart: Math.Max(0, spec.RangeStart),
                        rangeLength: spec.RangeLength)
                    {
                        LeaveBaseStreamOpen = !ownsCurrent
                    };
                    current = xorStream;
                    ownsCurrent = true;
                    appliedStages.Add($"xor:{keyBytes.Length}B");
                }
                else if (algorithm != StreamCipherAlgorithm.None)
                {
                    long ivPrefixSkip = 0;
                    byte[]? ivOrNonce = null;

                    if (spec.IvFromStreamPrefix
                        && algorithm is StreamCipherAlgorithm.AesCbc or StreamCipherAlgorithm.AesCtr or StreamCipherAlgorithm.ChaCha20 or StreamCipherAlgorithm.RijndaelCbc)
                    {
                        int ivLen = algorithm == StreamCipherAlgorithm.ChaCha20
                            ? 12
                            : algorithm == StreamCipherAlgorithm.RijndaelCbc
                                ? (spec.BlockSizeBits == 0 ? 128 : spec.BlockSizeBits) / 8
                                : 16;

                        if (ivLen >= current.Length)
                        {
                            error = $"Stream is too short to read {ivLen}-byte IV prefix.";
                            CleanupFailedPipeline(current, sourceStream, ownsCurrent, originalSourcePosition);
                            return false;
                        }

                        ivOrNonce = new byte[ivLen];
                        current.Position = 0;
                        int read = 0;
                        while (read < ivLen)
                        {
                            int n = current.Read(ivOrNonce, read, ivLen - read);
                            if (n <= 0) break;
                            read += n;
                        }
                        current.Position = 0;
                        if (read < ivLen)
                        {
                            error = "Unexpected EOF while reading IV prefix.";
                            CleanupFailedPipeline(current, sourceStream, ownsCurrent, originalSourcePosition);
                            return false;
                        }

                        ivPrefixSkip = ivLen;
                    }
                    else if (!ExternalVariantProfile.TryResolveIvOrNonce(spec, algorithm, out ivOrNonce, out string? ivErr))
                    {
                        error = ivErr ?? "Invalid IV/nonce.";
                        CleanupFailedPipeline(current, sourceStream, ownsCurrent, originalSourcePosition);
                        return false;
                    }

                    bool pkcs7 = string.Equals(spec.Padding?.Trim(), "pkcs7", StringComparison.OrdinalIgnoreCase);

                    if (algorithm == StreamCipherAlgorithm.RijndaelCbc)
                    {
                        int blockBits = spec.BlockSizeBits == 0 ? 128 : spec.BlockSizeBits;
                        ivOrNonce ??= new byte[blockBits / 8];
                        var rijndaelStream = new RijndaelCbcTransformStream(
                            current,
                            new RijndaelBlockCipher(keyBytes, blockBits),
                            ivOrNonce,
                            headerSkipBytes: ivPrefixSkip,
                            pkcs7Padding: pkcs7)
                        {
                            LeaveBaseStreamOpen = !ownsCurrent
                        };
                        current = rijndaelStream;
                        ownsCurrent = true;
                        appliedStages.Add($"rijndael-cbc:{blockBits}b");
                    }
                    else
                    {
                        var cipherStream = new CipherTransformStream(
                            current,
                            algorithm,
                            keyBytes,
                            ivOrNonce,
                            headerSkipBytes: ivPrefixSkip,
                            rangeStart: Math.Max(0, spec.RangeStart),
                            rangeLength: spec.RangeLength,
                            pkcs7Padding: pkcs7,
                            counterStart: spec.CounterStart,
                            counterLittleEndian: spec.CounterLittleEndian)
                        {
                            LeaveBaseStreamOpen = !ownsCurrent
                        };
                        current = cipherStream;
                        ownsCurrent = true;
                        appliedStages.Add($"cipher:{algorithm.ToString().ToLowerInvariant()}");
                    }
                }

                if (spec.HeaderMask is not null && !spec.HeaderMask.ApplyBeforeCipher)
                {
                    if (!TryWrapHeaderMask(current, spec.HeaderMask, keyBytes, !ownsCurrent, out Stream? masked, out string? maskErr)
                        || masked is null)
                    {
                        error = maskErr ?? "Failed to apply post-cipher header mask.";
                        CleanupFailedPipeline(current, sourceStream, ownsCurrent, originalSourcePosition);
                        return false;
                    }

                    current = masked;
                    ownsCurrent = true;
                    appliedStages.Add($"header-mask:{spec.HeaderMask.Type}(post)");
                }

                if (ReferenceEquals(current, sourceStream))
                {
                    current = new SubStream(sourceStream, 0, sourceStream.Length, leaveOpen: leaveSourceOpen);
                    appliedStages.Add("passthrough");
                    current.Position = 0;
                    transformedStream = current;
                    return true;
                }

                current.Position = 0;
                transformedStream = leaveSourceOpen
                    ? current
                    : new OwnedSourceStreamWrapper(current, sourceStream);
                return true;
            }
            catch (Exception ex)
            {
                CleanupFailedPipeline(current, sourceStream, ownsCurrent, originalSourcePosition);
                error = ex.Message;
                return false;
            }
        }

        public static ExternalVariantProfileProbeResult ProbeFile(
            ExternalVariantProfile profile,
            string inputFilePath,
            string? profileRootDirectory = null)
        {
            ArgumentNullException.ThrowIfNull(profile);
            if (string.IsNullOrWhiteSpace(inputFilePath))
            {
                throw new ArgumentException("Input file path is required.", nameof(inputFilePath));
            }

            string fullPath = Path.GetFullPath(inputFilePath);
            using var fs = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 4096,
                FileOptions.RandomAccess);

            return ProbeStream(profile, fs, fullPath, profileRootDirectory);
        }

        public static ExternalVariantProfileProbeResult ProbeStream(
            ExternalVariantProfile profile,
            Stream sourceStream,
            string inputPath,
            string? profileRootDirectory = null)
        {
            ArgumentNullException.ThrowIfNull(profile);
            ArgumentNullException.ThrowIfNull(sourceStream);

            var sw = Stopwatch.StartNew();
            var diagnostics = new List<ExternalVariantProfileDiagnostic>();

            ExternalVariantProfileValidationResult validation = profile.Validate(profileRootDirectory);
            diagnostics.AddRange(validation.Diagnostics);
            if (!validation.IsValid)
            {
                sw.Stop();
                return new ExternalVariantProfileProbeResult(
                    profile.Id ?? string.Empty,
                    inputPath,
                    Matched: false,
                    HeaderKind: "InvalidProfile",
                    BundleSignature: null,
                    BundleVersion: null,
                    UnityVersion: null,
                    DeclaredBundleSize: null,
                    IsSerializedFile: false,
                    SourceLength: sourceStream.CanSeek ? sourceStream.Length : 0,
                    TransformedLength: 0,
                    AppliedStages: Array.Empty<string>(),
                    ElapsedMs: sw.ElapsedMilliseconds,
                    Diagnostics: diagnostics);
            }

            long originalPos = sourceStream.Position;
            long sourceLength = sourceStream.Length;

            try
            {
                if (!TryCreateTransformedStream(
                        profile,
                        sourceStream,
                        leaveSourceOpen: true,
                        out Stream? transformed,
                        out List<string> stages,
                        out string? transformErr)
                    || transformed is null)
                {
                    diagnostics.Add(new ExternalVariantProfileDiagnostic(
                        "PROFILE_TRANSFORM_FAILED",
                        ExternalVariantProfileDiagnosticSeverity.Error,
                        transformErr ?? "Failed to initialize stream transform."));
                    sw.Stop();
                    return new ExternalVariantProfileProbeResult(
                        profile.Id,
                        inputPath,
                        Matched: false,
                        HeaderKind: "TransformError",
                        BundleSignature: null,
                        BundleVersion: null,
                        UnityVersion: null,
                        DeclaredBundleSize: null,
                        IsSerializedFile: false,
                        SourceLength: sourceLength,
                        TransformedLength: 0,
                        AppliedStages: stages,
                        ElapsedMs: sw.ElapsedMilliseconds,
                        Diagnostics: diagnostics);
                }

                using (transformed)
                {
                    long transformedLength = transformed.Length;
                    int probeLen = (int)Math.Min(UnityHeaderProbe.DefaultProbeBufferSize, transformedLength);
                    byte[] probeBuf = new byte[probeLen];
                    transformed.Position = 0;

                    int totalRead = 0;
                    while (totalRead < probeLen)
                    {
                        int n = transformed.Read(probeBuf, totalRead, probeLen - totalRead);
                        if (n <= 0) break;
                        totalRead += n;
                    }

                    ReadOnlySpan<byte> span = probeBuf.AsSpan(0, totalRead);

                    // Check custom bundle signature remap if declared.
                    string? customSig = profile.CompressionRules?.CustomBundleSignature;
                    if (!string.IsNullOrWhiteSpace(customSig)
                        && span.Length >= customSig.Length + 1
                        && span[customSig.Length] == 0
                        && Encoding.ASCII.GetString(span.Slice(0, customSig.Length)) == customSig)
                    {
                        byte[] normalizedBuf = new byte[totalRead - customSig.Length + 7];
                        Encoding.ASCII.GetBytes("UnityFS", normalizedBuf.AsSpan(0, 7));
                        Buffer.BlockCopy(probeBuf, customSig.Length, normalizedBuf, 7, totalRead - customSig.Length);
                        long normalizedLen = transformedLength - customSig.Length + 7;

                        if (UnityHeaderProbe.TryParseUnityBundleHeader(
                                normalizedBuf,
                                0,
                                normalizedLen,
                                out _,
                                out uint cVer,
                                out string cUnityVer,
                                out long cBundleSize,
                                requireStrictValidation: true))
                        {
                            stages.Add($"signature-remap:{customSig}->UnityFS");
                            sw.Stop();
                            return new ExternalVariantProfileProbeResult(
                                profile.Id,
                                inputPath,
                                Matched: true,
                                HeaderKind: "UnityBundle",
                                BundleSignature: customSig,
                                BundleVersion: cVer,
                                UnityVersion: cUnityVer,
                                DeclaredBundleSize: cBundleSize,
                                IsSerializedFile: false,
                                SourceLength: sourceLength,
                                TransformedLength: transformedLength,
                                AppliedStages: stages,
                                ElapsedMs: sw.ElapsedMilliseconds,
                                Diagnostics: diagnostics);
                        }
                    }

                    if (UnityHeaderProbe.TryParseUnityBundleHeader(
                            span,
                            0,
                            transformedLength,
                            out string bundleSig,
                            out uint bundleVer,
                            out string unityVer,
                            out long declaredSize,
                            requireStrictValidation: true))
                    {
                        sw.Stop();
                        return new ExternalVariantProfileProbeResult(
                            profile.Id,
                            inputPath,
                            Matched: true,
                            HeaderKind: "UnityBundle",
                            BundleSignature: bundleSig,
                            BundleVersion: bundleVer,
                            UnityVersion: unityVer,
                            DeclaredBundleSize: declaredSize,
                            IsSerializedFile: false,
                            SourceLength: sourceLength,
                            TransformedLength: transformedLength,
                            AppliedStages: stages,
                            ElapsedMs: sw.ElapsedMilliseconds,
                            Diagnostics: diagnostics);
                    }

                    if (UnityHeaderProbe.IsSerializedFileHeader(span, transformedLength))
                    {
                        sw.Stop();
                        return new ExternalVariantProfileProbeResult(
                            profile.Id,
                            inputPath,
                            Matched: true,
                            HeaderKind: "SerializedFile",
                            BundleSignature: null,
                            BundleVersion: null,
                            UnityVersion: null,
                            DeclaredBundleSize: null,
                            IsSerializedFile: true,
                            SourceLength: sourceLength,
                            TransformedLength: transformedLength,
                            AppliedStages: stages,
                            ElapsedMs: sw.ElapsedMilliseconds,
                            Diagnostics: diagnostics);
                    }

                    string webSig = UnityHeaderProbe.ReadNullTerminatedAscii(span, 0, 20, out _);
                    if (string.Equals(webSig, "UnityWebData1.0", StringComparison.Ordinal))
                    {
                        sw.Stop();
                        return new ExternalVariantProfileProbeResult(
                            profile.Id,
                            inputPath,
                            Matched: true,
                            HeaderKind: "UnityWebData",
                            BundleSignature: webSig,
                            BundleVersion: null,
                            UnityVersion: null,
                            DeclaredBundleSize: null,
                            IsSerializedFile: false,
                            SourceLength: sourceLength,
                            TransformedLength: transformedLength,
                            AppliedStages: stages,
                            ElapsedMs: sw.ElapsedMilliseconds,
                            Diagnostics: diagnostics);
                    }

                    diagnostics.Add(new ExternalVariantProfileDiagnostic(
                        "PROFILE_PROBE_NO_UNITY_HEADER",
                        ExternalVariantProfileDiagnosticSeverity.Warning,
                        "Transformed stream did not match a recognized UnityFS, UnityWeb, UnityRaw, or SerializedFile header."));

                    sw.Stop();
                    return new ExternalVariantProfileProbeResult(
                        profile.Id,
                        inputPath,
                        Matched: false,
                        HeaderKind: "Unrecognized",
                        BundleSignature: null,
                        BundleVersion: null,
                        UnityVersion: null,
                        DeclaredBundleSize: null,
                        IsSerializedFile: false,
                        SourceLength: sourceLength,
                        TransformedLength: transformedLength,
                        AppliedStages: stages,
                        ElapsedMs: sw.ElapsedMilliseconds,
                        Diagnostics: diagnostics);
                }
            }
            finally
            {
                sourceStream.Position = originalPos;
            }
        }

        private static bool TryWrapHeaderMask(
            Stream inner,
            ExternalVariantHeaderMask maskSpec,
            ReadOnlySpan<byte> keyBytes,
            bool leaveInnerOpen,
            out Stream? wrapped,
            out string? error)
        {
            wrapped = null;
            if (!ExternalVariantProfile.TryBuildHeaderMaskBytes(maskSpec, keyBytes, inner.Length, out byte[] maskBytes, out error))
            {
                return false;
            }

            if (maskBytes.Length == 0)
            {
                error = "Resolved header mask is empty.";
                return false;
            }

            inner.Position = 0;
            wrapped = new HeaderMaskStream(inner, maskBytes, leaveInnerStreamOpen: leaveInnerOpen);
            return true;
        }

        private static void CleanupFailedPipeline(
            Stream current,
            Stream originalSource,
            bool ownsCurrent,
            long originalSourcePosition)
        {
            if (ownsCurrent && !ReferenceEquals(current, originalSource))
            {
                try
                {
                    current.Dispose();
                }
                catch
                {
                }
            }

            if (originalSource.CanSeek)
            {
                try
                {
                    originalSource.Position = originalSourcePosition;
                }
                catch
                {
                }
            }
        }

        private sealed class OwnedSourceStreamWrapper : Stream
        {
            private readonly Stream _inner;
            private readonly Stream _ownedSource;
            private bool _disposed;

            public OwnedSourceStreamWrapper(Stream inner, Stream ownedSource)
            {
                _inner = inner;
                _ownedSource = ownedSource;
            }

            public override bool CanRead => _inner.CanRead;
            public override bool CanSeek => _inner.CanSeek;
            public override bool CanWrite => _inner.CanWrite;
            public override long Length => _inner.Length;

            public override long Position
            {
                get => _inner.Position;
                set => _inner.Position = value;
            }

            public override void Flush() => _inner.Flush();
            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
            public override int Read(Span<byte> buffer) => _inner.Read(buffer);
            public override int ReadByte() => _inner.ReadByte();
            public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
            public override void SetLength(long value) => _inner.SetLength(value);
            public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

            protected override void Dispose(bool disposing)
            {
                if (disposing && !_disposed)
                {
                    _disposed = true;
                    try
                    {
                        _inner.Dispose();
                    }
                    finally
                    {
                        _ownedSource.Dispose();
                    }
                }

                base.Dispose(disposing);
            }

            public override async System.Threading.Tasks.ValueTask DisposeAsync()
            {
                if (!_disposed)
                {
                    _disposed = true;
                    try
                    {
                        await _inner.DisposeAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        await _ownedSource.DisposeAsync().ConfigureAwait(false);
                    }
                }

                await base.DisposeAsync().ConfigureAwait(false);
            }
        }

        internal static bool MatchesFileCriteria(
            ExternalVariantProfile profile,
            string filePath,
            ReadOnlySpan<byte> initialHeader,
            long streamLength)
        {
            ExternalVariantFileMatchers? matchers = profile.Matchers;
            if (matchers is null)
            {
                return true;
            }

            if (matchers.MinFileSize > 0 && streamLength < matchers.MinFileSize)
            {
                return false;
            }

            if (matchers.SizeMultiple > 0 && (streamLength % matchers.SizeMultiple) != 0)
            {
                return false;
            }

            string fileName = Path.GetFileName(filePath ?? string.Empty);
            if (matchers.FileNamePatterns is { Count: > 0 })
            {
                bool matched = false;
                for (int i = 0; i < matchers.FileNamePatterns.Count; i++)
                {
                    string pat = matchers.FileNamePatterns[i];
                    if (!string.IsNullOrWhiteSpace(pat)
                        && FileSystemName.MatchesSimpleExpression(pat.Trim(), fileName, ignoreCase: true))
                    {
                        matched = true;
                        break;
                    }
                }

                if (!matched)
                {
                    return false;
                }
            }

            if (matchers.PathPatterns is { Count: > 0 })
            {
                string normalizedPath = (filePath ?? string.Empty).Replace('\\', '/');
                bool matched = false;
                for (int i = 0; i < matchers.PathPatterns.Count; i++)
                {
                    string pat = matchers.PathPatterns[i];
                    if (!string.IsNullOrWhiteSpace(pat)
                        && FileSystemName.MatchesSimpleExpression(pat.Trim().Replace('\\', '/'), normalizedPath, ignoreCase: true))
                    {
                        matched = true;
                        break;
                    }
                }

                if (!matched)
                {
                    return false;
                }
            }

            if (!string.IsNullOrWhiteSpace(matchers.MagicHex))
            {
                if (!ExternalVariantProfile.TryParseBoundedHex(matchers.MagicHex, ExternalVariantProfile.MaxMagicBytes, out byte[] magic, out _))
                {
                    return false;
                }

                if (!UnityHeaderProbe.MatchesAt(initialHeader, matchers.MagicOffset, magic))
                {
                    return false;
                }
            }

            return true;
        }

        private sealed class ExternalVariantProfileTransformProvider : IStreamTransformProvider
        {
            private readonly ExternalVariantProfileRegistry _registry;

            public ExternalVariantProfileTransformProvider(
                ExternalVariantProfileRegistry registry,
                string providerId,
                int priority)
            {
                _registry = registry;
                Id = providerId;
                Priority = priority;
            }

            public string Id { get; }
            public int Priority { get; }

            public Stream? TryTransform(Stream stream, string filePath, ReadOnlySpan<byte> initialHeader)
            {
                IReadOnlyList<RegisteredExternalVariantProfile> entries = _registry.GetAll();
                if (entries.Count == 0)
                {
                    return null;
                }

                bool alreadyPlaintext = UnityHeaderProbe.TryParseUnityBundleHeader(initialHeader, 0, stream.Length, out _, out _, out _, out _)
                    || UnityHeaderProbe.IsSerializedFileHeader(initialHeader, stream.Length);

                long originalPos = stream.Position;

                for (int i = 0; i < entries.Count; i++)
                {
                    ExternalVariantProfile profile = entries[i].Profile;
                    if (!profile.Enabled || profile.StreamTransform is null)
                    {
                        continue;
                    }

                    if (profile.StreamTransform.ValidateUnityHeader && alreadyPlaintext)
                    {
                        continue;
                    }

                    if (!MatchesFileCriteria(profile, filePath, initialHeader, stream.Length))
                    {
                        continue;
                    }

                    if (profile.StreamTransform.ValidateUnityHeader)
                    {
                        ExternalVariantProfileProbeResult probe = ProbeStream(profile, stream, filePath, entries[i].ProfileRootDirectory);
                        stream.Position = originalPos;
                        if (!probe.Matched)
                        {
                            continue;
                        }
                    }

                    stream.Position = originalPos;
                    if (TryCreateTransformedStream(profile, stream, leaveSourceOpen: false, out Stream? candidate, out _, out _)
                        && candidate is not null)
                    {
                        return candidate;
                    }

                    stream.Position = originalPos;
                }

                return null;
            }
        }
    }
}
