#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Dxil;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.BatchExport;
using AssetStudio.Editing;
using AssetStudio.ExternalMiddleware;
using AssetStudio.ExternalMiddleware.Criware;
using AssetStudio.ExternalMiddleware.Fmod;
using AssetStudio.ExternalMiddleware.Video;
using AssetStudio.ExternalMiddleware.Wwise;
using AssetStudio.Security;
using Xunit;

namespace AssetStudio.Tests;

public sealed class FuzzTargetsAndSecurityHardeningTests
{
    private const long StrictAllocationBudgetBytes = 64L * 1024 * 1024;
    private const int MaxSmokedInputBytes = 256 * 1024;
    private const long MaxDecodedMiddlewareBytes = 256 * 1024;
    private const double MaxDecodedMiddlewareSeconds = 0.5;
    private const ulong SmokeHcaKey = 0x0123456789ABCDEFUL;
    private const ulong SmokeUsmKey = 0x1122334455667788UL;
    private static readonly byte[] SmokeFmodXorKey = "FuzzSecretKey123"u8.ToArray();

    private static readonly ExternalResourceLimits SmokeMiddlewareLimits = new()
    {
        MaxNestingDepth = 8,
        MaxDecompressedBytes = 2 * 1024 * 1024,
        MaxDecompressionRatio = 100.0,
        MaxContainerSizeBytes = MaxSmokedInputBytes,
        MaxEntryCount = 256,
        MaxMediaDurationSeconds = 5.0
    };

    private static readonly ExternalMiddlewareKeyProfileSet SmokeKeyProfiles = new(
        criwareHcaKeys: new[]
        {
            new CriwareHcaKeyProfile { Name = "smoke_hca_56", KeyCode = SmokeHcaKey, SubKey = 0x1234, CipherType = 56 },
            new CriwareHcaKeyProfile { Name = "smoke_hca_1", KeyCode = 0, CipherType = 1 }
        },
        fmodFsbKeys: new[]
        {
            new FmodFsbKeyProfile { Name = "smoke_fmod_xor", RawKeyBytes = SmokeFmodXorKey, CipherMode = FmodFsbCipherMode.Auto },
            new FmodFsbKeyProfile { Name = "smoke_fmod_plain", RawKeyBytes = SmokeFmodXorKey, CipherMode = FmodFsbCipherMode.PlainXor }
        });

    private static readonly ModPatchSafetyLimits SmokeModLimits = new(
        MaxEntryCount: 128,
        MaxSingleEntryUncompressedBytes: 2 * 1024 * 1024,
        MaxTotalUncompressedBytes: 4 * 1024 * 1024,
        MaxCompressionRatio: 100.0,
        MaxNestedArchiveDepth: 0,
        AllowExecutableArtifacts: false,
        MinBytesForCompressionRatioCheck: 4096,
        MaxManifestBytes: 256 * 1024);

    private static readonly VulkanShaderTargetProfile FullSm66Profile = new(
        TargetApiVersion: 0x00402000u,
        MaxSpirVVersion: 0x00010500u,
        SupportsBindlessTextures: true,
        SupportsClipControlZeroToOne: true,
        SupportsGeometryShader: false,
        SupportsTessellationShader: false,
        SupportsFragmentStoresAndAtomics: true,
        SupportsImageCubeArray: true,
        SupportsShaderOutputLayer: true);

    private readonly record struct ComputeVersionProfile(
        int[] UnityVersion,
        SerializedFileFormatVersion FormatVersion);

    private static readonly ComputeVersionProfile[] ComputeProfiles =
    {
        new(new[] { 2022, 3, 20, 1 }, SerializedFileFormatVersion.LargeFilesSupport),
        new(new[] { 6000, 5, 10, 1 }, (SerializedFileFormatVersion)23),
        new(new[] { 6000, 7, 1, 1 }, (SerializedFileFormatVersion)26),
        new(new[] { 7000, 0, 0, 22 }, SerializedFileFormatVersion.SharedTypeTrees),
        new(new[] { 5, 6, 7, 1 }, SerializedFileFormatVersion.RefactorTypeData),
        new(new[] { 2018, 4, 36, 1 }, SerializedFileFormatVersion.RefactorTypeData),
        new(new[] { 2019, 4, 40, 1 }, SerializedFileFormatVersion.RefactorTypeData),
        new(new[] { 2020, 3, 48, 1 }, SerializedFileFormatVersion.LargeFilesSupport),
        new(new[] { 6000, 0, 25, 1 }, SerializedFileFormatVersion.LargeFilesSupport)
    };

