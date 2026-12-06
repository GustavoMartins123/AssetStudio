#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AssetStudio.Editing;
using Texture2DDecoder;
using Xunit;

namespace AssetStudio.Tests;

public sealed class ExtractionSecurityAndLinuxPortabilityTests
{
    [Theory]
    [InlineData("../evil")]
    [InlineData("sub/../../evil")]
    [InlineData(@"..\evil")]
    [InlineData(@"sub\..\..\evil")]
    [InlineData("/etc/passwd")]
    [InlineData(@"\Windows\System32\drivers\etc\hosts")]
    [InlineData(@"C:\Windows\foo")]
    [InlineData("C:/Windows/foo")]
    [InlineData("C:relative.txt")]
    [InlineData(@"\\server\share\x")]
    [InlineData("//server/share/x")]
    [InlineData(@"\\?\C:\x")]
    [InlineData(@"\\.\pipe\x")]
    [InlineData("//?/C:/x")]
    [InlineData("//./NUL")]
    [InlineData("sub/file\0name.txt")]
    [InlineData("sub/ctrl\x01.txt")]
    [InlineData("sub/newline\n.txt")]
    [InlineData("CON")]
    [InlineData("CON.txt")]
    [InlineData("con.tar.gz")]
    [InlineData("NUL")]
    [InlineData("NUL.png")]
    [InlineData("PRN")]
    [InlineData("AUX.bin")]
    [InlineData("COM1")]
    [InlineData("com9.dat")]
    [InlineData("LPT1")]
    [InlineData("lpt9.log")]
    [InlineData("sub/NUL/nested.txt")]
    [InlineData("CON .txt")]
    [InlineData("sub/trailing_dot.")]
    [InlineData("sub//empty.txt")]
    [InlineData("sub/./dot.txt")]
    [InlineData("sub/dir/")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" leading/space.txt")]
    [InlineData("trailing/space.txt ")]
    [InlineData("sub/ bad_segment/file.txt")]
    [InlineData("sub/file:stream.txt")]
    [InlineData("sub/bad*char.txt")]
    [InlineData("sub/bad?char.txt")]
    [InlineData("sub/bad|char.txt")]
    [InlineData("sub/bad<char>.txt")]
    public void ResolveSafeOutputPath_RejectsTraversalRootedDeviceAndControlPaths(string unsafeRelativePath)
    {
        var temp = Directory.CreateTempSubdirectory("as-safepath-reject-");
        try
        {
            string rootDir = Path.Combine(temp.FullName, "root");
            Directory.CreateDirectory(rootDir);

            bool ok = SafePathValidator.TryResolveSafeOutputPath(rootDir, unsafeRelativePath, out string resolved, out string? error);
            Assert.False(ok, $"Expected unsafe path '{unsafeRelativePath}' to be rejected, but resolved to '{resolved}'.");
            Assert.NotNull(error);
            Assert.Equal(string.Empty, resolved);

            Assert.Throws<InvalidDataException>(() => SafePathValidator.ResolveSafeOutputPath(rootDir, unsafeRelativePath));
            Assert.Throws<InvalidDataException>(() => AssetExportHelper.WriteBytesExportUnderRoot(rootDir, unsafeRelativePath, "blocked"u8.ToArray()));
            Assert.Throws<InvalidDataException>(() => AssetExportHelper.WriteTextExportUnderRoot(rootDir, unsafeRelativePath, "blocked"));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void ResolveSafeOutputPath_RejectsNullPathAndSiblingPrefixTrap()
    {
        var temp = Directory.CreateTempSubdirectory("as-safepath-prefix-");
        try
        {
            string rootDir = Path.Combine(temp.FullName, "root");
            string siblingDir = Path.Combine(temp.FullName, "root2");
            Directory.CreateDirectory(rootDir);
            Directory.CreateDirectory(siblingDir);

            Assert.False(SafePathValidator.TryResolveSafeOutputPath(rootDir, null, out _, out _));
            Assert.Throws<InvalidDataException>(() => SafePathValidator.ResolveSafeOutputPath(rootDir, null));
            Assert.Throws<ArgumentException>(() => SafePathValidator.ResolveSafeOutputPath("   ", "valid.txt"));

            string siblingFile = Path.Combine(siblingDir, "escape.txt");
            Assert.False(SafePathValidator.IsPathWithinRoot(rootDir, siblingFile, allowEqualToRoot: false, caseSensitive: true));
            Assert.False(SafePathValidator.IsPathWithinRoot(rootDir, siblingFile, allowEqualToRoot: false, caseSensitive: false));
            Assert.False(SafePathValidator.TryValidateNoSymlinkEscape(rootDir, siblingFile, out _));
            Assert.Throws<InvalidDataException>(() => SafePathValidator.ValidateNoSymlinkEscape(rootDir, siblingFile));

            // Root directory itself is rejected as a file target unless allowEqualToRoot is explicitly true.
            Assert.False(SafePathValidator.IsPathWithinRoot(rootDir, rootDir, allowEqualToRoot: false));
            Assert.True(SafePathValidator.IsPathWithinRoot(rootDir, rootDir, allowEqualToRoot: true));

            // Valid relative paths resolve cleanly inside rootDir.
            string validFull = SafePathValidator.ResolveSafeOutputPath(rootDir, @"textures\nested/hero_01.png");
            Assert.True(SafePathValidator.IsPathWithinRoot(rootDir, validFull));
            Assert.Equal(Path.Combine(rootDir, "textures", "nested", "hero_01.png"), validFull);

            // Leading dot hidden files (not '.' or '..') remain permitted.
            string hiddenFull = SafePathValidator.ResolveSafeOutputPath(rootDir, ".metadata/config.json");
            Assert.True(SafePathValidator.IsPathWithinRoot(rootDir, hiddenFull));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void ValidateTargetWithinRoot_DeterministicMockedSymlinkScenarios_BlockEscapesLoopsAndFailures()
    {
        var temp = Directory.CreateTempSubdirectory("as-safepath-mock-links-");
        try
        {
            string root = Path.GetFullPath(Path.Combine(temp.FullName, "extract"));
            string sibling = Path.GetFullPath(Path.Combine(temp.FullName, "extract2"));
            string outside = Path.GetFullPath(Path.Combine(temp.FullName, "outside"));

            string dirEscapeLink = Path.Combine(root, "escape_dir");
            string fileEscapeLink = Path.Combine(root, "sub", "escape_file.txt");
            string siblingLink = Path.Combine(root, "sibling_dir");
            string chainHop1 = Path.Combine(root, "chain_a");
            string chainHop2 = Path.Combine(root, "chain_b");
            string loopA = Path.Combine(root, "loop_a");
            string loopB = Path.Combine(root, "loop_b");
            string selfLoop = Path.Combine(root, "self_loop");
            string brokenLink = Path.Combine(root, "broken_link");
            string safeAlias = Path.Combine(root, "safe_alias");
            string safeRealDir = Path.Combine(root, "real_sub");

            var linkMap = new Dictionary<string, SymlinkProbeResult>(SafePathValidator.PathComparer)
            {
                [dirEscapeLink] = new(Exists: true, IsLink: true, ResolvedTargetPath: outside),
                [fileEscapeLink] = new(Exists: true, IsLink: true, ResolvedTargetPath: Path.Combine(outside, "stolen.txt")),
                [siblingLink] = new(Exists: true, IsLink: true, ResolvedTargetPath: sibling),
                [chainHop1] = new(Exists: true, IsLink: true, ResolvedTargetPath: chainHop2),
                [chainHop2] = new(Exists: true, IsLink: true, ResolvedTargetPath: outside),
                [loopA] = new(Exists: true, IsLink: true, ResolvedTargetPath: loopB),
                [loopB] = new(Exists: true, IsLink: true, ResolvedTargetPath: loopA),
                [selfLoop] = new(Exists: true, IsLink: true, ResolvedTargetPath: selfLoop),
                [brokenLink] = new(Exists: true, IsLink: true, ResolvedTargetPath: null, ResolutionFailed: true, FailureReason: "Unresolvable link"),
                [safeAlias] = new(Exists: true, IsLink: true, ResolvedTargetPath: safeRealDir)
            };

            SymlinkProbeResult Probe(string path) =>
                linkMap.TryGetValue(path, out var result)
                    ? result
                    : new SymlinkProbeResult(Exists: true, IsLink: false, ResolvedTargetPath: null);

            // Directory symlink pointing outside root
            Assert.False(SafePathValidator.TryValidateTargetWithinRoot(root, Path.Combine(dirEscapeLink, "payload.bin"), out _, Probe));
            Assert.Throws<InvalidDataException>(() =>
                SafePathValidator.ValidateTargetWithinRoot(root, Path.Combine(dirEscapeLink, "payload.bin"), Probe));

            // File symlink pointing outside root
            Assert.False(SafePathValidator.TryValidateTargetWithinRoot(root, fileEscapeLink, out _, Probe));

            // Sibling prefix trap via symlink (extract -> extract2)
            Assert.False(SafePathValidator.TryValidateTargetWithinRoot(root, Path.Combine(siblingLink, "secret.bin"), out _, Probe));

            // Multi-hop symlink chain escaping root (chain_a -> chain_b -> outside)
            Assert.False(SafePathValidator.TryValidateTargetWithinRoot(root, Path.Combine(chainHop1, "data.bin"), out _, Probe));

            // Circular symlink loop and self-referential symlink
            Assert.False(SafePathValidator.TryValidateTargetWithinRoot(root, Path.Combine(loopA, "data.bin"), out _, Probe));
            Assert.False(SafePathValidator.TryValidateTargetWithinRoot(root, Path.Combine(selfLoop, "data.bin"), out _, Probe));

            // Broken / unresolvable link fails closed
            Assert.False(SafePathValidator.TryValidateTargetWithinRoot(root, Path.Combine(brokenLink, "data.bin"), out _, Probe));

            // In-root symlink staying strictly inside root is permitted
            Assert.True(SafePathValidator.TryValidateTargetWithinRoot(root, Path.Combine(safeAlias, "ok.bin"), out string? okError, Probe));
            Assert.Null(okError);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void ValidateTargetWithinRoot_IntermediateSymlinkEscapeChainsAndRootLinks_AreBlockedDeterministically()
    {
        var temp = Directory.CreateTempSubdirectory("as-safepath-interm-mock-");
        try
        {
            string root = Path.GetFullPath(Path.Combine(temp.FullName, "extract"));
            string outside = Path.GetFullPath(Path.Combine(temp.FullName, "outside"));

            string escapeDir = Path.Combine(root, "escape_dir");
            string innocentLink = Path.Combine(root, "innocent_link");
            string absInnocentLink = Path.Combine(root, "abs_innocent_link");
            string nestedParentLink = Path.Combine(root, "a", "b");
            string sneakyFileLink = Path.Combine(root, "sneaky.txt");
            string danglingLink = Path.Combine(root, "innocent_dangling");
            string trickyDotDotLink = Path.Combine(root, "tricky_dotdot");
            string selfRootLink = Path.Combine(root, "self_root");
            string safeNestedLink = Path.Combine(root, "safe_nested");
            string safeIntermediateLink = Path.Combine(root, "safe_mid");

            var linkMap = new Dictionary<string, SymlinkProbeResult>(SafePathValidator.PathComparer)
            {
                [escapeDir] = new(Exists: true, IsLink: true, ResolvedTargetPath: outside),
                [innocentLink] = new(Exists: true, IsLink: true, ResolvedTargetPath: "escape_dir/sub"),
                [absInnocentLink] = new(Exists: true, IsLink: true, ResolvedTargetPath: Path.Combine(root, "escape_dir", "sub")),
                [nestedParentLink] = new(Exists: true, IsLink: true, ResolvedTargetPath: "../escape_dir/sub"),
                [sneakyFileLink] = new(Exists: true, IsLink: true, ResolvedTargetPath: "escape_dir/sub/pwned.txt"),
                [danglingLink] = new(Exists: true, IsLink: true, ResolvedTargetPath: "escape_dir/nonexistent_sub"),
                [trickyDotDotLink] = new(Exists: true, IsLink: true, ResolvedTargetPath: "escape_dir/../inside.txt"),
                [selfRootLink] = new(Exists: true, IsLink: true, ResolvedTargetPath: "."),
                [safeNestedLink] = new(Exists: true, IsLink: true, ResolvedTargetPath: "safe_mid/sub"),
                [safeIntermediateLink] = new(Exists: true, IsLink: true, ResolvedTargetPath: "real_dir")
            };

            SymlinkProbeResult Probe(string path) =>
                linkMap.TryGetValue(path, out var result)
                    ? result
                    : new SymlinkProbeResult(Exists: true, IsLink: false, ResolvedTargetPath: null);

            // All intermediate-symlink bypass variants must be blocked
            Assert.False(SafePathValidator.TryValidateTargetWithinRoot(root, Path.Combine(innocentLink, "pwned.txt"), out _, Probe));
            Assert.False(SafePathValidator.TryValidateTargetWithinRoot(root, Path.Combine(absInnocentLink, "pwned.txt"), out _, Probe));
            Assert.False(SafePathValidator.TryValidateTargetWithinRoot(root, Path.Combine(nestedParentLink, "pwned.txt"), out _, Probe));
            Assert.False(SafePathValidator.TryValidateTargetWithinRoot(root, sneakyFileLink, out _, Probe));
            Assert.False(SafePathValidator.TryValidateTargetWithinRoot(root, Path.Combine(danglingLink, "pwned.txt"), out _, Probe));
            Assert.False(SafePathValidator.TryValidateTargetWithinRoot(root, trickyDotDotLink, out _, Probe));

            // Self-root symlink rejected when targeting root itself, permitted when targeting a child under it
            Assert.False(SafePathValidator.TryValidateTargetWithinRoot(root, selfRootLink, out _, Probe, allowEqualToRoot: false));
            Assert.True(SafePathValidator.TryValidateTargetWithinRoot(root, Path.Combine(selfRootLink, "ok.txt"), out _, Probe));

            // Multi-hop symlink chain that stays strictly inside root is permitted
            Assert.True(SafePathValidator.TryValidateTargetWithinRoot(root, Path.Combine(safeNestedLink, "ok.txt"), out string? okErr, Probe));
            Assert.Null(okErr);

            // Chained intermediate symlinks inside rootDirectory itself expand canonically
            string rootAlias = Path.GetFullPath(Path.Combine(temp.FullName, "root_alias"));
            string rootMid = Path.GetFullPath(Path.Combine(temp.FullName, "root_mid"));
            string realRootParent = Path.GetFullPath(Path.Combine(temp.FullName, "real_parent"));
            string realRoot = Path.Combine(realRootParent, "leaf");
            string escapeUnderRealRoot = Path.Combine(realRoot, "escape_dir");

            var rootChainMap = new Dictionary<string, SymlinkProbeResult>(SafePathValidator.PathComparer)
            {
                [rootAlias] = new(Exists: true, IsLink: true, ResolvedTargetPath: Path.Combine(rootMid, "leaf")),
                [rootMid] = new(Exists: true, IsLink: true, ResolvedTargetPath: realRootParent),
                [escapeUnderRealRoot] = new(Exists: true, IsLink: true, ResolvedTargetPath: outside)
            };

            SymlinkProbeResult RootChainProbe(string path) =>
                rootChainMap.TryGetValue(path, out var result)
                    ? result
                    : new SymlinkProbeResult(Exists: true, IsLink: false, ResolvedTargetPath: null);

            Assert.True(SafePathValidator.TryValidateTargetWithinRoot(rootAlias, Path.Combine(rootAlias, "safe.txt"), out _, RootChainProbe));
            Assert.False(SafePathValidator.TryValidateTargetWithinRoot(rootAlias, Path.Combine(rootAlias, "escape_dir", "pwned.txt"), out _, RootChainProbe));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void RealFilesystemIntermediateSymlinkBypass_AllVariantsAreBlockedOnHostOs()
    {
        var temp = Directory.CreateTempSubdirectory("as-real-interm-symlink-");
        var linksToCleanup = new List<string>();
        try
        {
            string rootDir = Path.Combine(temp.FullName, "extract_root");
            string outsideDir = Path.Combine(temp.FullName, "outside_secret");
            string outsideSub = Path.Combine(outsideDir, "sub");
            Directory.CreateDirectory(rootDir);
            Directory.CreateDirectory(outsideSub);
            Directory.CreateDirectory(Path.Combine(rootDir, "a"));
            Directory.CreateDirectory(Path.Combine(rootDir, "real_dir", "sub"));

            string escapeDir = Path.Combine(rootDir, "escape_dir");
            Assert.True(TryCreateDirectoryLinkOrJunction(escapeDir, outsideDir));
            linksToCleanup.Add(escapeDir);

            // Variant 1 (absolute/junction on Windows, relative symlink on Linux): innocent_link -> escape_dir/sub
            string innocentLink = Path.Combine(rootDir, "innocent_link");
            bool createdInnocent = TryCreateDirectorySymlink(innocentLink, Path.Combine("escape_dir", "sub"));
            if (!createdInnocent)
            {
                // Fallback to absolute NTFS junction targeting rootDir\escape_dir\sub on Windows without Developer Mode
                createdInnocent = TryCreateDirectoryLinkOrJunction(innocentLink, Path.Combine(rootDir, "escape_dir", "sub"));
            }
            Assert.True(createdInnocent, "Expected intermediate link creation to succeed.");
            linksToCleanup.Add(innocentLink);

            Assert.False(SafePathValidator.TryResolveSafeOutputPath(rootDir, "innocent_link/pwned.txt", out _, out _));
            Assert.Throws<InvalidDataException>(() =>
                AssetExportHelper.WriteTextExportUnderRoot(rootDir, "innocent_link/pwned.txt", "blocked"));
            Assert.False(File.Exists(Path.Combine(outsideSub, "pwned.txt")));

            // Variant 2: nested relative symlink a/b -> ../escape_dir/sub
            string nestedLink = Path.Combine(rootDir, "a", "b");
            if (TryCreateDirectorySymlink(nestedLink, Path.Combine("..", "escape_dir", "sub")))
            {
                linksToCleanup.Add(nestedLink);
                Assert.False(SafePathValidator.TryResolveSafeOutputPath(rootDir, "a/b/pwned.txt", out _, out _));
                Assert.Throws<InvalidDataException>(() =>
                    AssetExportHelper.WriteTextExportUnderRoot(rootDir, "a/b/pwned.txt", "blocked"));
                Assert.False(File.Exists(Path.Combine(outsideSub, "pwned.txt")));
            }
            else
            {
                Assert.False(OperatingSystem.IsLinux(), "Relative directory symlink creation must succeed on Linux.");
            }

            // Variant 3: file symlink sneaky.txt -> escape_dir/sub/pwned.txt
            string sneakyFile = Path.Combine(rootDir, "sneaky.txt");
            if (TryCreateFileSymlink(sneakyFile, Path.Combine("escape_dir", "sub", "pwned.txt")))
            {
                linksToCleanup.Add(sneakyFile);
                Assert.False(SafePathValidator.TryResolveSafeOutputPath(rootDir, "sneaky.txt", out _, out _));
                Assert.Throws<InvalidDataException>(() =>
                    AssetExportHelper.WriteTextExportUnderRoot(rootDir, "sneaky.txt", "blocked"));
                Assert.False(File.Exists(Path.Combine(outsideSub, "pwned.txt")));
            }
            else
            {
                Assert.False(OperatingSystem.IsLinux(), "Relative file symlink creation must succeed on Linux.");
            }

            // Variant 4: dangling symlink through intermediate escape_dir -> escape_dir/nonexistent_sub
            string danglingLink = Path.Combine(rootDir, "innocent_dangling");
            if (TryCreateDirectorySymlink(danglingLink, Path.Combine("escape_dir", "nonexistent_sub")))
            {
                linksToCleanup.Add(danglingLink);
                Assert.False(SafePathValidator.TryResolveSafeOutputPath(rootDir, "innocent_dangling/pwned.txt", out _, out _));
                Assert.Throws<InvalidDataException>(() =>
                    AssetExportHelper.WriteTextExportUnderRoot(rootDir, "innocent_dangling/pwned.txt", "blocked"));
                Assert.False(File.Exists(Path.Combine(outsideDir, "nonexistent_sub", "pwned.txt")));
            }
            else
            {
                Assert.False(OperatingSystem.IsLinux(), "Dangling relative directory symlink creation must succeed on Linux.");
            }

            // Variant 5: dotdot traversal after an escaping symlink segment (escape_dir/../inside.txt)
            string trickyDotDot = Path.Combine(rootDir, "tricky_dotdot.txt");
            if (TryCreateFileSymlink(trickyDotDot, Path.Combine("escape_dir", "..", "inside.txt")))
            {
                linksToCleanup.Add(trickyDotDot);
                Assert.False(SafePathValidator.TryResolveSafeOutputPath(rootDir, "tricky_dotdot.txt", out _, out _));
                Assert.Throws<InvalidDataException>(() =>
                    AssetExportHelper.WriteTextExportUnderRoot(rootDir, "tricky_dotdot.txt", "blocked"));
            }

            // Benign control: relative or junction link pointing strictly inside rootDir remains allowed
            string safeLink = Path.Combine(rootDir, "safe_link");
            bool createdSafe = TryCreateDirectorySymlink(safeLink, Path.Combine("real_dir", "sub"));
            if (!createdSafe)
            {
                createdSafe = TryCreateDirectoryLinkOrJunction(safeLink, Path.Combine(rootDir, "real_dir", "sub"));
            }
            if (createdSafe)
            {
                linksToCleanup.Add(safeLink);
                string written = AssetExportHelper.WriteTextExportUnderRoot(rootDir, "safe_link/ok.txt", "safe-in-root");
                Assert.Equal("safe-in-root", File.ReadAllText(written, Encoding.UTF8));
                Assert.Equal("safe-in-root", File.ReadAllText(Path.Combine(rootDir, "real_dir", "sub", "ok.txt"), Encoding.UTF8));
            }
        }
        finally
        {
            for (int i = linksToCleanup.Count - 1; i >= 0; i--)
            {
                TryDeleteLinkSafely(linksToCleanup[i]);
                TryDeleteDirectoryLinkSafely(linksToCleanup[i]);
            }
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void RealFilesystemSymlinkOrJunctionEscape_BlocksWritesOutsideExtractionRoot()
    {
        var temp = Directory.CreateTempSubdirectory("as-real-symlink-escape-");
        string? createdLinkDir = null;
        string? createdDanglingFileLink = null;
        try
        {
            string rootDir = Path.Combine(temp.FullName, "extract_root");
            string outsideDir = Path.Combine(temp.FullName, "outside_secret");
            Directory.CreateDirectory(rootDir);
            Directory.CreateDirectory(outsideDir);

            string linkDir = Path.Combine(rootDir, "linked_out");
            bool linkCreated = TryCreateDirectoryLinkOrJunction(linkDir, outsideDir);
            Assert.True(linkCreated, "Expected OS directory symlink or Windows NTFS junction creation to succeed.");
            createdLinkDir = linkDir;

            string escapedTarget = Path.Combine(linkDir, "pwned.txt");
            Assert.False(SafePathValidator.TryValidateNoSymlinkEscape(rootDir, escapedTarget, out string? error));
            Assert.NotNull(error);
            Assert.Throws<InvalidDataException>(() => SafePathValidator.ResolveSafeOutputPath(rootDir, "linked_out/pwned.txt"));
            Assert.Throws<InvalidDataException>(() =>
                AssetExportHelper.WriteBytesExportUnderRoot(rootDir, "linked_out/pwned.txt", "should-never-write"u8.ToArray()));
            Assert.Throws<InvalidDataException>(() =>
                AssetExportHelper.WriteTextExportUnderRoot(rootDir, "linked_out/pwned.txt", "should-never-write"));
            Assert.False(File.Exists(Path.Combine(outsideDir, "pwned.txt")));

            // Benign nested write inside rootDir succeeds cleanly.
            string written = AssetExportHelper.WriteTextExportUnderRoot(rootDir, "safe/sub/ok.txt", "safe-content");
            Assert.Equal("safe-content", File.ReadAllText(written, Encoding.UTF8));

            // On Linux (and Windows with symlink privileges), also test dangling file symlink & in-root symlink.
            string danglingLinkPath = Path.Combine(rootDir, "dangling_escape.txt");
            string outsideNonExistent = Path.Combine(outsideDir, "never_created.txt");
            if (TryCreateFileSymlink(danglingLinkPath, outsideNonExistent))
            {
                createdDanglingFileLink = danglingLinkPath;
                Assert.Throws<InvalidDataException>(() => SafePathValidator.ResolveSafeOutputPath(rootDir, "dangling_escape.txt"));
                Assert.Throws<InvalidDataException>(() =>
                    AssetExportHelper.WriteBytesExportUnderRoot(rootDir, "dangling_escape.txt", "blocked"u8.ToArray()));
                Assert.Throws<InvalidDataException>(() =>
                    AssetExportHelper.WriteBytesExport(danglingLinkPath, "blocked"u8.ToArray()));
                Assert.False(File.Exists(outsideNonExistent));
            }
        }
        finally
        {
            TryDeleteLinkSafely(createdDanglingFileLink);
            TryDeleteDirectoryLinkSafely(createdLinkDir);
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void ModPatchPackageAndManager_RejectMaliciousArchiveEntriesAndSymlinkEscapes()
    {
        var temp = Directory.CreateTempSubdirectory("as-modpatch-sec-");
        string? targetLinkDir = null;
        string? unpackedLinkDir = null;
        try
        {
            string gameRoot = Path.Combine(temp.FullName, "Game");
            string outsideDir = Path.Combine(temp.FullName, "Outside");
            string backupRoot = Path.Combine(temp.FullName, "Backups");
            Directory.CreateDirectory(gameRoot);
            Directory.CreateDirectory(outsideDir);

            byte[] payload = "malicious-test-payload"u8.ToArray();
            string payloadSha = Convert.ToHexStringLower(SHA256.HashData(payload));

            // 1. Archive containing reserved Windows device name entry is rejected.
            string deviceNameZip = Path.Combine(temp.FullName, "device_name.asmod");
            WriteRawZip(deviceNameZip, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = BuildSingleEntryManifestJson("dev.mod", "Data/CON.txt", payloadSha, payload.Length),
                ["files/Data/CON.txt"] = payload
            });
            Assert.Throws<InvalidDataException>(() => ModPatchPackage.ReadManifest(deviceNameZip));
            Assert.Throws<InvalidDataException>(() => ModPatchManager.Apply(deviceNameZip, gameRoot, backupRoot));

            // 2. Archive containing unsafe directory entry ("../escape/") alongside an otherwise valid entry is rejected.
            string badDirEntryZip = Path.Combine(temp.FullName, "bad_dir_entry.asmod");
            WriteRawZip(badDirEntryZip, new Dictionary<string, byte[]>
            {
                ["../escape/"] = Array.Empty<byte>(),
                [ModPatchPackage.ManifestFileName] = BuildSingleEntryManifestJson("dir.mod", "Data/valid.bin", payloadSha, payload.Length),
                ["files/Data/valid.bin"] = payload
            });
            Assert.Throws<InvalidDataException>(() => ModPatchPackage.ReadManifest(badDirEntryZip));

            // 3. Archive containing backslash traversal payload entry is rejected.
            string backslashZip = Path.Combine(temp.FullName, "backslash_escape.asmod");
            WriteRawZip(backslashZip, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = BuildSingleEntryManifestJson("bs.mod", @"Data\..\..\evil.bin", payloadSha, payload.Length),
                [@"files/Data\..\..\evil.bin"] = payload
            });
            Assert.Throws<InvalidDataException>(() => ModPatchPackage.ReadManifest(backslashZip));

            // 4. Target directory containing a directory symlink/junction pointing outside gameRoot blocks Apply!
            string stagedFile = Path.Combine(temp.FullName, "staged.bin");
            File.WriteAllBytes(stagedFile, payload);
            string validPkg = Path.Combine(temp.FullName, "valid_pkg.asmod");
            ModPatchPackage.CreatePackage(
                gameRoot,
                new[] { new ModPatchStagedFile("Injected/payload.bin", stagedFile) },
                new ModPatchMetadata("safe.pkg", "Safe Pkg", "1.0.0"),
                validPkg,
                asZipArchive: true);

            string injectedLink = Path.Combine(gameRoot, "Injected");
            Assert.True(TryCreateDirectoryLinkOrJunction(injectedLink, outsideDir));
            targetLinkDir = injectedLink;

            ModCompatibilityReport report = ModPatchManager.ValidateCompatibility(validPkg, gameRoot);
            Assert.False(report.IsCompatible);
            Assert.Equal(ModFileCompatibilityState.InvalidPath, Assert.Single(report.FileStatuses).Status);
            Assert.Throws<InvalidDataException>(() => ModPatchManager.Apply(validPkg, gameRoot, backupRoot));
            Assert.False(File.Exists(Path.Combine(outsideDir, "payload.bin")));

            // 5. Unpacked patch directory whose files/ subdirectory links outside the package directory is rejected!
            string outsidePayloadFile = Path.Combine(outsideDir, "secret.bin");
            File.WriteAllBytes(outsidePayloadFile, payload);

            string maliciousUnpacked = Path.Combine(temp.FullName, "malicious_unpacked");
            Directory.CreateDirectory(maliciousUnpacked);
            File.WriteAllBytes(
                Path.Combine(maliciousUnpacked, ModPatchPackage.ManifestFileName),
                BuildSingleEntryManifestJson("link.pkg", "secret.bin", payloadSha, payload.Length));

            string filesLink = Path.Combine(maliciousUnpacked, ModPatchPackage.FilesDirectoryName);
            Assert.True(TryCreateDirectoryLinkOrJunction(filesLink, outsideDir));
            unpackedLinkDir = filesLink;

            Assert.Throws<InvalidDataException>(() => ModPatchPackage.ReadManifest(maliciousUnpacked));
        }
        finally
        {
            TryDeleteDirectoryLinkSafely(targetLinkDir);
            TryDeleteDirectoryLinkSafely(unpackedLinkDir);
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void CaseSensitivityHandling_PreservesDistinctCaseWhenSensitiveAndResolvesCollisionsDeterministicallyWhenInsensitive()
    {
        var temp = Directory.CreateTempSubdirectory("as-case-handling-");
        try
        {
            string root = Path.Combine(temp.FullName, "out");
            Directory.CreateDirectory(root);

            Assert.Equal(!OperatingSystem.IsWindows(), SafePathValidator.IsCaseSensitiveHost);
            Assert.Equal(
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal,
                SafePathValidator.PathComparison);

            // Case-sensitive mode (Linux semantics): distinct casings stay distinct without suffix mangling.
            var sensitiveSet = SafePathValidator.CreateReservedPathSet(caseSensitive: true);
            string s1 = AssetExportHelper.ReserveSafeExportPath(root, "Textures/Hero.png", sensitiveSet, caseSensitive: true);
            string s2 = AssetExportHelper.ReserveSafeExportPath(root, "Textures/hero.png", sensitiveSet, caseSensitive: true);
            string s3 = AssetExportHelper.ReserveSafeExportPath(root, "Textures/HERO.png", sensitiveSet, caseSensitive: true);

            Assert.Equal(Path.Combine(root, "Textures", "Hero.png"), s1);
            Assert.Equal(Path.Combine(root, "Textures", "hero.png"), s2);
            Assert.Equal(Path.Combine(root, "Textures", "HERO.png"), s3);

            // Exact duplicate even in case-sensitive mode gets deterministic suffix.
            string s4 = AssetExportHelper.ReserveSafeExportPath(root, "Textures/Hero.png", sensitiveSet, caseSensitive: true);
            Assert.Equal(Path.Combine(root, "Textures", "Hero_2.png"), s4);

            // Case-insensitive mode (Windows semantics): casing collisions get deterministic numeric suffixes.
            var insensitiveSet = SafePathValidator.CreateReservedPathSet(caseSensitive: false);
            string i1 = AssetExportHelper.ReserveSafeExportPath(root, "Textures/Hero.png", insensitiveSet, caseSensitive: false);
            string i2 = AssetExportHelper.ReserveSafeExportPath(root, "Textures/hero.png", insensitiveSet, caseSensitive: false);
            string i3 = AssetExportHelper.ReserveSafeExportPath(root, "Textures/HERO.png", insensitiveSet, caseSensitive: false);

            Assert.Equal(Path.Combine(root, "Textures", "Hero.png"), i1);
            Assert.Equal(Path.Combine(root, "Textures", "hero_2.png"), i2);
            Assert.Equal(Path.Combine(root, "Textures", "HERO_3.png"), i3);

            // On Linux host filesystem (ext4/tmpfs under /tmp), verify real distinct-case files coexist cleanly.
            if (OperatingSystem.IsLinux())
            {
                string upperPath = AssetExportHelper.WriteTextExportUnderRoot(root, "CaseCheck/Texture.txt", "upper-payload");
                string lowerPath = AssetExportHelper.WriteTextExportUnderRoot(root, "CaseCheck/texture.txt", "lower-payload");
                Assert.NotEqual(upperPath, lowerPath);
                Assert.Equal("upper-payload", File.ReadAllText(upperPath, Encoding.UTF8));
                Assert.Equal("lower-payload", File.ReadAllText(lowerPath, Encoding.UTF8));
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void TextureDecoder_AllDecodeEntryPoints_RejectInvalidDimensionsAndUndersizedBuffersWithoutCrash()
    {
        Assert.True(IsNativeDecoderAvailable(), "Expected native Texture2DDecoderNative library to be available for current OS/architecture.");

        var block4x4Codecs = new (string Name, int BytesPerBlock, Func<byte[], int, int, byte[], bool> ArrayDecode, SpanDecodeDelegate SpanDecode)[]
        {
            ("DXT1", 8, TextureDecoder.DecodeDXT1, (d, w, h, o) => TextureDecoder.DecodeDXT1(d, w, h, o)),
            ("DXT3", 16, TextureDecoder.DecodeDXT3, (d, w, h, o) => TextureDecoder.DecodeDXT3(d, w, h, o)),
            ("DXT5", 16, TextureDecoder.DecodeDXT5, (d, w, h, o) => TextureDecoder.DecodeDXT5(d, w, h, o)),
            ("ETC1", 8, TextureDecoder.DecodeETC1, (d, w, h, o) => TextureDecoder.DecodeETC1(d, w, h, o)),
            ("ETC2", 8, TextureDecoder.DecodeETC2, (d, w, h, o) => TextureDecoder.DecodeETC2(d, w, h, o)),
            ("ETC2A1", 8, TextureDecoder.DecodeETC2A1, (d, w, h, o) => TextureDecoder.DecodeETC2A1(d, w, h, o)),
            ("ETC2A8", 16, TextureDecoder.DecodeETC2A8, (d, w, h, o) => TextureDecoder.DecodeETC2A8(d, w, h, o)),
            ("EACR", 8, TextureDecoder.DecodeEACR, (d, w, h, o) => TextureDecoder.DecodeEACR(d, w, h, o)),
            ("EACRSigned", 8, TextureDecoder.DecodeEACRSigned, (d, w, h, o) => TextureDecoder.DecodeEACRSigned(d, w, h, o)),
            ("EACRG", 16, TextureDecoder.DecodeEACRG, (d, w, h, o) => TextureDecoder.DecodeEACRG(d, w, h, o)),
            ("EACRGSigned", 16, TextureDecoder.DecodeEACRGSigned, (d, w, h, o) => TextureDecoder.DecodeEACRGSigned(d, w, h, o)),
            ("BC4", 8, TextureDecoder.DecodeBC4, (d, w, h, o) => TextureDecoder.DecodeBC4(d, w, h, o)),
            ("BC5", 16, TextureDecoder.DecodeBC5, (d, w, h, o) => TextureDecoder.DecodeBC5(d, w, h, o)),
            ("BC6", 16, TextureDecoder.DecodeBC6, (d, w, h, o) => TextureDecoder.DecodeBC6(d, w, h, o)),
            ("BC7", 16, TextureDecoder.DecodeBC7, (d, w, h, o) => TextureDecoder.DecodeBC7(d, w, h, o)),
            ("ATCRGB4", 8, TextureDecoder.DecodeATCRGB4, (d, w, h, o) => TextureDecoder.DecodeATCRGB4(d, w, h, o)),
            ("ATCRGBA8", 16, TextureDecoder.DecodeATCRGBA8, (d, w, h, o) => TextureDecoder.DecodeATCRGBA8(d, w, h, o))
        };

        var validOut4x4 = new byte[4 * 4 * 4];
        var undersizedOut4x4 = new byte[4 * 4 * 4 - 1];
        var oneByte = new byte[1];
        var largeScratch = new byte[1024];

        (int W, int H)[] invalidDimensions =
        {
            (0, 4),
            (4, 0),
            (0, 0),
            (-1, 4),
            (4, -4),
            (int.MinValue, 4),
            (4, int.MinValue),
            (TextureDecoder.MaxDimension + 1, 1),
            (1, TextureDecoder.MaxDimension + 1),
            (TextureDecoder.MaxDimension, TextureDecoder.MaxDimension),
            (32768, 32768),
            (int.MaxValue, 1),
            (1, int.MaxValue),
            (int.MaxValue, int.MaxValue)
        };

        foreach (var (name, bytesPerBlock, arrayDecode, spanDecode) in block4x4Codecs)
        {
            var validInput = new byte[bytesPerBlock];
            var undersizedInput = new byte[bytesPerBlock - 1];

            // Null arrays
            Assert.False(arrayDecode(null!, 4, 4, validOut4x4), $"{name}: null data must return false");
            Assert.False(arrayDecode(validInput, 4, 4, null!), $"{name}: null output must return false");

            // Invalid / overflow / excessive dimensions
            foreach (var (w, h) in invalidDimensions)
            {
                Assert.False(arrayDecode(largeScratch, w, h, largeScratch), $"{name}: ({w}x{h}) array must return false");
                Assert.False(spanDecode(largeScratch, w, h, largeScratch), $"{name}: ({w}x{h}) span must return false");
            }

            // Empty, 1-byte, and exact-minus-1 input buffers
            Assert.False(arrayDecode(Array.Empty<byte>(), 4, 4, validOut4x4), $"{name}: empty input must return false");
            Assert.False(arrayDecode(oneByte, 4, 4, validOut4x4), $"{name}: 1-byte input must return false");
            Assert.False(arrayDecode(undersizedInput, 4, 4, validOut4x4), $"{name}: undersized input must return false");
            Assert.False(spanDecode(undersizedInput, 4, 4, validOut4x4), $"{name}: undersized span input must return false");

            // Empty, 1-byte, and exact-minus-1 output buffers
            Assert.False(arrayDecode(validInput, 4, 4, Array.Empty<byte>()), $"{name}: empty output must return false");
            Assert.False(arrayDecode(validInput, 4, 4, oneByte), $"{name}: 1-byte output must return false");
            Assert.False(arrayDecode(validInput, 4, 4, undersizedOut4x4), $"{name}: undersized output must return false");
            Assert.False(spanDecode(validInput, 4, 4, undersizedOut4x4), $"{name}: undersized span output must return false");

            // Exact minimum valid 4x4 decode succeeds cleanly
            Assert.True(arrayDecode(validInput, 4, 4, validOut4x4), $"{name}: exact valid 4x4 array decode should succeed");
            Assert.True(spanDecode(validInput, 4, 4, validOut4x4), $"{name}: exact valid 4x4 span decode should succeed");
        }

        // PVRTC 2bpp and 4bpp boundary checks
        foreach (bool is2bpp in new[] { false, true })
        {
            int validWidth = is2bpp ? 8 : 4;
            int validHeight = 4;
            var pvrtcIn = new byte[8];
            var pvrtcShortIn = new byte[7];
            var pvrtcOut = new byte[validWidth * validHeight * 4];
            var pvrtcShortOut = new byte[validWidth * validHeight * 4 - 1];

            Assert.False(TextureDecoder.DecodePVRTC(null!, validWidth, validHeight, pvrtcOut, is2bpp));
            Assert.False(TextureDecoder.DecodePVRTC(pvrtcIn, validWidth, validHeight, null!, is2bpp));
            Assert.False(TextureDecoder.DecodePVRTC(pvrtcShortIn, validWidth, validHeight, pvrtcOut, is2bpp));
            Assert.False(TextureDecoder.DecodePVRTC(pvrtcIn, validWidth, validHeight, pvrtcShortOut, is2bpp));
            Assert.False(TextureDecoder.DecodePVRTC(oneByte, validWidth, validHeight, pvrtcOut, is2bpp));
            // Non-power-of-two block count (12x12 -> 3x3 blocks in 4bpp, 2x3 blocks in 2bpp) must return false cleanly
            Assert.False(TextureDecoder.DecodePVRTC(largeScratch, 12, 12, largeScratch, is2bpp));

            foreach (var (w, h) in invalidDimensions)
            {
                Assert.False(TextureDecoder.DecodePVRTC(largeScratch, w, h, largeScratch, is2bpp));
                Assert.False(TextureDecoder.DecodePVRTC((ReadOnlySpan<byte>)largeScratch, w, h, largeScratch, is2bpp));
            }

            Assert.True(TextureDecoder.DecodePVRTC(pvrtcIn, validWidth, validHeight, pvrtcOut, is2bpp));
            Assert.True(TextureDecoder.DecodePVRTC((ReadOnlySpan<byte>)pvrtcIn, validWidth, validHeight, pvrtcOut, is2bpp));
        }

        // ASTC boundary checks (block dimensions + non-aligned image sizes + overflow dims)
        var astc1Block = new byte[16];
        var astcOut4x4 = new byte[4 * 4 * 4];
        Assert.False(TextureDecoder.DecodeASTC(null!, 4, 4, 4, 4, astcOut4x4));
        Assert.False(TextureDecoder.DecodeASTC(astc1Block, 4, 4, 4, 4, null!));
        Assert.False(TextureDecoder.DecodeASTC(new byte[15], 4, 4, 4, 4, astcOut4x4));
        Assert.False(TextureDecoder.DecodeASTC(astc1Block, 4, 4, 4, 4, undersizedOut4x4));
        Assert.False(TextureDecoder.DecodeASTC(oneByte, 4, 4, 4, 4, astcOut4x4));
        Assert.False(TextureDecoder.DecodeASTC(astc1Block, 4, 4, 1, 4, astcOut4x4));
        Assert.False(TextureDecoder.DecodeASTC(astc1Block, 4, 4, 4, 1, astcOut4x4));
        Assert.False(TextureDecoder.DecodeASTC(astc1Block, 4, 4, 13, 4, astcOut4x4));
        Assert.False(TextureDecoder.DecodeASTC(astc1Block, 4, 4, 4, 13, astcOut4x4));
        Assert.False(TextureDecoder.DecodeASTC(astc1Block, 4, 4, 0, 4, astcOut4x4));
        Assert.False(TextureDecoder.DecodeASTC(astc1Block, 4, 4, -4, 4, astcOut4x4));
        Assert.False(TextureDecoder.DecodeASTC(astc1Block, 4, 4, int.MaxValue, 4, astcOut4x4));

        // 5x7 image with 4x4 ASTC blocks requires ceil(5/4)*ceil(7/4) = 2*2 = 4 blocks = 64 bytes input and 140 bytes output
        Assert.False(TextureDecoder.DecodeASTC(new byte[63], 5, 7, 4, 4, new byte[5 * 7 * 4]));
        Assert.False(TextureDecoder.DecodeASTC(new byte[64], 5, 7, 4, 4, new byte[5 * 7 * 4 - 1]));
        Assert.True(TextureDecoder.DecodeASTC(new byte[64], 5, 7, 4, 4, new byte[5 * 7 * 4]));

        foreach (var (w, h) in invalidDimensions)
        {
            Assert.False(TextureDecoder.DecodeASTC(largeScratch, w, h, 4, 4, largeScratch));
            Assert.False(TextureDecoder.DecodeASTC((ReadOnlySpan<byte>)largeScratch, w, h, 4, 4, largeScratch));
        }

        // Crunch and UnityCrunch boundary checks
        Assert.Null(TextureDecoder.UnpackCrunch((byte[]?)null));
        Assert.Null(TextureDecoder.UnpackCrunch(Array.Empty<byte>()));
        Assert.Null(TextureDecoder.UnpackCrunch(oneByte));
        Assert.Null(TextureDecoder.UnpackCrunch(new byte[TextureDecoder.MinCrunchHeaderSize - 1]));
        Assert.Null(TextureDecoder.UnpackCrunch(new byte[TextureDecoder.MinCrunchHeaderSize]));
        Assert.Null(TextureDecoder.UnpackCrunchMip((byte[]?)null, 0));
        Assert.Null(TextureDecoder.UnpackCrunchMip(new byte[TextureDecoder.MinCrunchHeaderSize - 1], 0));
        Assert.Null(TextureDecoder.UnpackCrunchMip(new byte[128], TextureDecoder.MaxCrunchMipLevels));
        Assert.Null(TextureDecoder.UnpackCrunchMip(new byte[128], uint.MaxValue));

        Assert.Null(TextureDecoder.UnpackUnityCrunch((byte[]?)null));
        Assert.Null(TextureDecoder.UnpackUnityCrunch(Array.Empty<byte>()));
        Assert.Null(TextureDecoder.UnpackUnityCrunch(oneByte));
        Assert.Null(TextureDecoder.UnpackUnityCrunch(new byte[TextureDecoder.MinCrunchHeaderSize - 1]));
        Assert.Null(TextureDecoder.UnpackUnityCrunch(new byte[TextureDecoder.MinCrunchHeaderSize]));
    }

    private delegate bool SpanDecodeDelegate(ReadOnlySpan<byte> data, int width, int height, Span<byte> image);

    private static bool IsNativeDecoderAvailable()
    {
        string baseDir = AppContext.BaseDirectory;
        string archDir = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        string fileName = OperatingSystem.IsWindows()
            ? "Texture2DDecoderNative.dll"
            : OperatingSystem.IsLinux()
                ? "libTexture2DDecoderNative.so"
                : "libTexture2DDecoderNative.dylib";

        return File.Exists(Path.Combine(baseDir, archDir, fileName));
    }

    private static bool TryCreateDirectoryLinkOrJunction(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }
        }

        // Fallback on Windows without Developer Mode / admin rights: NTFS directory junction (unprivileged).
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        if (proc == null)
        {
            return false;
        }

        proc.WaitForExit(10000);
        return proc.ExitCode == 0 && Directory.Exists(linkPath);
    }

    private static bool TryCreateDirectorySymlink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private static bool TryCreateFileSymlink(string linkPath, string targetPath)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private static void TryDeleteDirectoryLinkSafely(string? linkDir)
    {
        if (string.IsNullOrEmpty(linkDir))
        {
            return;
        }

        try
        {
            if (Directory.Exists(linkDir) || new DirectoryInfo(linkDir).LinkTarget != null)
            {
                Directory.Delete(linkDir, recursive: false);
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteLinkSafely(string? linkPath)
    {
        if (string.IsNullOrEmpty(linkPath))
        {
            return;
        }

        try
        {
            if (File.Exists(linkPath) || new FileInfo(linkPath).LinkTarget != null)
            {
                File.Delete(linkPath);
            }
        }
        catch
        {
        }
    }

    private static byte[] BuildSingleEntryManifestJson(string modId, string relativePath, string patchedSha, long patchedSize)
    {
        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = modId,
            name = "Security Test Mod",
            version = "1.0.0",
            createdUtc = DateTimeOffset.UtcNow,
            entries = new[]
            {
                new
                {
                    relativePath,
                    operation = "Add",
                    patchedSha256 = patchedSha,
                    patchedSize
                }
            }
        }));
    }

    private static void WriteRawZip(string zipPath, IReadOnlyDictionary<string, byte[]> entries)
    {
        using var fs = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: Encoding.UTF8);
        foreach (var kv in entries)
        {
            var entry = archive.CreateEntry(kv.Key, CompressionLevel.NoCompression);
            using var stream = entry.Open();
            if (kv.Value.Length > 0)
            {
                stream.Write(kv.Value, 0, kv.Value.Length);
            }
        }
    }
}