    [Theory]
    [InlineData("", SafePathRejectionReason.Empty)]
    [InlineData("   ", SafePathRejectionReason.Empty)]
    [InlineData("../escape.txt", SafePathRejectionReason.TraversalSegment)]
    [InlineData("a/../../escape.txt", SafePathRejectionReason.TraversalSegment)]
    [InlineData(@"..\escape.txt", SafePathRejectionReason.TraversalSegment)]
    [InlineData("a/./b.txt", SafePathRejectionReason.TraversalSegment)]
    [InlineData(@"a/b\c.txt", SafePathRejectionReason.MixedSeparators)]
    [InlineData(@"a\b/c.txt", SafePathRejectionReason.MixedSeparators)]
    [InlineData("a//b.txt", SafePathRejectionReason.RepeatedSeparator)]
    [InlineData(@"a\\b.txt", SafePathRejectionReason.RepeatedSeparator)]
    [InlineData("/etc/passwd", SafePathRejectionReason.RootedOrDriveQualified)]
    [InlineData(@"\Windows\System32\cmd.exe", SafePathRejectionReason.RootedOrDriveQualified)]
    [InlineData(@"C:\evil.txt", SafePathRejectionReason.RootedOrDriveQualified)]
    [InlineData("C:/evil.txt", SafePathRejectionReason.RootedOrDriveQualified)]
    [InlineData("C:relative.txt", SafePathRejectionReason.RootedOrDriveQualified)]
    [InlineData(@"\\server\share\file.bin", SafePathRejectionReason.UncOrDevicePath)]
    [InlineData("//server/share/file.bin", SafePathRejectionReason.UncOrDevicePath)]
    [InlineData(@"\\?\C:\evil.bin", SafePathRejectionReason.UncOrDevicePath)]
    [InlineData(@"\\.\pipe\evil", SafePathRejectionReason.UncOrDevicePath)]
    [InlineData("sub/file\0hidden.bin", SafePathRejectionReason.ControlCharacter)]
    [InlineData("sub/ctrl\x07.bin", SafePathRejectionReason.ControlCharacter)]
    [InlineData("sub/line\nbreak.bin", SafePathRejectionReason.ControlCharacter)]
    [InlineData("CON", SafePathRejectionReason.ReservedDeviceName)]
    [InlineData("CON.txt", SafePathRejectionReason.ReservedDeviceName)]
    [InlineData("sub/NUL.png", SafePathRejectionReason.ReservedDeviceName)]
    [InlineData("sub/PRN/file.bin", SafePathRejectionReason.ReservedDeviceName)]
    [InlineData("AUX.dat", SafePathRejectionReason.ReservedDeviceName)]
    [InlineData("COM1.log", SafePathRejectionReason.ReservedDeviceName)]
    [InlineData("LPT\u00B9.bin", SafePathRejectionReason.ReservedDeviceName)]
    [InlineData("sub/trailing_dot.", SafePathRejectionReason.TrailingDotOrWhitespace)]
    [InlineData("sub/trailing_space ", SafePathRejectionReason.TrailingDotOrWhitespace)]
    [InlineData("sub/ads:stream.bin", SafePathRejectionReason.RootedOrDriveQualified)]
    [InlineData("sub/bad*char.bin", SafePathRejectionReason.InvalidCharacter)]
    [InlineData("sub/dir/", SafePathRejectionReason.DirectoryEntry)]
    public void SafePathGuard_RejectsUnsafeEntryPathsWithExactReason(string rawPath, SafePathRejectionReason expectedReason)
    {
        var temp = Directory.CreateTempSubdirectory("as-spg-reject-");
        try
        {
            string root = Path.Combine(temp.FullName, "root");
            Directory.CreateDirectory(root);

            bool spanValid = SafePathGuard.TryValidateRelativeEntryPath(rawPath.AsSpan(), out var spanReason);
            Assert.False(spanValid);
            Assert.Equal(expectedReason, spanReason);

            bool normValid = SafePathGuard.TryNormalizeRelativeEntryPath(rawPath, out string normalized, out var normReason, out string? normErr);
            Assert.False(normValid);
            Assert.Equal(expectedReason, normReason);
            Assert.Equal(string.Empty, normalized);
            Assert.False(string.IsNullOrWhiteSpace(normErr));

            bool resolvedValid = SafePathGuard.TryResolveSafePath(root, rawPath, out string resolved, out var resReason, out _);
            Assert.False(resolvedValid);
            Assert.Equal(expectedReason, resReason);
            Assert.Equal(string.Empty, resolved);

            Assert.Throws<InvalidDataException>(() => SafePathGuard.ResolveSafePath(root, rawPath));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void SafePathGuard_DetectsSymlinkAndOpaqueReparsePointEscapesAcrossParentDirectories()
    {
        var temp = Directory.CreateTempSubdirectory("as-spg-symlink-");
        try
        {
            string root = Path.Combine(temp.FullName, "sandbox");
            string outside = Path.Combine(temp.FullName, "outside");
            string insideSub = Path.Combine(root, "assets");
            Directory.CreateDirectory(insideSub);
            Directory.CreateDirectory(outside);

            string escapeLink = Path.Combine(root, "assets", "escape_dir");
            string opaqueLink = Path.Combine(root, "assets", "opaque_rp");
            string intraLink = Path.Combine(root, "assets", "intra_link");
            string intraTarget = Path.Combine(root, "assets", "real_sub");
            Directory.CreateDirectory(intraTarget);

            var probes = new Dictionary<string, SymlinkProbeResult>(SafePathValidator.PathComparer)
            {
                [escapeLink] = new(Exists: true, IsLink: true, ResolvedTargetPath: outside),
                [opaqueLink] = new(Exists: true, IsLink: true, ResolvedTargetPath: null, ResolutionFailed: true, FailureReason: "Unresolvable reparse point"),
                [intraLink] = new(Exists: true, IsLink: true, ResolvedTargetPath: intraTarget)
            };

            SymlinkProbeResult Probe(string path) =>
                probes.TryGetValue(path, out var result)
                    ? result
                    : new SymlinkProbeResult(Exists: false, IsLink: false, ResolvedTargetPath: null);

            // Escape symlink in an ancestor directory must be rejected.
            Assert.False(SafePathGuard.TryResolveSafePath(
                root,
                "assets/escape_dir/nested/payload.bin",
                out _,
                out var escReason,
                out _,
                validateNoReparsePointEscape: true,
                linkProbe: Probe));
            Assert.Equal(SafePathRejectionReason.SymlinkOrReparsePoint, escReason);

            // Opaque reparse point (no resolved target) must fail closed.
            Assert.False(SafePathGuard.TryResolveSafePath(
                root,
                "assets/opaque_rp/payload.bin",
                out _,
                out var opaqueReason,
                out _,
                validateNoReparsePointEscape: true,
                linkProbe: Probe));
            Assert.Equal(SafePathRejectionReason.SymlinkOrReparsePoint, opaqueReason);

            // Intra-root symlink pointing inside sandbox remains valid.
            Assert.True(SafePathGuard.TryResolveSafePath(
                root,
                "assets/intra_link/payload.bin",
                out string resolvedIntra,
                out var intraReason,
                out _,
                validateNoReparsePointEscape: true,
                linkProbe: Probe));
            Assert.Equal(SafePathRejectionReason.None, intraReason);
            Assert.True(SafePathValidator.IsPathWithinRoot(root, resolvedIntra, allowEqualToRoot: false));

            // ValidateWritableOutputPath rejects escape targets directly.
            string targetThroughEscape = Path.Combine(escapeLink, "file.bin");
            Assert.Throws<InvalidDataException>(() =>
                SafePathGuard.ValidateWritableOutputPath(targetThroughEscape, rootDirectory: root, linkProbe: Probe));

            // Real OS symbolic link test when host permits creating symlinks without elevation.
            string realLinkPath = Path.Combine(root, "real_escape_link");
            bool createdRealLink = TryCreateDirectorySymlink(realLinkPath, outside);
            if (createdRealLink)
            {
                Assert.False(SafePathGuard.TryResolveSafePath(root, "real_escape_link/pwned.txt", out _, out var realReason, out _));
                Assert.Equal(SafePathRejectionReason.SymlinkOrReparsePoint, realReason);
                Assert.Throws<InvalidDataException>(() =>
                    SafePathGuard.EnsureSafeDirectory(root, Path.Combine(realLinkPath, "sub")));
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void SafePathGuard_DecompressionBudget_BlocksSizeAndRatioBombs()
    {
        Assert.True(SafePathGuard.TryValidateDecompressionBudget(
            compressedBytes: 2048,
            uncompressedBytesSoFar: 16384,
            maxUncompressedBytes: 1024 * 1024,
            maxCompressionRatio: 100.0,
            out var okReason,
            out _,
            minBytesForRatioCheck: 4096));
        Assert.Equal(SafePathRejectionReason.None, okReason);

        // Small entry below ratio check floor is allowed even with high apparent ratio.
        Assert.True(SafePathGuard.TryValidateDecompressionBudget(
            compressedBytes: 16,
            uncompressedBytesSoFar: 2048,
            maxUncompressedBytes: 1024 * 1024,
            maxCompressionRatio: 100.0,
            out _,
            out _,
            minBytesForRatioCheck: 4096));

        // Exceeding max uncompressed size fails closed.
        Assert.False(SafePathGuard.TryValidateDecompressionBudget(
            compressedBytes: 512 * 1024,
            uncompressedBytesSoFar: 2 * 1024 * 1024,
            maxUncompressedBytes: 1024 * 1024,
            maxCompressionRatio: 100.0,
            out var sizeReason,
            out _,
            minBytesForRatioCheck: 4096));
        Assert.Equal(SafePathRejectionReason.SizeBudgetExceeded, sizeReason);

        // High compression ratio bomb fails closed.
        Assert.False(SafePathGuard.TryValidateDecompressionBudget(
            compressedBytes: 1024,
            uncompressedBytesSoFar: 512 * 1024,
            maxUncompressedBytes: 10 * 1024 * 1024,
            maxCompressionRatio: 100.0,
            out var ratioReason,
            out _,
            minBytesForRatioCheck: 4096));
        Assert.Equal(SafePathRejectionReason.CompressionRatioExceeded, ratioReason);

        Assert.Throws<InvalidDataException>(() => SafePathGuard.ValidateDecompressionBudget(
            compressedBytes: 128,
            uncompressedBytesSoFar: 1024 * 1024,
            maxUncompressedBytes: 10 * 1024 * 1024,
            maxCompressionRatio: 100.0,
            declaredUncompressedBytes: -1,
            minBytesForRatioCheck: 4096));
    }

    [Fact]
    public void ModPatchPackage_RejectsZipSlipMixedSlashesDriveLettersUncSymlinksAndZipBombs()
    {
        var temp = Directory.CreateTempSubdirectory("as-mod-sec-");
        try
        {
            string targetRoot = Path.Combine(temp.FullName, "target");
            string backupRoot = Path.Combine(temp.FullName, "backups");
            Directory.CreateDirectory(targetRoot);
            Directory.CreateDirectory(backupRoot);

            string[] maliciousEntryNames =
            {
                "../escape.bin",
                @"assets\..\escape.bin",
                @"payload/sub\mixed.bin",
                @"C:\Windows\evil.bin",
                @"\\server\share\evil.bin",
                "payload/CON.bin"
            };

            for (int i = 0; i < maliciousEntryNames.Length; i++)
            {
                string pkgPath = Path.Combine(temp.FullName, $"malicious_path_{i}.asmod");
                WriteCustomZip(pkgPath, new (string, byte[], uint)[]
                {
                    ("manifest.json", Encoding.UTF8.GetBytes("{\"schemaVersion\":1,\"modId\":\"sec\",\"modName\":\"Sec\",\"version\":\"1.0.0\",\"patches\":[]}"), 0u),
                    (maliciousEntryNames[i], "evil"u8.ToArray(), 0u)
                });

                var report = ModPatchPackage.InspectPackageSafety(pkgPath, SmokeModLimits);
                Assert.False(report.IsSafe, $"Expected malicious .asmod entry '{maliciousEntryNames[i]}' to fail safety inspection.");
                Assert.Throws<InvalidDataException>(() => ModPatchPackage.ReadManifest(pkgPath, SmokeModLimits));
                var sim = ModPatchManager.SimulateApply(
                    pkgPath,
                    targetRoot,
                    new ModPatchApplyOptions { SafetyLimits = SmokeModLimits });
                Assert.False(sim.CanApply);
                Assert.NotEmpty(sim.SafetyIssues);
                Assert.Throws<InvalidDataException>(() => ModPatchManager.Apply(
                    pkgPath,
                    targetRoot,
                    backupRoot,
                    new ModPatchApplyOptions { SafetyLimits = SmokeModLimits }));
            }

            // Unix symbolic link entry inside .asmod must be rejected.
            string symlinkPkg = Path.Combine(temp.FullName, "unix_symlink.asmod");
            WriteCustomZip(symlinkPkg, new (string, byte[], uint)[]
            {
                ("manifest.json", Encoding.UTF8.GetBytes("{\"schemaVersion\":1,\"modId\":\"sec\",\"modName\":\"Sec\",\"version\":\"1.0.0\",\"patches\":[]}"), 0u),
                ("payload/link_out", Encoding.UTF8.GetBytes("../../outside"), 0xA1FF0000u)
            });
            var symReport = ModPatchPackage.InspectPackageSafety(symlinkPkg, SmokeModLimits);
            Assert.False(symReport.IsSafe);
            Assert.Throws<InvalidDataException>(() => ModPatchPackage.ReadManifest(symlinkPkg, SmokeModLimits));

            // High-ratio zip-bomb inside .asmod must be rejected.
            string bombPkg = Path.Combine(temp.FullName, "zip_bomb.asmod");
            WriteCustomZip(bombPkg, new (string, byte[], uint)[]
            {
                ("manifest.json", Encoding.UTF8.GetBytes("{\"schemaVersion\":1,\"modId\":\"sec\",\"modName\":\"Sec\",\"version\":\"1.0.0\",\"patches\":[]}"), 0u),
                ("payload/zeros.bin", new byte[1024 * 1024], 0u)
            }, CompressionLevel.SmallestSize);
            var bombReport = ModPatchPackage.InspectPackageSafety(bombPkg, SmokeModLimits);
            Assert.False(bombReport.IsSafe);
            Assert.Throws<InvalidDataException>(() => ModPatchPackage.ReadManifest(bombPkg, SmokeModLimits));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void ArchiveContainerAndZipIndex_RejectApkObbAabTraversalSymlinksAndZipBombs()
    {
        var temp = Directory.CreateTempSubdirectory("as-zip-sec-");
        try
        {
            // 1. Traversal, drive-letter, UNC, and Unix symlink entries rejected in strict mode and excluded in lenient mode.
            foreach (string ext in new[] { ".zip", ".apk", ".obb", ".aab" })
            {
                string archivePath = Path.Combine(temp.FullName, "adversarial" + ext);
                WriteCustomZip(archivePath, new (string, byte[], uint)[]
                {
                    ("assets/bin/Data/safe.bin", "safe"u8.ToArray(), 0u),
                    ("../zip_slip.bin", "bad"u8.ToArray(), 0u),
                    (@"C:\evil.bin", "bad"u8.ToArray(), 0u),
                    (@"\\server\share\evil.bin", "bad"u8.ToArray(), 0u),
                    ("assets/symlink_escape", Encoding.UTF8.GetBytes("/etc/passwd"), 0xA1FF0000u)
                }, CompressionLevel.NoCompression);

                Assert.Throws<InvalidDataException>(() =>
                    ArchiveContainerReader.Open(archivePath, throwOnUnsafeEntry: true));

                using var lenient = ArchiveContainerReader.Open(archivePath, throwOnUnsafeEntry: false);
                Assert.Single(lenient.Entries);
                Assert.Equal("assets/bin/Data/safe.bin", lenient.Entries[0].NormalizedPath);

                using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var storedIndex = ZipStoredEntryIndex.TryCreate(fs);
                Assert.NotNull(storedIndex);
                Assert.Equal(1, storedIndex!.StoredEntryCount);
                Assert.True(storedIndex.TryGetStoredData("assets/bin/Data/safe.bin", out _, out _));
                Assert.False(storedIndex.TryGetStoredData("../zip_slip.bin", out _, out _));
                Assert.False(storedIndex.TryGetStoredData("assets/symlink_escape", out _, out _));
            }

            // 2. High-ratio deflate zip-bomb rejected by ArchiveContainerReader.OpenEntryStream.
            string bombPath = Path.Combine(temp.FullName, "ratio_bomb.apk");
            WriteCustomZip(bombPath, new (string, byte[], uint)[]
            {
                ("assets/bin/Data/bomb.bin", new byte[1024 * 1024], 0u)
            }, CompressionLevel.SmallestSize);

            using (var container = ArchiveContainerReader.Open(bombPath, throwOnUnsafeEntry: true))
            {
                Assert.Throws<InvalidDataException>(() =>
                    container.OpenEntryStream(container.Entries[0], maxUncompressedBytes: 2 * 1024 * 1024, maxCompressionRatio: 50.0));
            }

            // 3. Forged header uncompressed size (claims 100 bytes while deflate stream inflates to 512 KiB) fails closed.
            string forgedPath = Path.Combine(temp.FullName, "forged_size.obb");
            byte[] forgedZip = BuildForgedSizeDeflateZip(actualBytes: 512 * 1024, declaredBytes: 100);
            File.WriteAllBytes(forgedPath, forgedZip);
            using (var container = ArchiveContainerReader.Open(forgedPath, throwOnUnsafeEntry: true))
            {
                Assert.Throws<InvalidDataException>(() =>
                    container.OpenEntryStream(container.Entries[0], maxUncompressedBytes: 64 * 1024, maxCompressionRatio: 50.0));
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void ExportPathHardening_BundleExtractorAndExportPathResolver_EnforceSafePathGuard()
    {
        var temp = Directory.CreateTempSubdirectory("as-export-sec-");
        try
        {
            string root = Path.Combine(temp.FullName, "export_root");
            Directory.CreateDirectory(root);

            // BundleExtractor blocks traversal, mixed slashes, drive letters, UNC, and control chars.
            foreach (string bad in new[]
            {
                "../outside.bin",
                @"sub\..\outside.bin",
                @"sub/a\b.bin",
                @"C:\evil.bin",
                @"\\server\share\evil.bin",
                "sub/nul\0char.bin"
            })
            {
                Assert.False(BundleExtractor.TryBuildSafeChildPath(root, bad, out _, out string? reason),
                    $"BundleExtractor should reject '{bad}'.");
                Assert.False(string.IsNullOrWhiteSpace(reason));
            }

            // BundleExtractor sanitizes reserved device names into safe filenames inside root.
            Assert.True(BundleExtractor.TryBuildSafeChildPath(root, "textures/CON.png", out string safeReserved, out _));
            Assert.True(SafePathValidator.IsPathWithinRoot(root, safeReserved, allowEqualToRoot: false));
            Assert.EndsWith("_CON.png", safeReserved, StringComparison.Ordinal);

            // ExportPathResolver keeps adversarial asset names and containers safely confined within outputRoot.
            var resolver = new ExportPathResolver(root, new ExportPathLayoutOptions
            {
                Layout = ExportDirectoryLayout.ByContainer
            });
            var origin = AssetHandleOrigin.Intern("CAB-sec", "test.assets", "hash", "2022.3.10f1");
            var maliciousHandle = AssetHandle.CreateWithOrigin(
                origin,
                null,
                42,
                @"../../C:\evil\CON",
                ClassIDType.Texture2D,
                @"../../\\server\share\NUL/hero",
                0,
                128);

            ResolvedExportPath resolved = resolver.Resolve(maliciousHandle, maliciousHandle.Name, ".png");
            Assert.True(SafePathValidator.IsPathWithinRoot(root, resolved.FullPath, allowEqualToRoot: false));
            Assert.True(SafePathGuard.TryValidateRelativeEntryPath(resolved.RelativePosixPath.AsSpan(), out _));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void ComputeShaderInspector_TypeTreeZeroByteCollectionBomb_FailsClosedWithBoundedAllocation()
    {
        string reproPath = Path.Combine(
            FuzzingRoot(),
            "Regressions",
            "compute-shader",
            "alloc-TypeTreeZeroByteCollection-be74b7751c01.bin");
        Assert.True(File.Exists(reproPath), $"Missing regression reproducer: {reproPath}");

        byte[] data = File.ReadAllBytes(reproPath);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Controlled(() => ExecuteComputeShaderInput(data));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated < 8L * 1024 * 1024,
            $"ComputeShader TypeTreeZeroByteCollection reproducer allocated {allocated:N0} bytes (expected < 8 MiB).");
    }

    [Fact]
    public void DxilSm6_CommittedRegressionReproducersAndReflectionOverflow_FailClosedWithoutCrash()
    {
        string dxilRegDir = Path.Combine(FuzzingRoot(), "Regressions", "dxil-sm6");
        string[] expectedFiles =
        {
            "crash-OverflowException-DxilReflectionInfo-6a506d57731e.bin",
            "crash-IndexOutOfRangeException-LlvmExtractVal-d795746208e5.bin",
            "crash-OverflowException-LlvmMetadataVbr-e45010f30b09.bin"
        };

        foreach (string fileName in expectedFiles)
        {
            string fullPath = Path.Combine(dxilRegDir, fileName);
            Assert.True(File.Exists(fullPath), $"Missing DXIL regression reproducer: {fullPath}");

            byte[] data = File.ReadAllBytes(fullPath);
            long before = GC.GetAllocatedBytesForCurrentThread();
            var ex = Record.Exception(() => ExecuteDxilInput(data));
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            if (ex != null)
            {
                AssertControlled(ex, $"dxil-sm6 regression {fileName}");
            }
            Assert.True(allocated < StrictAllocationBudgetBytes,
                $"DXIL regression '{fileName}' allocated {allocated:N0} bytes.");
        }

        // Direct unit regression for DxilReflectionInfo uint > int.MaxValue overflow guard.
        var overflowReflection = new DxilReflectionInfo(
            ShaderKind: DxilShaderKind.Compute,
            Stage: DxbcShaderStage.Compute,
            ShaderModelMajor: 6,
            ShaderModelMinor: 6,
            DxilMajor: 1,
            DxilMinor: 6,
            EntryPoint: "CSMain",
            ThreadsX: 8,
            ThreadsY: 1,
            ThreadsZ: 1,
            ShaderFlags: 0UL,
            Inputs: Array.Empty<DxilSignatureElement>(),
            Outputs: Array.Empty<DxilSignatureElement>(),
            PatchConstants: Array.Empty<DxilSignatureElement>(),
            ConstantBuffers: new[]
            {
                new DxilResourceDecl(
                    ResourceClass: DxilResourceClass.CBuffer,
                    RangeId: 0u,
                    Name: "BadCB",
                    Space: 0u,
                    LowerBound: 0x8000_0000u,
                    RangeSize: 1u,
                    Kind: DxilResourceKind.CBuffer,
                    SampleCount: 0u,
                    ElementType: DxilComponentType.Invalid,
                    GloballyCoherent: false,
                    HasCounter: false,
                    IsRov: false,
                    StrideBytes: 0u,
                    SizeBytes: 0xFFFF_FFF0u,
                    SamplerKind: DxilSamplerKind.Default,
                    Fields: Array.Empty<DxilCBufferField>())
            },
            ShaderResourceViews: new[]
            {
                new DxilResourceDecl(
                    ResourceClass: DxilResourceClass.Srv,
                    RangeId: 0u,
                    Name: "BadStructured",
                    Space: 0u,
                    LowerBound: 0x9000_0000u,
                    RangeSize: 1u,
                    Kind: DxilResourceKind.StructuredBuffer,
                    SampleCount: 0u,
                    ElementType: DxilComponentType.U32,
                    GloballyCoherent: false,
                    HasCounter: false,
                    IsRov: false,
                    StrideBytes: 16u,
                    SizeBytes: 0u,
                    SamplerKind: DxilSamplerKind.Default,
                    Fields: Array.Empty<DxilCBufferField>())
            },
            UnorderedAccessViews: Array.Empty<DxilResourceDecl>(),
            Samplers: Array.Empty<DxilResourceDecl>());

        Assert.Throws<InvalidDataException>(() => overflowReflection.ToPreviewBuffers());
        Assert.Throws<InvalidDataException>(() => overflowReflection.ToPreviewStructuredBuffers());
    }

    [Fact]
    public void CommittedNewTargetCorporaAndDictionaries_ExistAndReplayWithZeroCrashes()
    {
        string corpusRoot = Path.Combine(FuzzingRoot(), "Corpus");
        string dictRoot = Path.Combine(corpusRoot, "dictionaries");
        string[] targets = { "compute-shader", "dxil-sm6", "external-middleware", "archive-security" };

        var temp = Directory.CreateTempSubdirectory("as-new-corpus-replay-");
        try
        {
            foreach (string target in targets)
            {
                string dictPath = Path.Combine(dictRoot, target + ".dict");
                Assert.True(File.Exists(dictPath), $"Missing token dictionary: {dictPath}");
                Assert.True(new FileInfo(dictPath).Length > 0, $"Empty token dictionary: {dictPath}");

                string targetDir = Path.Combine(corpusRoot, target);
                Assert.True(Directory.Exists(targetDir), $"Missing seed corpus directory: {targetDir}");

                string[] seeds = Directory.EnumerateFiles(targetDir, "*.bin")
                    .OrderBy(p => p, StringComparer.Ordinal)
                    .ToArray();
                Assert.NotEmpty(seeds);

                foreach (string seedPath in seeds)
                {
                    byte[] bytes = File.ReadAllBytes(seedPath);
                    long before = GC.GetAllocatedBytesForCurrentThread();
                    var ex = Record.Exception(() => ExecuteTarget(target, bytes, temp.FullName));
                    long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

                    if (ex != null)
                    {
                        AssertControlled(ex, $"{target}/{Path.GetFileName(seedPath)}");
                    }
                    Assert.True(allocated < StrictAllocationBudgetBytes,
                        $"Corpus seed {target}/{Path.GetFileName(seedPath)} allocated {allocated:N0} bytes.");
                }
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void DeterministicSmokeFuzz_ComputeShader_Formats22To28TypeTreeAndDisassembly_ZeroCrashes()
    {
        RunDeterministicSmoke("compute-shader", seed: 0xC05F_2026UL, iterations: 300, protectedPrefix: 6);
    }

    [Fact]
    public void DeterministicSmokeFuzz_DxilSm6_DefaultVulkan11AndFullSm66Profiles_ZeroCrashes()
    {
        RunDeterministicSmoke("dxil-sm6", seed: 0xD111_2026UL, iterations: 300, protectedPrefix: 4);
    }

    [Fact]
    public void DeterministicSmokeFuzz_ExternalMiddleware_HcaCpkFmodWwiseOpusXma2Usm_ZeroCrashes()
    {
        RunDeterministicSmoke("external-middleware", seed: 0xE771_2026UL, iterations: 300, protectedPrefix: 4);
    }

    [Fact]
    public void DeterministicSmokeFuzz_ArchiveSecurity_SafePathGuardAsmodAndZipContainers_ZeroCrashes()
    {
        RunDeterministicSmoke("archive-security", seed: 0xA2C5_2026UL, iterations: 200, protectedPrefix: 4);
    }

    private static void RunDeterministicSmoke(string target, ulong seed, int iterations, int protectedPrefix)
    {
        string targetDir = Path.Combine(FuzzingRoot(), "Corpus", target);
        byte[][] seeds = Directory.EnumerateFiles(targetDir, "*.bin")
            .OrderBy(p => p, StringComparer.Ordinal)
            .Select(File.ReadAllBytes)
            .ToArray();
        Assert.NotEmpty(seeds);

        var temp = Directory.CreateTempSubdirectory($"as-smoke-{target}-");
        try
        {
            var rng = new XorShift(seed);
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < iterations; i++)
            {
                byte[] mutated = Mutate(seeds[rng.Next(seeds.Length)], rng, protectedPrefix);
                if (mutated.Length > MaxSmokedInputBytes)
                {
                    Array.Resize(ref mutated, MaxSmokedInputBytes);
                }

                long before = GC.GetAllocatedBytesForCurrentThread();
                var ex = Record.Exception(() => ExecuteTarget(target, mutated, temp.FullName));
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

                if (ex != null)
                {
                    AssertControlled(ex, $"{target} iter={i} len={mutated.Length}");
                }
                Assert.True(allocated < StrictAllocationBudgetBytes,
                    $"Smoke fuzz {target} iter={i} (len={mutated.Length}) allocated {allocated:N0} bytes.");
            }
            sw.Stop();
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(60),
                $"Smoke fuzz {target} took unexpectedly long: {sw.Elapsed.TotalSeconds:F1}s.");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void ExecuteTarget(string target, byte[] data, string scratchDir)
    {
        switch (target)
        {
            case "compute-shader":
                ExecuteComputeShaderInput(data);
                break;
            case "dxil-sm6":
                ExecuteDxilInput(data);
                break;
            case "external-middleware":
                ExecuteExternalMiddlewareInput(data);
                break;
            case "archive-security":
                ExecuteArchiveSecurityInput(data, scratchDir);
                break;
            default:
                throw new ArgumentException($"Unknown target '{target}'.", nameof(target));
        }
    }

    private static void ExecuteComputeShaderInput(byte[] data)
    {
        if (data.Length == 0)
        {
            return;
        }

        int profileIdx;
        byte modeFlags;
        byte[] payload;
        if (data.Length >= 6
            && data[0] == (byte)'C' && data[1] == (byte)'S'
            && data[2] == (byte)'F' && data[3] == (byte)'Z')
        {
            profileIdx = data[4] % ComputeProfiles.Length;
            modeFlags = data[5];
            payload = data.AsSpan(6).ToArray();
        }
        else
        {
            profileIdx = data[0] % ComputeProfiles.Length;
            modeFlags = 0;
            payload = data;
        }

        var profile = ComputeProfiles[profileIdx];

        if ((modeFlags & 4) != 0)
        {
            foreach (var (renderer, fmt) in new[]
            {
                (ComputeShaderRenderer.WebGpu, ComputeShaderBytecodeFormat.WgslGwcs),
                (ComputeShaderRenderer.Direct3D11, ComputeShaderBytecodeFormat.Dxbc),
                (ComputeShaderRenderer.Vulkan, ComputeShaderBytecodeFormat.SpirV),
                (ComputeShaderRenderer.Vulkan, ComputeShaderBytecodeFormat.SmolV)
            })
            {
                var synth = new ComputeShaderKernelVariantReport(
                    KernelName: "CSMain",
                    UniqueVariantIndex: 0,
                    TargetRenderer: renderer,
                    CacheKey: "smoke",
                    Keywords: Array.Empty<string>(),
                    KeywordAliases: Array.Empty<string>(),
                    ThreadGroupSizeX: 8,
                    ThreadGroupSizeY: 8,
                    ThreadGroupSizeZ: 1,
                    Requirements: 0,
                    BytecodeFormat: fmt,
                    BytecodeSize: payload.Length,
                    RawCode: payload,
                    ConstantBufferVariantIndices: Array.Empty<uint>(),
                    ConstantBuffers: Array.Empty<ComputeShaderResourceReport>(),
                    Textures: Array.Empty<ComputeShaderResourceReport>(),
                    BuiltinSamplers: Array.Empty<ComputeShaderBuiltinSamplerReport>(),
                    InBuffers: Array.Empty<ComputeShaderResourceReport>(),
                    OutBuffers: Array.Empty<ComputeShaderResourceReport>(),
                    CounterResources: Array.Empty<ComputeShaderResourceReport>(),
                    IndirectArgumentBuffers: Array.Empty<ComputeShaderResourceReport>(),
                    BytecodeReflection: ComputeShaderBytecodeReflection.Empty,
                    Diagnostics: Array.Empty<ComputeShaderDiagnostic>());
                Controlled(() => _ = ComputeShaderInspector.DisassembleKernel(synth));
            }
            return;
        }

        ComputeShaderInspectionReport? report = null;
        Controlled(() =>
        {
            report = ComputeShaderInspector.InspectBytes(payload, profile.UnityVersion, "SmokeCS");
            if (report.Success)
            {
                _ = ComputeShaderExporter.ReconstructComputeShader(report);
                _ = ComputeShaderExporter.BuildComputeShaderMeta(Guid.Empty.ToString("N"), report);
                int count = 0;
                foreach (var v in report.Variants)
                {
                    foreach (var parent in v.KernelParents)
                    {
                        foreach (var kv in parent.UniqueVariants)
                        {
                            if (count++ >= 4)
                            {
                                break;
                            }
                            Controlled(() => _ = ComputeShaderInspector.DisassembleKernel(kv));
                        }
                    }
                }
            }
        });

        Controlled(() =>
        {
            var preview = SerializedComputeShaderPreview.ReadFromPayload("SmokeCS", profile.UnityVersion, payload);
            foreach (string name in preview.GetKernelNames().Take(4))
            {
                _ = preview.GetKernel(name);
            }
        });

        if ((modeFlags & 1) != 0 || (modeFlags & 2) != 0)
        {
            bool withTypeTree = (modeFlags & 2) != 0;
            Controlled(() =>
            {
                var (cs, sf) = CreateInMemoryComputeShader("SmokeObjCS", profile.UnityVersion, profile.FormatVersion, payload, withTypeTree);
                using (sf.reader)
                {
                    var inspected = ComputeShaderInspector.TryInspect(cs);
                    if (inspected.Success)
                    {
                        _ = ComputeShaderExporter.ReconstructComputeShader(inspected);
                    }
                }
            });
        }
    }

    private static void ExecuteDxilInput(byte[] data)
    {
        if (data.Length == 0)
        {
            return;
        }

        _ = DxilContainerParser.TryPeekProgramHeader(data, out _);
        Controlled(() => _ = DxilContainerParser.InspectMetadata(data));

        DxilContainer? container = null;
        Controlled(() => container = DxilContainerParser.Parse(data));
        if (container != null && container.BitcodeBytes.Length > 0)
        {
            Controlled(() => _ = LlvmBitcodeReader.Read(container.BitcodeBytes));
        }
        else if (data.Length >= 4
            && ((data[0] == (byte)'B' && data[1] == (byte)'C' && data[2] == 0xC0 && data[3] == 0xDE)
                || (data[0] == 0xDE && data[1] == 0xC0 && data[2] == 0x17 && data[3] == 0x0B)))
        {
            Controlled(() => _ = LlvmBitcodeReader.Read(data));
        }

        DxilProgram? anyProgram = null;
        Controlled(() => anyProgram = DxilProgramParser.ParseAnyStage(data));
        if (anyProgram != null)
        {
            Controlled(() =>
            {
                _ = anyProgram.Reflection.ToPreviewBuffers();
                _ = anyProgram.Reflection.ToPreviewTextures();
                _ = anyProgram.Reflection.ToPreviewStructuredBuffers();
                _ = anyProgram.Reflection.ToPreviewUavs();
                _ = anyProgram.Reflection.ToPreviewSamplers();
                _ = anyProgram.Reflection.ToShaderPreviewStage(data);
            });
        }

        DxilProgram? program = null;
        Controlled(() => program = DxilProgramParser.Parse(data));
        if (program != null)
        {
            foreach (var profile in new[] { VulkanShaderTargetProfile.DefaultVulkan11, FullSm66Profile })
            {
                byte[]? spv = null;
                Controlled(() => spv = DxilToSpirVTranslator.Translate(program, profile));
                if (spv != null)
                {
                    Assert.True(
                        DxilToSpirVTranslator.TryValidateSpirVWords(spv, out string? spvErr, out _),
                        $"DxilToSpirVTranslator produced invalid SPIR-V: {spvErr}");
                }
            }
        }
    }

    private static void ExecuteExternalMiddlewareInput(byte[] data)
    {
        if (data.Length == 0)
        {
            return;
        }

        // HCA cipher & decoder
        _ = CriHcaCipher.ComputeCrc16(data);
        Controlled(() =>
        {
            using var ms = new MemoryStream(data, writable: false);
            if (CriHcaInspector.TryInspect(ms, awbSubkey: 0x1234, out var header, out _) && header != null)
            {
                _ = CriHcaDecoder.CanDecode(header, data, out _);
                ms.Position = 0;
                _ = CriHcaDecoder.TryResolveMatchingKeyProfile(header, ms, 0x1234, SmokeKeyProfiles.CriwareHcaKeys, out _, out _, out _, out _);
                ms.Position = 0;
                using var wavOut = new MemoryStream();
                _ = CriHcaDecoder.DecodeToStream(
                    ms,
                    wavOut,
                    awbSubkey: 0x1234,
                    decryptionKey: header.IsEncrypted ? SmokeHcaKey : null,
                    maxDurationSeconds: MaxDecodedMiddlewareSeconds,
                    maxOutputBytes: MaxDecodedMiddlewareBytes);
            }
        });

        // CRI CPK & CRILAYLA
        if (CriLaylaDecompressor.IsCrilayla(data)
            && CriLaylaDecompressor.TryReadHeader(data, out _, out _, out long totalUncomp)
            && totalUncomp is >= 0 and <= 1024 * 1024)
        {
            Controlled(() => _ = CriLaylaDecompressor.Decompress(data));
        }

        if (CriwareCpkArchiveReader.IsCpkArchive(data))
        {
            Controlled(() =>
            {
                using var ms = new MemoryStream(data, writable: false);
                _ = CriwareCpkArchiveReader.Read(ms, SmokeMiddlewareLimits);
            });
        }

        // FMOD FSB5 / FEV (plain + XOR)
        if (FmodBankParser.HasFsb5Signature(data) || FmodBankParser.HasRiffFevSignature(data) || data.Length >= 60)
        {
            Controlled(() =>
            {
                var parsed = FmodBankParser.Parse(data, SmokeMiddlewareLimits, SmokeKeyProfiles, "smoke.bank");
                if (parsed.Subsounds.Count > 0)
                {
                    using var src = new MemoryStream(data, writable: false);
                    using var dst = new MemoryStream();
                    _ = FmodBankParser.DecodeSubsoundToStream(
                        src,
                        parsed.Subsounds[0],
                        dst,
                        fsbDecryptionKey: SmokeFmodXorKey,
                        cipherMode: FmodFsbCipherMode.Auto,
                        maxDurationSeconds: MaxDecodedMiddlewareSeconds);
                }
            });
        }

        // Wwise WEM + Opus + XMA2 (extractors + framing/bitstream validation + bounded PCM decoders)
        if (WwiseWemParser.HasRiffWaveSignature(data))
        {
            Controlled(() =>
            {
                var wem = WwiseWemParser.Parse(data);
                if (wem.IsValid && wem.DataLengthLong <= MaxDecodedMiddlewareBytes)
                {
                    using var src = new MemoryStream(data, writable: false);
                    using var dst = new MemoryStream();
                    _ = WwiseWemParser.DecodeToPcmWavStream(src, dst, wem, maxDurationSeconds: MaxDecodedMiddlewareSeconds);
                }
            });

            Controlled(() =>
            {
                var opusInfo = WwiseOpusExtractor.Inspect(data);
                if (opusInfo.IsValid && opusInfo.PacketDataLength is > 0 and <= MaxSmokedInputBytes)
                {
                    using var src = new MemoryStream(data, writable: false);
                    using var oggOut = new MemoryStream();
                    _ = WwiseOpusExtractor.RepackToOggOpusStream(src, oggOut, writeLoopComments: true);
                    src.Position = 0;
                    using var pcmOut = new MemoryStream();
                    _ = WwiseOpusPcmDecoder.DecodeToWavStream(
                        src,
                        pcmOut,
                        maxDurationSeconds: MaxDecodedMiddlewareSeconds,
                        maxOutputBytes: MaxDecodedMiddlewareBytes);
                }
            });

            Controlled(() =>
            {
                var xma2Info = WwiseXma2Extractor.Inspect(data);
                if (xma2Info.IsValid && xma2Info.DataLength is > 0 and <= MaxSmokedInputBytes)
                {
                    using var src = new MemoryStream(data, writable: false);
                    using var xmaOut = new MemoryStream();
                    _ = WwiseXma2Extractor.ExtractToRiffXma2Stream(src, xmaOut);
                    src.Position = 0;
                    _ = WwiseXma2PcmDecoder.HasDecodableFrameBitstream(src, xma2Info, out _);
                    src.Position = 0;
                    using var pcmOut = new MemoryStream();
                    _ = WwiseXma2PcmDecoder.DecodeToWavStream(
                        src,
                        pcmOut,
                        maxDurationSeconds: MaxDecodedMiddlewareSeconds,
                        maxOutputBytes: MaxDecodedMiddlewareBytes);
                }
            });
        }

        // Direct Opus packet framing & XMA2 bitstream validation on raw bytes
        _ = WwiseOpusPcmDecoder.ValidateOpusPacketFraming(data, out _, out _, out _);
        if (data.Length >= 4)
        {
            _ = WwiseXma2Extractor.ParsePacketHeader(data.AsSpan(0, 4), 0, 0L);
        }

        // CRI USM
        if (CriUsmParser.IsUsmHeader(data) || (data.Length >= 4 && data[0] == (byte)'@'))
        {
            Controlled(() =>
            {
                using var ms = new MemoryStream(data, writable: false);
                var doc = CriUsmParser.Inspect(ms, "smoke.usm", SmokeMiddlewareLimits);
                if (doc.Tracks.Count > 0)
                {
                    ms.Position = 0;
                    using var dst = new MemoryStream();
                    _ = CriUsmParser.DemuxTrackToStream(
                        ms,
                        "smoke.usm",
                        doc.Tracks[0].TrackId,
                        dst,
                        decryptionKey: SmokeUsmKey,
                        limits: SmokeMiddlewareLimits);
                }
            });
        }
    }

    private static void ExecuteArchiveSecurityInput(byte[] data, string scratchDir)
    {
        if (data.Length == 0)
        {
            return;
        }

        string sandboxRoot = Path.Combine(scratchDir, "sandbox");
        Directory.CreateDirectory(sandboxRoot);

        if (ArchiveContainerReader.HasZipMagic(data))
        {
            string tempZip = Path.Combine(scratchDir, "smoke.zip");
            File.WriteAllBytes(tempZip, data);

            Controlled(() =>
            {
                using var strict = ArchiveContainerReader.Open(tempZip, throwOnUnsafeEntry: true);
                int max = Math.Min(strict.Entries.Count, 8);
                for (int i = 0; i < max; i++)
                {
                    Assert.True(SafePathGuard.TryValidateRelativeEntryPath(strict.Entries[i].NormalizedPath.AsSpan(), out _));
                    Controlled(() =>
                    {
                        using var s = strict.OpenEntryStream(strict.Entries[i], maxUncompressedBytes: 2 * 1024 * 1024, maxCompressionRatio: 100.0);
                        Span<byte> buf = stackalloc byte[256];
                        _ = s.Read(buf);
                    });
                }
            });

            Controlled(() =>
            {
                using var fs = new FileStream(tempZip, FileMode.Open, FileAccess.Read, FileShare.Read);
                var idx = ZipStoredEntryIndex.TryCreate(fs);
                if (idx != null)
                {
                    Assert.False(idx.TryGetStoredData("../escape.bin", out _, out _));
                }
            });

            Controlled(() => _ = ModPatchPackage.InspectPackageSafety(tempZip, SmokeModLimits));
            Controlled(() => _ = ModPatchPackage.ReadManifest(tempZip, SmokeModLimits));
        }
        else
        {
            string text = Encoding.UTF8.GetString(data, 0, Math.Min(data.Length, 4096));
            foreach (string rawLine in text.Split('\n').Take(32))
            {
                string raw = rawLine.TrimEnd('\r');
                bool spanOk = SafePathGuard.TryValidateRelativeEntryPath(raw.AsSpan(), out _);
                bool normOk = SafePathGuard.TryNormalizeRelativeEntryPath(raw, out string norm, out _, out _);
                Assert.Equal(spanOk, normOk);

                if (normOk)
                {
                    Assert.True(SafePathGuard.TryResolveSafePath(sandboxRoot, raw, out string resolved, out _, out _));
                    Assert.True(SafePathValidator.IsPathWithinRoot(sandboxRoot, resolved, allowEqualToRoot: false));
                    Assert.False(norm.Contains('\\'));
                }
            }
        }
    }

    private static (ComputeShader Shader, SerializedFile File) CreateInMemoryComputeShader(
        string name,
        int[] unityVersion,
        SerializedFileFormatVersion formatVersion,
        byte[] payload,
        bool withTypeTree)
    {
        using var objMs = new MemoryStream();
        using (var bw = new BinaryWriter(objMs, Encoding.UTF8, leaveOpen: true))
        {
            byte[] nameBytes = Encoding.UTF8.GetBytes(name);
            bw.Write(nameBytes.Length);
            bw.Write(nameBytes);
            int pad = (4 - (nameBytes.Length & 3)) & 3;
            for (int i = 0; i < pad; i++) bw.Write((byte)0);
            bw.Write(payload);
        }
        byte[] objectBytes = objMs.ToArray();

        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.version = unityVersion;
        sf.unityVersion = string.Join(".", unityVersion);
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.header = new SerializedFileHeader { m_Version = formatVersion };
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.fileName = name + ".assets";
        sf.fullName = sf.fileName;
        sf.reader = new FileReader(sf.fileName, new MemoryStream(objectBytes, writable: false))
        {
            Endian = EndianType.LittleEndian
        };

        SerializedType? serializedType = null;
        if (withTypeTree)
        {
            serializedType = new SerializedType
            {
                classID = (int)ClassIDType.ComputeShader,
                m_Type = BuildMinimalComputeTypeTree()
            };
        }

        var objInfo = new ObjectInfo
        {
            m_PathID = 1001,
            byteStart = 0,
            byteSize = (uint)objectBytes.Length,
            classID = (int)ClassIDType.ComputeShader,
            serializedType = serializedType
        };
        sf.ObjectInfoDic[objInfo.m_PathID] = objInfo;

        var objectReader = new ObjectReader(sf.reader, sf, objInfo);
        var cs = new ComputeShader(objectReader);
        return (cs, sf);
    }

    private static TypeTree BuildMinimalComputeTypeTree()
    {
        var nodes = new List<TypeTreeNode>
        {
            new("ComputeShader", "Base", 0, false),
            new("string", "m_Name", 1, false),
            new("Array", "Array", 2, true),
            new("int", "size", 3, false),
            new("char", "data", 3, false),
            new("vector", "variants", 1, false),
            new("Array", "Array", 2, false),
            new("int", "size", 3, false),
            new("ComputeShaderVariant", "data", 3, false),
            new("int", "targetRenderer", 4, false),
            new("int", "targetLevel", 4, false),
            new("vector", "kernels", 4, false),
            new("Array", "Array", 5, false),
            new("int", "size", 6, false),
            new("ComputeShaderKernel", "data", 6, false),
            new("string", "name", 7, false),
            new("Array", "Array", 8, true),
            new("int", "size", 9, false),
            new("char", "data", 9, false),
            new("vector", "code", 7, false),
            new("Array", "Array", 8, true),
            new("int", "size", 9, false),
            new("UInt8", "data", 9, false)
        };
        return new TypeTree { m_Nodes = nodes };
    }

    private static void WriteCustomZip(
        string path,
        (string Name, byte[] Data, uint ExternalAttributes)[] entries,
        CompressionLevel level = CompressionLevel.Fastest)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false);
        foreach (var (name, data, extAttr) in entries)
        {
            var entry = zip.CreateEntry(name, level);
            if (extAttr != 0)
            {
                entry.ExternalAttributes = unchecked((int)extAttr);
            }
            using var s = entry.Open();
            s.Write(data, 0, data.Length);
        }
    }

    private static byte[] BuildForgedSizeDeflateZip(int actualBytes, uint declaredBytes)
    {
        byte[] raw;
        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var e = zip.CreateEntry("assets/bin/Data/forged.bin", CompressionLevel.SmallestSize);
                using var s = e.Open();
                s.Write(new byte[actualBytes], 0, actualBytes);
            }
            raw = ms.ToArray();
        }

        // Forge local file header (offset 22) and central directory header (uncompressed size at +24).
        if (raw.Length >= 30 && BinaryPrimitives.ReadUInt32LittleEndian(raw) == 0x04034B50u)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(22, 4), declaredBytes);
        }

        for (int i = 0; i + 46 <= raw.Length; i++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(i, 4)) == 0x02014B50u)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(i + 24, 4), declaredBytes);
            }
        }

        return raw;
    }

    [Fact]
    public void SerializedFile_ObjectByteStartOverflow_ThrowsInvalidDataException()
    {
        byte[] sfBytes = BuildFormat22SerializedFile(rawByteStart: long.MaxValue - 4, objectPayload: new byte[16], classId: 49);
        using var ms = new MemoryStream(sfBytes, writable: false);
        using var reader = new FileReader("overflow.assets", ms);
        reader.Position = 0;
        using var manager = new AssetsManager { LazyLoading = true };

        Assert.Throws<InvalidDataException>(() => new SerializedFile(reader, manager));
    }

    [Fact]
    public void ObjectReader_BoundedStreamAndSeekOverflow_DoNotThrowOverflowException()
    {
        byte[] sfBytes = BuildFormat22SerializedFile(rawByteStart: 0, objectPayload: new byte[16], classId: 49);
        using var ms = new MemoryStream(sfBytes, writable: false);
        using var reader = new FileReader("bounded.assets", ms);
        reader.Position = 0;
        using var manager = new AssetsManager { LazyLoading = true };
        var sf = new SerializedFile(reader, manager);

        var overflowingInfo = new ObjectInfo
        {
            m_PathID = 99,
            byteStart = long.MaxValue - 4,
            byteSize = 16,
            classID = 49
        };
        var overflowReader = new ObjectReader(sf.reader, sf, overflowingInfo);
        Assert.Throws<InvalidDataException>(() => overflowReader.CreateBoundedStream());
        Assert.Throws<InvalidDataException>(() => overflowReader.ReadIncremental(stackalloc byte[4]));

        var validReader = new ObjectReader(sf.reader, sf, sf.m_Objects[0]);
        using var bounded = validReader.CreateBoundedStream();
        Assert.Equal(4, bounded.Seek(4, SeekOrigin.Begin));
        Assert.Throws<IOException>(() => bounded.Seek(long.MaxValue, SeekOrigin.Current));
        Assert.Throws<IOException>(() => bounded.Seek(long.MaxValue, SeekOrigin.End));
        Assert.Throws<ArgumentOutOfRangeException>(() => bounded.Seek(long.MinValue, SeekOrigin.End));
    }

    [Fact]
    public void TypeTree_ZeroByteStructArray_ReusesSharedShapeAndEnforcesDumpBudget()
    {
        var tree = new TypeTree
        {
            m_Nodes =
            [
                new("Root", "Base", 0, false),
                new("vector", "m_Items", 1, false),
                new("Array", "Array", 2, false),
                new("int", "size", 3, false) { m_ByteSize = 4 },
                new("EmptyStruct", "data", 3, false) { m_ByteSize = 0 },
                new("EmptyChild", "a", 4, false) { m_ByteSize = 0 },
                new("EmptyChild", "b", 4, false) { m_ByteSize = 0 },
                new("int", "m_Tail", 1, false) { m_ByteSize = 4 }
            ]
        };
        var payload = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(0, 4), 1024);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(4, 4), 42);
        byte[] sfBytes = BuildFormat22SerializedFile(rawByteStart: 0, objectPayload: payload, classId: 114);
        using var ms = new MemoryStream(sfBytes, writable: false);
        using var reader = new FileReader("zerobyte.assets", ms);
        reader.Position = 0;
        using var manager = new AssetsManager { LazyLoading = true };
        var sf = new SerializedFile(reader, manager);
        var objReader = new ObjectReader(sf.reader, sf, sf.m_Objects[0]);

        var read = TypeTreeHelper.ReadType(tree, objReader);
        var list = Assert.IsType<List<object>>(read["m_Items"]);
        Assert.Equal(1024, list.Count);
        Assert.Same(list[0], list[1023]);
        Assert.Equal(42, read["m_Tail"]);
        Assert.True(Assert.IsType<OrderedDictionary>(list[0]).IsReadOnly);

        objReader.Reset();
        var typed = TypeTreeHelper.ReadTypeTyped(tree, objReader);
        Assert.Equal(2, typed.Count);
        Assert.True(typed["m_Items"].TryGetValue(out List<TypeTreeValue>? typedList));
        Assert.Equal(1024, typedList.Count);
        Assert.True(typedList[0].TryGetValue(out TypeTreeObject? frozenObj));
        Assert.True(frozenObj.IsReadOnly);
        Assert.Throws<NotSupportedException>(() => frozenObj["x"] = new TypeTreeValue(1));

        var nestedTree = new TypeTree
        {
            m_Nodes =
            [
                new("Root", "Base", 0, false),
                new("vector", "m_Outer", 1, false),
                new("Array", "Array", 2, false),
                new("int", "size", 3, false) { m_ByteSize = 4 },
                new("Outer", "data", 3, false) { m_ByteSize = -1 },
                new("vector", "m_Inner", 4, false),
                new("Array", "Array", 5, false),
                new("int", "size", 6, false) { m_ByteSize = 4 },
                new("EmptyStruct", "data", 6, false) { m_ByteSize = 0 }
            ]
        };
        var nestedPayload = new byte[4 + 1024 * 4];
        BinaryPrimitives.WriteInt32LittleEndian(nestedPayload.AsSpan(0, 4), 1024);
        for (int i = 0; i < 1024; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(nestedPayload.AsSpan(4 + i * 4, 4), 1024);
        }
        byte[] nestedSf = BuildFormat22SerializedFile(rawByteStart: 0, objectPayload: nestedPayload, classId: 114);
        using var nestedMs = new MemoryStream(nestedSf, writable: false);
        using var nestedReader = new FileReader("nested-zerobyte.assets", nestedMs);
        nestedReader.Position = 0;
        var sfNested = new SerializedFile(nestedReader, manager);
        var nestedObjReader = new ObjectReader(sfNested.reader, sfNested, sfNested.m_Objects[0]);
        Assert.Throws<InvalidDataException>(() => TypeTreeHelper.ReadTypeString(nestedTree, nestedObjReader));

        nestedObjReader.Reset();
        var nestedRead = TypeTreeHelper.ReadType(nestedTree, nestedObjReader);
        var nestedOuter = Assert.IsType<List<object>>(nestedRead["m_Outer"]);
        Assert.Equal(1024, nestedOuter.Count);
        var secondInner = Assert.IsType<OrderedDictionary>(nestedOuter[1])["m_Inner"];
        Assert.Equal(1024, Assert.IsType<TypeTreeZeroByteCollection>(secondInner).Count);

        nestedObjReader.Reset();
        var nestedTyped = TypeTreeHelper.ReadTypeTyped(nestedTree, nestedObjReader);
        Assert.True(nestedTyped["m_Outer"].TryGetValue(out List<TypeTreeValue>? typedOuter));
        Assert.True(typedOuter[1].TryGetValue(out TypeTreeObject? typedSecondObj));
        var typedSecondInner = typedSecondObj["m_Inner"];
        Assert.Equal(TypeTreeValueKind.ZeroByteCollection, typedSecondInner.Kind);
        Assert.True(typedSecondInner.TryGetValue(out TypeTreeZeroByteCollection? typedZeroCol));
        Assert.Equal(1024, typedZeroCol.Count);

        var mapTree = new TypeTree
        {
            m_Nodes =
            [
                new("Root", "Base", 0, false),
                new("map", "m_Map", 1, false),
                new("Array", "Array", 2, false),
                new("int", "size", 3, false) { m_ByteSize = 4 },
                new("pair", "data", 3, false) { m_ByteSize = 8 },
                new("int", "first", 4, false) { m_ByteSize = 4 },
                new("int", "second", 4, false) { m_ByteSize = 4 }
            ]
        };
        var mapPayload = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(mapPayload.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(mapPayload.AsSpan(4, 4), 7);
        BinaryPrimitives.WriteInt32LittleEndian(mapPayload.AsSpan(8, 4), 9);
        byte[] mapSf = BuildFormat22SerializedFile(rawByteStart: 0, objectPayload: mapPayload, classId: 114);
        using var mapMs = new MemoryStream(mapSf, writable: false);
        using var mapReader = new FileReader("map-dump.assets", mapMs);
        mapReader.Position = 0;
        var sfMap = new SerializedFile(mapReader, manager);
        var mapObjReader = new ObjectReader(sfMap.reader, sfMap, sfMap.m_Objects[0]);
        string mapDump = TypeTreeHelper.ReadTypeString(mapTree, mapObjReader);
        Assert.Contains("pair data\r\n", mapDump, StringComparison.Ordinal);
    }

    [Fact]
    public void BundleFile_TryBuildBlockOffsets_ReturnsFalseOnOffsetOverflow()
    {
        var blocks = new[]
        {
            new BundleFile.StorageBlock
            {
                compressedOffset = long.MaxValue - 2,
                compressedSize = 10,
                uncompressedSize = 10,
                flags = 0
            }
        };

        bool ok = BundleFile.TryBuildBlockOffsets(
            blocks,
            out _,
            out _,
            out _,
            out _,
            allowUncompressedBlocksOver2GiB: false,
            allowLazyLzmaBlocks: false);

        Assert.False(ok);
    }

    [Fact]
    public void Terrain_TypeTreeWithOrderedDictionaryInScaleOffset_DoesNotThrowInvalidCastException()
    {
        var payload = new byte[28];
        payload[12] = 1;
        var tree = new TypeTree
        {
            m_Nodes =
            [
                new("Terrain", "Base", 0, false),
                new("PPtr<GameObject>", "m_GameObject", 1, false),
                new("int", "m_FileID", 2, false) { m_ByteSize = 4 },
                new("SInt64", "m_PathID", 2, false) { m_ByteSize = 8 },
                new("UInt8", "m_Enabled", 1, true) { m_ByteSize = 1 },
                new("Vector4f", "m_LightmapTilingOffset", 1, false),
                new("NestedStruct", "x", 2, false) { m_ByteSize = 0 },
                new("float", "y", 2, false) { m_ByteSize = 4 },
                new("float", "z", 2, false) { m_ByteSize = 4 },
                new("float", "w", 2, false) { m_ByteSize = 4 }
            ]
        };

        byte[] sfBytes = BuildFormat22SerializedFile(rawByteStart: 0, objectPayload: payload, classId: (int)ClassIDType.Terrain);
        using var ms = new MemoryStream(sfBytes, writable: false);
        using var reader = new FileReader("terrain-dict.assets", ms);
        reader.Position = 0;
        using var manager = new AssetsManager { LazyLoading = true };
        var sf = new SerializedFile(reader, manager);
        sf.m_Types[0].m_Type = tree;
        var objectReader = new ObjectReader(sf.reader, sf, sf.m_Objects[0]);

        var terrain = new Terrain(objectReader);
        Assert.Equal(0f, terrain.m_LightmapTilingOffset.X);

        var dict = new OrderedDictionary { ["x"] = new OrderedDictionary() };
        Assert.False(TypeTreeHelper.TryExtractSingle(dict, "x", out _));
        Assert.False(TypeTreeHelper.TryExtractInt32(dict, "x", out _));
        Assert.False(TypeTreeHelper.TryExtractBoolean(dict, "x", out _));
    }

    [Fact]
    public void DxilContainerParser_UintWrapInPsv0AndRdef_ThrowsControlledOrSkips()
    {
        byte[] psvPayload = new byte[28];
        BinaryPrimitives.WriteUInt32LittleEndian(psvPayload.AsSpan(0, 4), 0xFFFFFFFDu);
        byte[] psvContainer = BuildDxilContainerWithExtraChunk("PSV0"u8, psvPayload);
        Assert.Throws<InvalidDataException>(() => DxilContainerParser.Parse(psvContainer));

        byte[] rdefPayload = new byte[80];
        BinaryPrimitives.WriteUInt32LittleEndian(rdefPayload.AsSpan(0, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(rdefPayload.AsSpan(4, 4), 32u);
        BinaryPrimitives.WriteUInt32LittleEndian(rdefPayload.AsSpan(36, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(rdefPayload.AsSpan(40, 4), 56u);
        BinaryPrimitives.WriteUInt32LittleEndian(rdefPayload.AsSpan(56 + 16, 4), 0xFFFFFFF0u);
        byte[] rdefContainer = BuildDxilContainerWithExtraChunk("RDEF"u8, rdefPayload);
        var parsed = DxilContainerParser.Parse(rdefContainer);
        Assert.NotNull(parsed.Rdef);
    }

    [Fact]
    public void DxilTranslator_MissingOperandsEmptyBlocksAndRowOverflow_ThrowInvalidDataException()
    {
        var voidModule = new LlvmModule();
        voidModule.Types.Add(new LlvmType { Kind = LlvmTypeKind.Void });
        voidModule.Types.Add(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = 32 });
        voidModule.Values.Add(new LlvmConstantInt { Id = 0, Kind = LlvmValueKind.ConstantInt, TypeId = 1, SignedValue = 4 });
        voidModule.Values.Add(new LlvmValue { Id = 1, Kind = LlvmValueKind.Function, TypeId = 0, Name = "dx.op.loadInput.f32" });

        var header = new DxilProgramHeader(DxilShaderKind.Vertex, 6, 0, 6, 1, 0, 16, 4);
        var container = new DxilContainer(header, [0x42, 0x43, 0xC0, 0xDE], [], [], [], null, null, null, 0, null);
        var baseReflection = new DxilReflectionInfo(
            DxilShaderKind.Vertex, DxbcShaderStage.Vertex, 6, 0, 1, 0, "main", 1, 1, 1, 0,
            [], [], [], [], [], [], []);

        var emptyBlocksFn = new LlvmFunction { Id = 2, Kind = LlvmValueKind.Function, TypeId = 0, Name = "main" };
        var emptyBlocksProgram = new DxilProgram(container, voidModule, emptyBlocksFn, baseReflection);
        Assert.Throws<InvalidDataException>(() => DxilToSpirVTranslator.Translate(emptyBlocksProgram, FullSm66Profile));

        var missingOpFn = new LlvmFunction { Id = 3, Kind = LlvmValueKind.Function, TypeId = 0, Name = "main" };
        missingOpFn.LocalValues.AddRange(voidModule.Values);
        var missingOpBlock = new LlvmBasicBlock { Index = 0 };
        missingOpBlock.Instructions.Add(new LlvmInstruction
        {
            Id = 2,
            Kind = LlvmValueKind.Instruction,
            InstKind = LlvmInstKind.Call,
            TypeId = 0,
            CalleeValueId = 1,
            OperandValueIds = [0]
        });
        missingOpFn.BasicBlocks.Add(missingOpBlock);
        var missingOpProgram = new DxilProgram(container, voidModule, missingOpFn, baseReflection);
        Assert.Throws<InvalidDataException>(() => DxilToSpirVTranslator.Translate(missingOpProgram, FullSm66Profile));

        var badBinOpFn = new LlvmFunction { Id = 4, Kind = LlvmValueKind.Function, TypeId = 0, Name = "main" };
        var badBinOpBlock = new LlvmBasicBlock { Index = 0 };
        badBinOpBlock.Instructions.Add(new LlvmInstruction
        {
            Id = 0,
            Kind = LlvmValueKind.Instruction,
            InstKind = LlvmInstKind.BinOp,
            TypeId = 1,
            SubOpcode = 0,
            OperandValueIds = []
        });
        badBinOpFn.BasicBlocks.Add(badBinOpBlock);
        var badBinOpProgram = new DxilProgram(container, voidModule, badBinOpFn, baseReflection);
        Assert.Throws<InvalidDataException>(() => DxilToSpirVTranslator.Translate(badBinOpProgram, FullSm66Profile));

        var badStoreFn = new LlvmFunction { Id = 6, Kind = LlvmValueKind.Function, TypeId = 0, Name = "main" };
        var badStoreBlock = new LlvmBasicBlock { Index = 0 };
        badStoreBlock.Instructions.Add(new LlvmInstruction
        {
            Id = 0,
            Kind = LlvmValueKind.Instruction,
            InstKind = LlvmInstKind.Store,
            TypeId = 0,
            OperandValueIds = [0]
        });
        badStoreFn.BasicBlocks.Add(badStoreBlock);
        var badStoreProgram = new DxilProgram(container, voidModule, badStoreFn, baseReflection);
        Assert.Throws<InvalidDataException>(() => DxilToSpirVTranslator.Translate(badStoreProgram, FullSm66Profile));

        var overflowSig = new DxilSignatureElement(
            0, "TEXCOORD", DxilComponentType.F32, DxilSemanticKind.Arbitrary, [0],
            DxilInterpolationMode.Linear, Rows: 2, Cols: 4, StartRow: int.MaxValue, StartCol: 0);
        var overflowRefl = baseReflection with { Inputs = [overflowSig] };
        var singleBlockFn = new LlvmFunction { Id = 5, Kind = LlvmValueKind.Function, TypeId = 0, Name = "main" };
        singleBlockFn.BasicBlocks.Add(new LlvmBasicBlock { Index = 0 });
        var overflowSigProgram = new DxilProgram(container, voidModule, singleBlockFn, overflowRefl);
        Assert.Throws<InvalidDataException>(() => DxilToSpirVTranslator.Translate(overflowSigProgram, FullSm66Profile));
    }

    private static byte[] BuildFormat22SerializedFile(long rawByteStart, byte[] objectPayload, int classId)
    {
        using var meta = new MemoryStream();
        using (var mw = new BinaryWriter(meta, Encoding.UTF8, leaveOpen: true))
        {
            mw.Write(Encoding.ASCII.GetBytes("2022.3.20f1\0"));
            mw.Write(19);
            mw.Write((byte)0);
            mw.Write(1);
            mw.Write(classId);
            mw.Write((byte)0);
            mw.Write((short)-1);
            if (classId == 114)
            {
                mw.Write(new byte[16]);
            }
            mw.Write(new byte[16]);
            mw.Write(1);
            while ((meta.Position & 3) != 0)
            {
                mw.Write((byte)0);
            }
            mw.Write(1L);
            mw.Write(rawByteStart);
            mw.Write((uint)objectPayload.Length);
            mw.Write(0);
            mw.Write(0);
            mw.Write(0);
            mw.Write(0);
            mw.Write((byte)0);
        }

        byte[] metaBytes = meta.ToArray();
        long dataOffset = 48L + metaBytes.Length;
        long totalFileSize = dataOffset + objectPayload.Length;
        byte[] result = new byte[totalFileSize];
        var span = result.AsSpan();
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(8, 4), 22u);
        span[16] = 0;
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(20, 4), (uint)metaBytes.Length);
        BinaryPrimitives.WriteInt64BigEndian(span.Slice(24, 8), totalFileSize);
        BinaryPrimitives.WriteInt64BigEndian(span.Slice(32, 8), dataOffset);
        BinaryPrimitives.WriteInt64BigEndian(span.Slice(40, 8), 0L);
        metaBytes.CopyTo(span.Slice(48));
        objectPayload.CopyTo(span.Slice((int)dataOffset));
        return result;
    }

    private static byte[] BuildDxilContainerWithExtraChunk(ReadOnlySpan<byte> extraFourCc, byte[] extraPayload)
    {
        byte[] dxilChunk = new byte[28];
        BinaryPrimitives.WriteUInt32LittleEndian(dxilChunk.AsSpan(0, 4), (1u << 16) | (6u << 4));
        BinaryPrimitives.WriteUInt32LittleEndian(dxilChunk.AsSpan(4, 4), 7u);
        BinaryPrimitives.WriteUInt32LittleEndian(dxilChunk.AsSpan(8, 4), 0x4C495844u);
        BinaryPrimitives.WriteUInt32LittleEndian(dxilChunk.AsSpan(12, 4), 0x0100u);
        BinaryPrimitives.WriteUInt32LittleEndian(dxilChunk.AsSpan(16, 4), 16u);
        BinaryPrimitives.WriteUInt32LittleEndian(dxilChunk.AsSpan(20, 4), 4u);
        BinaryPrimitives.WriteUInt32LittleEndian(dxilChunk.AsSpan(24, 4), 0xDEC04342u);

        int tableEnd = 32 + 2 * 4;
        int dxilOffset = tableEnd;
        int extraOffset = dxilOffset + 8 + dxilChunk.Length;
        int totalSize = extraOffset + 8 + extraPayload.Length;

        byte[] container = new byte[totalSize];
        var span = container.AsSpan();
        "DXBC"u8.CopyTo(span.Slice(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(24, 4), (uint)totalSize);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(28, 4), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(32, 4), (uint)dxilOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(36, 4), (uint)extraOffset);

        "DXIL"u8.CopyTo(span.Slice(dxilOffset, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(dxilOffset + 4, 4), (uint)dxilChunk.Length);
        dxilChunk.CopyTo(span.Slice(dxilOffset + 8));

        extraFourCc.CopyTo(span.Slice(extraOffset, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(extraOffset + 4, 4), (uint)extraPayload.Length);
        extraPayload.CopyTo(span.Slice(extraOffset + 8));
        return container;
    }

    private static bool TryCreateDirectorySymlink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static bool IsControlled(Exception ex)
    {
        return ex switch
        {
            InvalidDataException => true,
            EndOfStreamException => true,
            FormatException => true,
            NotSupportedException => true,
            CryptographicException => true,
            UnauthorizedAccessException => true,
            IOException => true,
            JsonException => true,
            ArgumentException ae when ae.GetType() == typeof(ArgumentException) => true,
            OverflowException oe => oe.TargetSite?.DeclaringType?.FullName is "AssetStudio.BinaryReaderExtensions" or "AssetStudio.EndianSpanReader"
                && oe.Message.StartsWith("Invalid array length", StringComparison.Ordinal),
            _ => false
        };
    }

    private static void Controlled(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (IsControlled(ex))
        {
        }
    }

    private static void AssertControlled(Exception ex, string context) =>
        Assert.True(IsControlled(ex), $"Uncontrolled exception for '{context}': {ex}");

    private static string FuzzingRoot() =>
        Path.Combine(SyntheticSerializedFile.LocateRepositoryRoot(), "tools", "AssetStudio.Fuzzing");

    private static byte[] Mutate(byte[] seed, XorShift rng, int protectedPrefix)
    {
        var b = new List<byte>(seed);
        int ops = 1 + rng.Next(4);
        for (int op = 0; op < ops && b.Count > 0; op++)
        {
            int lo = b.Count > protectedPrefix + 1 && rng.Next(10) < 8 ? protectedPrefix : 0;
            int pos = lo + rng.Next(Math.Max(1, b.Count - lo));
            switch (rng.Next(7))
            {
                case 0: b[pos] ^= (byte)(1 << rng.Next(8)); break;
                case 1: b[pos] = (byte)rng.Next(256); break;
                case 2:
                    if (pos + 4 <= b.Count)
                    {
                        int[] interesting = { -1, 0, 1, 0x7FFF_FFFF, int.MinValue, 0x4000_0000, 0xFFFF, 255 };
                        int v = interesting[rng.Next(interesting.Length)];
                        bool be = rng.Next(2) == 0;
                        for (int i = 0; i < 4; i++)
                        {
                            b[pos + i] = (byte)(be ? v >> (24 - 8 * i) : v >> (8 * i));
                        }
                    }
                    break;
                case 3: b.RemoveRange(pos, Math.Min(b.Count - pos, 1 + rng.Next(16))); break;
                case 4: b.InsertRange(pos, b.GetRange(pos, Math.Min(b.Count - pos, 1 + rng.Next(32)))); break;
                case 5: if (pos + 4 <= b.Count) b.Reverse(pos - pos % 4 < lo ? pos : pos - pos % 4, 4); break;
                default: b.RemoveRange(Math.Max(lo, pos), b.Count - Math.Max(lo, pos)); break;
            }
        }
        return b.ToArray();
    }

    private sealed class XorShift
    {
        private ulong _state;
        public XorShift(ulong seed) => _state = seed == 0 ? 0x9E3779B97F4A7C15UL : seed;
        public int Next(int max)
        {
            _state ^= _state << 13;
            _state ^= _state >> 7;
            _state ^= _state << 17;
            return max <= 1 ? 0 : (int)(_state % (ulong)max);
        }
    }
}
