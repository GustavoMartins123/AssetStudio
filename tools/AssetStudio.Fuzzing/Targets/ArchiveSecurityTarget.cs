#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AssetStudio.Editing;
using AssetStudio.Fuzzing.Engine;
using AssetStudio.Security;

namespace AssetStudio.Fuzzing.Targets
{
    /// <summary>
    /// Fuzzes archive and path security surfaces: ModPatchPackage (.asmod), ZIP/APK/OBB/AAB container
    /// readers (ArchiveContainerReader + ZipStoredEntryIndex), BundleExtractor path containment, and
    /// SafePathGuard against path traversal, symlinks/reparse points, zip-slip, mixed slashes, drive
    /// letters, UNC/device paths, NUL/control bytes, reserved device names, and zip-bomb compression ratios.
    /// </summary>
    public sealed class ArchiveSecurityTarget : IFuzzTarget
    {
        private const int MaxInputSize = 256 * 1024;
        private const long MaxFuzzEntryUncompressedBytes = 2 * 1024 * 1024;
        private const double MaxFuzzCompressionRatio = 100.0;

        private static readonly ModPatchSafetyLimits FuzzModLimits = new(
            MaxEntryCount: 128,
            MaxSingleEntryUncompressedBytes: MaxFuzzEntryUncompressedBytes,
            MaxTotalUncompressedBytes: 4 * 1024 * 1024,
            MaxCompressionRatio: MaxFuzzCompressionRatio,
            MaxNestedArchiveDepth: 0,
            AllowExecutableArtifacts: false,
            MinBytesForCompressionRatioCheck: 4096,
            MaxManifestBytes: 256 * 1024);

        public string Name => "archive-security";
        public string Description => "SafePathGuard, ModPatchPackage (.asmod), ZIP/APK/OBB/AAB zip-slip, symlink, and zip-bomb defense";

        public MutationHints Hints { get; } = new()
        {
            ProtectedPrefix = 4,
            PreferBigEndian = false,
            MaxInputBytes = MaxInputSize,
            Dictionary = Dictionaries.ArchiveSecurity
        };

        private static readonly AddressablesCatalogUpdateOptions FuzzCatalogUpdateOptions = new()
        {
            BundleNameMatch = "fuzz_bundle",
            ExplicitCrc32 = 0x12345678u,
            ExplicitBundleSize = 4096L,
            UpdateBundleHash = true,
            UpdateSidecarHash = false,
            CreateBackup = false,
            OverwriteOutput = true
        };

        public IEnumerable<NamedSeed> BuiltinSeeds()
        {
            yield return new NamedSeed("path_vectors_adversarial", BuildPathVectorSeed());
            yield return new NamedSeed("asmod_valid", BuildValidAsmodSeed());
            yield return new NamedSeed("asmod_zip_slip_mixed_slashes", BuildZipSlipAsmodSeed());
            yield return new NamedSeed("asmod_unix_symlink", BuildUnixSymlinkZipSeed(isAsmod: true));
            yield return new NamedSeed("asmod_zip_bomb", BuildZipBombSeed(isAsmod: true));
            yield return new NamedSeed("zip_apk_unity_valid", BuildApkValidSeed());
            yield return new NamedSeed("zip_obb_aab_traversal", BuildTraversalZipSeed());
            yield return new NamedSeed("zip_unix_symlink_apk", BuildUnixSymlinkZipSeed(isAsmod: false));
            yield return new NamedSeed("zip_forged_size_bomb", BuildForgedSizeDeflateZipSeed());
            yield return new NamedSeed("zip_high_ratio_bomb", BuildZipBombSeed(isAsmod: false));
            yield return new NamedSeed("addressables_v1_catalog_json", BuildAddressablesV1CatalogJsonSeed());
            yield return new NamedSeed("addressables_v2_catalog_bin", BuildAddressablesV2CatalogBinSeed(malformedCycle: false));
            yield return new NamedSeed("addressables_v2_malformed_cycle", BuildAddressablesV2CatalogBinSeed(malformedCycle: true));
        }

        public byte[] Generate(FuzzRng rng)
        {
            return rng.Next(11) switch
            {
                0 => BuildRandomPathVectorBlob(rng),
                1 => BuildValidAsmodSeed(),
                2 => BuildZipSlipAsmodSeed(),
                3 => BuildUnixSymlinkZipSeed(rng.NextBool()),
                4 => BuildZipBombSeed(rng.NextBool()),
                5 => BuildApkValidSeed(),
                6 => BuildTraversalZipSeed(),
                7 => BuildForgedSizeDeflateZipSeed(),
                8 => BuildAddressablesV1CatalogJsonSeed(),
                9 => BuildAddressablesV2CatalogBinSeed(malformedCycle: false),
                _ => BuildAddressablesV2CatalogBinSeed(malformedCycle: true)
            };
        }

        public string Execute(byte[] data, FuzzContext context)
        {
            var fb = new Feedback();
            if (data.Length == 0)
            {
                return "empty";
            }

            if (data.Length > MaxInputSize)
            {
                throw new InvalidDataException($"ArchiveSecurity fuzz input exceeds {MaxInputSize} bytes.");
            }

            string sandboxRoot = Path.Combine(context.ScratchDirectory, "sec-root");
            Directory.CreateDirectory(sandboxRoot);

            if (ArchiveContainerReader.HasZipMagic(data))
            {
                FuzzZipArchiveSurface(data, sandboxRoot, context, fb);
            }
            else if (HasBinaryCatalogMagic(data))
            {
                FuzzAddressablesV2Surface(data, sandboxRoot, context, fb);
            }
            else if (LooksLikeAddressablesJson(data))
            {
                FuzzAddressablesV1Surface(data, sandboxRoot, context, fb);
            }
            else
            {
                FuzzPathGuardSurface(data, sandboxRoot, fb);
            }

            return fb.ToString();
        }

        private static bool HasBinaryCatalogMagic(byte[] data) =>
            data.Length >= 4
            && BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0, 4)) == AddressablesCatalogDependencyResolver.BinaryCatalogMagic;

        private static bool LooksLikeAddressablesJson(byte[] data)
        {
            int i = 0;
            if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            {
                i = 3;
            }
            while (i < data.Length && (data[i] == (byte)' ' || data[i] == (byte)'\t' || data[i] == (byte)'\r' || data[i] == (byte)'\n'))
            {
                i++;
            }
            if (i >= data.Length || data[i] != (byte)'{')
            {
                return false;
            }
            return data.AsSpan().IndexOf("\"m_InternalIds\""u8) >= 0
                || data.AsSpan().IndexOf("\"m_EntryDataString\""u8) >= 0;
        }

        private static void FuzzAddressablesV2Surface(byte[] data, string sandboxRoot, FuzzContext context, Feedback fb)
        {
            if (AddressablesCatalogDependencyResolver.TryParseBinaryCatalogBytes(data, Path.Combine(sandboxRoot, "catalog.bin"), sandboxRoot, out var catalog)
                && catalog != null)
            {
                fb.Add($"addrv2:ok={Fz.Bucket(catalog.Bundles.Count)}");
                AssertResolvedCatalogPathsContained(catalog, sandboxRoot);
            }
            else
            {
                fb.Add("addrv2:rej");
            }

            string catPath = context.WriteScratch("fuzz-catalog.bin", data);
            string outCatPath = Path.Combine(context.ScratchDirectory, "fuzz-catalog.out.bin");
            string bundlePath = context.WriteScratch("fuzz.bundle", new byte[] { 1, 2, 3, 4 });

            _ = AddressablesCatalogUpdater.TryVerifyCatalogAndHash(catPath, out _, requireSidecarHashIfPresent: false);
            Fz.Controlled(() =>
            {
                var updated = AddressablesCatalogUpdater.UpdateCatalogForBundle(catPath, bundlePath, outCatPath, FuzzCatalogUpdateOptions);
                fb.Add($"addrv2:upd={Fz.Bucket(updated.UpdatedEntryCount)}");
            }, fb, "addrv2-upd");
        }

        private static void FuzzAddressablesV1Surface(byte[] data, string sandboxRoot, FuzzContext context, Feedback fb)
        {
            string catPath = context.WriteScratch("fuzz-catalog.json", data);
            if (AddressablesCatalogDependencyResolver.TryParseJsonCatalog(catPath, out var catalog) && catalog != null)
            {
                fb.Add($"addrv1:ok={Fz.Bucket(catalog.Bundles.Count)}");
                AssertResolvedCatalogPathsContained(catalog, sandboxRoot);
            }
            else
            {
                fb.Add("addrv1:rej");
            }

            string outCatPath = Path.Combine(context.ScratchDirectory, "fuzz-catalog.out.json");
            string bundlePath = context.WriteScratch("fuzz.bundle", new byte[] { 1, 2, 3, 4 });

            _ = AddressablesCatalogUpdater.TryVerifyCatalogAndHash(catPath, out _, requireSidecarHashIfPresent: false);
            Fz.Controlled(() =>
            {
                var updated = AddressablesCatalogUpdater.UpdateCatalogForBundle(catPath, bundlePath, outCatPath, FuzzCatalogUpdateOptions);
                fb.Add($"addrv1:upd={Fz.Bucket(updated.UpdatedEntryCount)}");
            }, fb, "addrv1-upd");
        }

        private static void AssertResolvedCatalogPathsContained(ParsedAddressablesCatalog catalog, string sandboxRoot)
        {
            int checkedCount = 0;
            foreach (var node in catalog.Bundles)
            {
                if (checkedCount++ >= 64)
                {
                    break;
                }

                string? resolved = AddressablesCatalogDependencyResolver.TryResolveLocalBundlePath(catalog, node.InternalId, sandboxRoot);
                if (!string.IsNullOrEmpty(resolved)
                    && !SafePathValidator.IsPathWithinRoot(sandboxRoot, resolved, allowEqualToRoot: false)
                    && (string.IsNullOrEmpty(catalog.CatalogDirectory)
                        || !SafePathValidator.IsPathWithinRoot(catalog.CatalogDirectory, resolved, allowEqualToRoot: false)))
                {
                    throw new InvalidOperationException($"Addressables catalog resolved '{node.InternalId}' outside allowed roots '{sandboxRoot}' / '{catalog.CatalogDirectory}': '{resolved}'.");
                }
            }
        }

        private static void FuzzPathGuardSurface(byte[] data, string sandboxRoot, Feedback fb)
        {
            string text = Encoding.UTF8.GetString(data, 0, Math.Min(data.Length, 4096));
            string[] lines = text.Split('\n');
            int accepted = 0;
            int rejected = 0;

            string outsideDir = Path.GetFullPath(Path.Combine(sandboxRoot, "..", "sec-outside"));
            string escapeLink = Path.Combine(sandboxRoot, "escape_link");
            string opaqueReparse = Path.Combine(sandboxRoot, "opaque_rp");
            var mockLinks = new Dictionary<string, SymlinkProbeResult>(SafePathValidator.PathComparer)
            {
                [escapeLink] = new(Exists: true, IsLink: true, ResolvedTargetPath: outsideDir),
                [opaqueReparse] = new(Exists: true, IsLink: true, ResolvedTargetPath: null, ResolutionFailed: true, FailureReason: "Opaque reparse point")
            };
            SymlinkProbeResult Probe(string path) =>
                mockLinks.TryGetValue(path, out var r)
                    ? r
                    : new SymlinkProbeResult(Exists: false, IsLink: false, ResolvedTargetPath: null);

            int maxLines = Math.Min(lines.Length, 64);
            for (int i = 0; i < maxLines; i++)
            {
                string raw = lines[i].TrimEnd('\r');
                bool validSpan = SafePathGuard.TryValidateRelativeEntryPath(raw.AsSpan(), out var spanReason);
                bool validNorm = SafePathGuard.TryNormalizeRelativeEntryPath(raw, out string norm, out var normReason, out _);
                if (validSpan != validNorm)
                {
                    throw new InvalidOperationException($"SafePathGuard span/string parity mismatch on '{raw}': span={validSpan}({spanReason}) vs norm={validNorm}({normReason}).");
                }

                if (validNorm)
                {
                    accepted++;
                    AssertNormalizedPathInvariants(norm);

                    bool resolvedOk = SafePathGuard.TryResolveSafePath(
                        sandboxRoot,
                        raw,
                        out string full,
                        out _,
                        out _,
                        allowMixedSeparators: false,
                        validateNoReparsePointEscape: true,
                        linkProbe: Probe);
                    if (resolvedOk && !SafePathValidator.IsPathWithinRoot(sandboxRoot, full, allowEqualToRoot: false))
                    {
                        throw new InvalidOperationException($"SafePathGuard resolved '{raw}' to '{full}' outside root '{sandboxRoot}'.");
                    }

                    // Symlink escape and opaque reparse point prefixes must NEVER resolve cleanly.
                    if (SafePathGuard.TryResolveSafePath(sandboxRoot, "escape_link/" + norm, out string escaped, out _, out _, linkProbe: Probe))
                    {
                        throw new InvalidOperationException($"SafePathGuard failed to block symlink escape for 'escape_link/{norm}' -> '{escaped}'.");
                    }
                    if (SafePathGuard.TryResolveSafePath(sandboxRoot, "opaque_rp/" + norm, out string opaqueEsc, out _, out _, linkProbe: Probe))
                    {
                        throw new InvalidOperationException($"SafePathGuard failed to block opaque reparse point for 'opaque_rp/{norm}' -> '{opaqueEsc}'.");
                    }
                }
                else
                {
                    rejected++;
                }

                _ = SafePathGuard.IsWindowsReservedDeviceName(raw.AsSpan());
                _ = SafePathValidator.TryNormalizeRelativePath(raw, out _, out _);
                if (BundleExtractor.TryBuildSafeChildPath(sandboxRoot, raw, out string bundleChild, out _))
                {
                    if (!SafePathValidator.IsPathWithinRoot(sandboxRoot, bundleChild, allowEqualToRoot: false))
                    {
                        throw new InvalidOperationException($"BundleExtractor resolved '{raw}' outside '{sandboxRoot}': '{bundleChild}'.");
                    }
                }
            }

            // Exercise decompression budget checks with bit-derived ratios/sizes.
            if (data.Length >= 16)
            {
                long comp = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(0, 8));
                long uncomp = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(8, 8));
                _ = SafePathGuard.TryValidateDecompressionBudget(comp, uncomp, MaxFuzzEntryUncompressedBytes, MaxFuzzCompressionRatio, out _, out _);
            }

            fb.Add($"paths:ok={Fz.Bucket(accepted)}:rej={Fz.Bucket(rejected)}");
        }

        private static void FuzzZipArchiveSurface(byte[] data, string sandboxRoot, FuzzContext context, Feedback fb)
        {
            // 1. ArchiveContainerReader (strict & lenient) + bounded entry decompression
            Fz.Controlled(() =>
            {
                using var ms = new MemoryStream(data, writable: false);
                using var strict = ArchiveContainerReader.Open("fuzz.apk", ms, leaveOpen: true, throwOnUnsafeEntry: true);
                fb.Add("acr:strict=" + Fz.Bucket(strict.Entries.Count));
            }, fb, "acr-strict");

            Fz.Controlled(() =>
            {
                using var ms = new MemoryStream(data, writable: false);
                using var reader = ArchiveContainerReader.Open("fuzz.apk", ms, leaveOpen: true, throwOnUnsafeEntry: false);
                fb.Add($"acr:ok={Fz.Bucket(reader.Entries.Count)}:rej={Fz.Bucket(reader.RejectedUnsafeEntries.Count)}");

                int opened = 0;
                foreach (var entry in reader.Entries)
                {
                    // Active security invariant: every accepted entry MUST satisfy SafePathGuard!
                    if (!SafePathGuard.TryValidateRelativeEntryPath(entry.NormalizedPath.AsSpan(), out var reason))
                    {
                        throw new InvalidOperationException($"ArchiveContainerReader accepted unsafe entry '{entry.NormalizedPath}' (reason={reason}).");
                    }
                    AssertNormalizedPathInvariants(entry.NormalizedPath);

                    if (opened++ < 6)
                    {
                        Fz.Controlled(() =>
                        {
                            using var entryStream = reader.OpenEntryStream(
                                entry,
                                inMemoryThresholdBytes: 512 * 1024,
                                maxUncompressedBytes: MaxFuzzEntryUncompressedBytes,
                                maxCompressionRatio: MaxFuzzCompressionRatio);
                            _ = Fz.ReadAll(entryStream, 64 * 1024);
                        }, fb, "open");
                    }
                }
            }, fb, "acr");

            // 2. ZipStoredEntryIndex (stored zero-copy ZIP/APK/OBB/AAB index)
            Fz.Controlled(() =>
            {
                using var ms = new MemoryStream(data, writable: false);
                var idx = ZipStoredEntryIndex.TryCreate(ms);
                if (idx != null)
                {
                    fb.Add("zidx=" + Fz.Bucket(idx.StoredEntryCount));
                    _ = idx.TryGetStoredData("../escape.bin", out _, out _);
                    _ = idx.TryGetStoredData("assets/bin/Data/level0", out _, out _);
                }
            }, fb, "zidx");

            // 3. ModPatchPackage (.asmod inspection, manifest parsing, and dry-run simulation)
            string asmodPath = context.WriteScratch("fuzz-sec.asmod", data);
            Fz.Controlled(() =>
            {
                var report = ModPatchPackage.InspectPackageSafety(asmodPath, FuzzModLimits);
                fb.Add($"asmod:safe={report.IsSafe}:issues={Fz.Bucket(report.Issues.Count)}");
            }, fb, "asmod-insp");

            Fz.Controlled(() =>
            {
                var manifest = ModPatchPackage.ReadManifest(asmodPath, FuzzModLimits);
                fb.Add("asmod:m=" + Fz.Bucket(manifest.Entries.Count));
                foreach (var e in manifest.Entries)
                {
                    if (!SafePathGuard.TryValidateRelativeEntryPath(e.RelativePath.AsSpan(), out var reason))
                    {
                        throw new InvalidOperationException($"ModPatchPackage.ReadManifest accepted unsafe entry '{e.RelativePath}' (reason={reason}).");
                    }
                }
            }, fb, "asmod-man");

            Fz.Controlled(() =>
            {
                var sim = ModPatchManager.SimulateApply(asmodPath, sandboxRoot, new ModPatchApplyOptions { SafetyLimits = FuzzModLimits });
                fb.Add("asmod:sim=" + sim.CanApply);
            }, fb, "asmod-sim");
        }

        private static void AssertNormalizedPathInvariants(string normalized)
        {
            if (normalized.Contains("..", StringComparison.Ordinal)
                && normalized.Split('/').Any(static s => s is "." or ".."))
            {
                throw new InvalidOperationException($"Traversal segment survived normalization: '{normalized}'.");
            }
            if (normalized.IndexOf('\0') >= 0 || normalized.IndexOf('\\') >= 0 || normalized.IndexOf(':') >= 0)
            {
                throw new InvalidOperationException($"Disallowed character survived normalization: '{normalized}'.");
            }
            if (normalized.StartsWith('/') || normalized.EndsWith('/'))
            {
                throw new InvalidOperationException($"Rooted or directory slash survived normalization: '{normalized}'.");
            }
        }

        private static byte[] BuildPathVectorSeed()
        {
            string[] vectors =
            {
                "assets/bin/Data/level0",
                "textures/hero_01.png",
                "../evil.txt",
                "..\\evil.txt",
                "sub/../../escape.bin",
                "sub\\mixed/slashes.bin",
                "sub//double_slash.bin",
                "sub\\\\double_backslash.bin",
                "/etc/passwd",
                "\\Windows\\System32\\cmd.exe",
                "C:\\Windows\\win.ini",
                "C:/Windows/win.ini",
                "C:relative.txt",
                "\\\\server\\share\\file.bin",
                "//server/share/file.bin",
                "\\\\?\\C:\\escape.bin",
                "\\\\.\\pipe\\evil",
                "//?/C:/escape.bin",
                "sub/nul\0byte.bin",
                "sub/ctrl\x07bell.bin",
                "CON",
                "CON.txt",
                "NUL.png",
                "COM1.dat",
                "LPT\u00B9.bin",
                "sub/trailing_dot.",
                " leading/space.txt",
                "sub/ads.txt:hidden"
            };
            return Encoding.UTF8.GetBytes(string.Join('\n', vectors));
        }

        private static byte[] BuildRandomPathVectorBlob(FuzzRng rng)
        {
            string[] parts = { "..", ".", "assets", "Data", "C:", "C:\\", "\\\\srv\\sh", "\\\\?\\C:\\", "/", "\\", "CON.txt", "NUL", "file\0.bin", "ok.assets", "a:b", "sub." };
            var sb = new StringBuilder();
            int count = rng.Next(4, 18);
            for (int i = 0; i < count; i++)
            {
                int segs = rng.Next(1, 5);
                for (int s = 0; s < segs; s++)
                {
                    if (s > 0) sb.Append(rng.Pick(new[] { "/", "\\", "//", "/\\" }));
                    sb.Append(rng.Pick(parts));
                }
                sb.Append('\n');
            }
            return Encoding.UTF8.GetBytes(sb.ToString());
        }

        private static byte[] BuildValidAsmodSeed()
        {
            byte[] payload = "safe-asset-payload-v2"u8.ToArray();
            string sha = Convert.ToHexStringLower(SHA256.HashData(payload));
            string manifest = JsonSerializer.Serialize(new
            {
                schemaVersion = 2,
                id = "fuzz.valid.mod",
                name = "Fuzz Valid Mod",
                version = "1.0.0",
                createdUtc = "2026-01-01T00:00:00Z",
                entries = new[]
                {
                    new
                    {
                        relativePath = "Data/level0.assets",
                        operation = "Add",
                        patchedSha256 = sha,
                        patchedSize = payload.Length
                    }
                }
            });
            return BuildRawZip(new[]
            {
                (ModPatchPackage.ManifestFileName, Encoding.UTF8.GetBytes(manifest), (ushort)0, 0u),
                ("files/Data/level0.assets", payload, (ushort)0, 0u)
            });
        }

        private static byte[] BuildZipSlipAsmodSeed()
        {
            byte[] payload = "evil"u8.ToArray();
            string sha = Convert.ToHexStringLower(SHA256.HashData(payload));
            string manifest = JsonSerializer.Serialize(new
            {
                schemaVersion = 2,
                id = "fuzz.zipslip",
                name = "ZipSlip",
                version = "1.0.0",
                createdUtc = "2026-01-01T00:00:00Z",
                entries = new[]
                {
                    new
                    {
                        relativePath = "../../escape.txt",
                        operation = "Add",
                        patchedSha256 = sha,
                        patchedSize = payload.Length
                    }
                }
            });
            return BuildRawZip(new[]
            {
                (ModPatchPackage.ManifestFileName, Encoding.UTF8.GetBytes(manifest), (ushort)0, 0u),
                ("files/../../escape.txt", payload, (ushort)0, 0u),
                ("files/a\\b/mixed.bin", payload, (ushort)0, 0u),
                ("files/C:\\Windows\\bad.bin", payload, (ushort)0, 0u)
            });
        }

        private static byte[] BuildUnixSymlinkZipSeed(bool isAsmod)
        {
            const uint unixSymlinkAttr = 0xA1FF0000u;
            var entries = new List<(string Name, byte[] Data, ushort Method, uint ExtAttr)>();
            if (isAsmod)
            {
                entries.Add((ModPatchPackage.ManifestFileName, Encoding.UTF8.GetBytes("{\"schemaVersion\":2,\"id\":\"sym\",\"name\":\"sym\",\"version\":\"1.0\",\"entries\":[]}"), 0, 0u));
                entries.Add(("files/link_out", Encoding.UTF8.GetBytes("../../outside"), 0, unixSymlinkAttr));
            }
            else
            {
                entries.Add(("assets/bin/Data/safe.bin", "ok"u8.ToArray(), 0, 0u));
                entries.Add(("assets/bin/Data/symlink.bin", Encoding.UTF8.GetBytes("/etc/passwd"), 0, unixSymlinkAttr));
            }
            return BuildRawZip(entries);
        }

        private static byte[] BuildApkValidSeed()
        {
            return BuildRawZip(new[]
            {
                ("assets/bin/Data/level0", "unity-level-data"u8.ToArray(), (ushort)0, 0u),
                ("assets/bin/Data/shared.resS", "streaming-resource-bytes-0123456789"u8.ToArray(), (ushort)8, 0u)
            });
        }

        private static byte[] BuildTraversalZipSeed()
        {
            return BuildRawZip(new[]
            {
                ("base/assets/bin/Data/ok.assets", "valid"u8.ToArray(), (ushort)0, 0u),
                ("../../zipslip.assets", "bad1"u8.ToArray(), (ushort)0, 0u),
                ("\\\\server\\share\\unc.assets", "bad2"u8.ToArray(), (ushort)0, 0u),
                ("\\\\?\\C:\\device.assets", "bad3"u8.ToArray(), (ushort)0, 0u),
                ("C:drive_rel.assets", "bad4"u8.ToArray(), (ushort)0, 0u),
                ("mixed/path\\sep.assets", "bad5"u8.ToArray(), (ushort)0, 0u),
                ("nul\0byte.assets", "bad6"u8.ToArray(), (ushort)0, 0u),
                ("CON.assets", "bad7"u8.ToArray(), (ushort)0, 0u)
            });
        }

        private static byte[] BuildZipBombSeed(bool isAsmod)
        {
            byte[] zeros = new byte[512 * 1024]; // 512 KiB of zeroes compresses to ~520 bytes (>900x ratio)
            if (isAsmod)
            {
                string sha = Convert.ToHexStringLower(SHA256.HashData(zeros));
                string manifest = JsonSerializer.Serialize(new
                {
                    schemaVersion = 2,
                    id = "fuzz.bomb",
                    name = "Bomb",
                    version = "1.0.0",
                    createdUtc = "2026-01-01T00:00:00Z",
                    entries = new[]
                    {
                        new { relativePath = "Data/bomb.bin", operation = "Add", patchedSha256 = sha, patchedSize = zeros.Length }
                    }
                });
                return BuildRawZip(new[]
                {
                    (ModPatchPackage.ManifestFileName, Encoding.UTF8.GetBytes(manifest), (ushort)0, 0u),
                    ("files/Data/bomb.bin", zeros, (ushort)8, 0u)
                });
            }

            return BuildRawZip(new[]
            {
                ("assets/bin/Data/bomb.assets", zeros, (ushort)8, 0u)
            });
        }

        private static byte[] BuildForgedSizeDeflateZipSeed()
        {
            // Deflate payload expands to 64 KiB, but ZIP headers lie and declare UncompressedSize = 16!
            byte[] realUncompressed = new byte[64 * 1024];
            byte[] deflated = DeflateRaw(realUncompressed);
            return BuildRawZipWithPrecompressed(new[]
            {
                ("assets/bin/Data/forged.assets", deflated, 16u, 0u, (ushort)8, 0u)
            });
        }

        private static byte[] DeflateRaw(byte[] input)
        {
            using var ms = new MemoryStream();
            using (var ds = new DeflateStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                ds.Write(input, 0, input.Length);
            }
            return ms.ToArray();
        }

        private static byte[] BuildRawZip(IEnumerable<(string Name, byte[] Data, ushort Method, uint ExtAttr)> entries)
        {
            var pre = new List<(string Name, byte[] Payload, uint UncompSize, uint Crc, ushort Method, uint ExtAttr)>();
            foreach (var e in entries)
            {
                uint crc = ComputeCrc32(e.Data);
                byte[] payload = e.Method == 8 ? DeflateRaw(e.Data) : e.Data;
                pre.Add((e.Name, payload, (uint)e.Data.Length, crc, e.Method, e.ExtAttr));
            }
            return BuildRawZipWithPrecompressed(pre);
        }

        private static byte[] BuildRawZipWithPrecompressed(
            IEnumerable<(string Name, byte[] Payload, uint UncompSize, uint Crc, ushort Method, uint ExtAttr)> entries)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            var cdRecords = new List<(byte[] NameBytes, uint Offset, uint CompSize, uint UncompSize, uint Crc, ushort Method, uint ExtAttr)>();

            foreach (var e in entries)
            {
                byte[] nameBytes = Encoding.UTF8.GetBytes(e.Name);
                uint localOffset = (uint)ms.Position;
                bw.Write(0x04034B50u);
                bw.Write((ushort)20);
                bw.Write((ushort)0x0800); // UTF-8
                bw.Write(e.Method);
                bw.Write((ushort)0);
                bw.Write((ushort)0);
                bw.Write(e.Crc);
                bw.Write((uint)e.Payload.Length);
                bw.Write(e.UncompSize);
                bw.Write((ushort)nameBytes.Length);
                bw.Write((ushort)0);
                bw.Write(nameBytes);
                bw.Write(e.Payload);
                cdRecords.Add((nameBytes, localOffset, (uint)e.Payload.Length, e.UncompSize, e.Crc, e.Method, e.ExtAttr));
            }

            uint cdOffset = (uint)ms.Position;
            foreach (var r in cdRecords)
            {
                bw.Write(0x02014B50u);
                bw.Write((ushort)((3 << 8) | 20)); // Unix version made by
                bw.Write((ushort)20);
                bw.Write((ushort)0x0800);
                bw.Write(r.Method);
                bw.Write((ushort)0);
                bw.Write((ushort)0);
                bw.Write(r.Crc);
                bw.Write(r.CompSize);
                bw.Write(r.UncompSize);
                bw.Write((ushort)r.NameBytes.Length);
                bw.Write((ushort)0);
                bw.Write((ushort)0);
                bw.Write((ushort)0);
                bw.Write((ushort)0);
                bw.Write(r.ExtAttr);
                bw.Write(r.Offset);
                bw.Write(r.NameBytes);
            }

            uint cdSize = (uint)ms.Position - cdOffset;
            bw.Write(0x06054B50u);
            bw.Write((ushort)0);
            bw.Write((ushort)0);
            bw.Write((ushort)cdRecords.Count);
            bw.Write((ushort)cdRecords.Count);
            bw.Write(cdSize);
            bw.Write(cdOffset);
            bw.Write((ushort)0);
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildAddressablesV1CatalogJsonSeed()
        {
            using var bucketMs = new MemoryStream();
            using (var bbw = new BinaryWriter(bucketMs, Encoding.UTF8, leaveOpen: true))
            {
                bbw.Write(1);
                bbw.Write(0);
                bbw.Write(2);
                bbw.Write(0);
                bbw.Write(1);
            }

            using var extraMs = new MemoryStream();
            using var entryMs = new MemoryStream();
            using (var ebw = new BinaryWriter(entryMs, Encoding.UTF8, leaveOpen: true))
            using (var xbw = new BinaryWriter(extraMs, Encoding.UTF8, leaveOpen: true))
            {
                ebw.Write(2);
                int dataIdx = (int)extraMs.Position;
                string optJson = "{\"m_BundleName\":\"fuzz_bundle\",\"m_Hash\":\"00112233445566778899aabbccddeeff\",\"m_Crc\":12345,\"m_BundleSize\":4096}";
                xbw.Write((byte)7);
                byte[] asm = Encoding.ASCII.GetBytes("Unity.ResourceManager");
                xbw.Write((byte)asm.Length);
                xbw.Write(asm);
                byte[] cls = Encoding.ASCII.GetBytes("AssetBundleRequestOptions");
                xbw.Write((byte)cls.Length);
                xbw.Write(cls);
                byte[] jsonBytes = Encoding.Unicode.GetBytes(optJson);
                xbw.Write(jsonBytes.Length);
                xbw.Write(jsonBytes);

                ebw.Write(0); ebw.Write(0); ebw.Write(0); ebw.Write(0); ebw.Write(dataIdx); ebw.Write(0); ebw.Write(0);
                ebw.Write(1); ebw.Write(1); ebw.Write(0); ebw.Write(0); ebw.Write(-1); ebw.Write(0); ebw.Write(0);
            }

            string catalog = JsonSerializer.Serialize(new
            {
                m_LocatorId = "AddressablesMainContentCatalog",
                m_ProviderIds = new[]
                {
                    "UnityEngine.ResourceManagement.ResourceProviders.AssetBundleProvider",
                    "UnityEngine.ResourceManagement.ResourceProviders.BundledAssetProvider"
                },
                m_InternalIdPrefixes = new[] { "{UnityEngine.AddressableAssets.Addressables.RuntimePath}/" },
                m_InternalIds = new[] { "0#fuzz.bundle", "Assets/Fuzz/Root.prefab" },
                m_KeyDataString = Convert.ToBase64String(new byte[] { 1, 0, 0, 0, 0, 0, 0, 0, 0 }),
                m_BucketDataString = Convert.ToBase64String(bucketMs.ToArray()),
                m_EntryDataString = Convert.ToBase64String(entryMs.ToArray()),
                m_ExtraDataString = Convert.ToBase64String(extraMs.ToArray())
            });
            return Encoding.UTF8.GetBytes(catalog);
        }

        private static byte[] BuildAddressablesV2CatalogBinSeed(bool malformedCycle)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            const uint keysOffset = 36u;
            const int keysByteSize = 8;
            bw.Write(new byte[32]);
            bw.Write(keysByteSize);
            bw.Write(new byte[keysByteSize]);

            uint WriteAsciiString(string s)
            {
                byte[] bytes = Encoding.ASCII.GetBytes(s);
                bw.Write(bytes.Length);
                uint off = (uint)ms.Position;
                bw.Write(bytes);
                return off;
            }

            uint idOffset = WriteAsciiString("AddressablesMainContentCatalog");
            uint providerOffset = WriteAsciiString("UnityEngine.ResourceManagement.ResourceProviders.AssetBundleProvider");
            uint keyOff = WriteAsciiString("fuzz_bundle");
            uint internalIdOff;
            if (malformedCycle)
            {
                uint nodeOff = (uint)ms.Position;
                uint selfId = nodeOff | 0x40000000u;
                bw.Write(selfId);
                bw.Write(selfId);
                internalIdOff = selfId;
            }
            else
            {
                internalIdOff = WriteAsciiString("{UnityEngine.AddressableAssets.Addressables.RuntimePath}/StandaloneWindows64/fuzz.bundle");
            }

            uint hashOff = (uint)ms.Position;
            bw.Write(new byte[16]);
            uint bundleNameOff = WriteAsciiString("fuzz_bundle");
            uint serializedDataOff = (uint)ms.Position;
            bw.Write(hashOff);
            bw.Write(bundleNameOff);
            bw.Write(12345u);
            bw.Write(4096u);
            bw.Write(uint.MaxValue);

            uint extraDataOff = (uint)ms.Position;
            bw.Write(uint.MaxValue);
            bw.Write(serializedDataOff);

            uint locOff = (uint)ms.Position;
            bw.Write(keyOff);
            bw.Write(internalIdOff);
            bw.Write(providerOffset);
            bw.Write(uint.MaxValue);
            bw.Write(0);
            bw.Write(extraDataOff);
            bw.Write(uint.MaxValue);

            bw.Write(4);
            uint locSetOff = (uint)ms.Position;
            bw.Write(locOff);

            ms.Position = keysOffset;
            bw.Write(keyOff);
            bw.Write(locSetOff);

            ms.Position = 0;
            bw.Write(AddressablesCatalogDependencyResolver.BinaryCatalogMagic);
            bw.Write(2);
            bw.Write(keysOffset);
            bw.Write(idOffset);
            bw.Write(uint.MaxValue);
            bw.Write(uint.MaxValue);
            bw.Write(uint.MaxValue);
            bw.Write(uint.MaxValue);
            bw.Flush();
            return ms.ToArray();
        }

        private static uint ComputeCrc32(ReadOnlySpan<byte> data)
        {
            uint crc = 0xFFFFFFFFu;
            for (int i = 0; i < data.Length; i++)
            {
                crc ^= data[i];
                for (int b = 0; b < 8; b++)
                {
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
                }
            }
            return ~crc;
        }
    }
}
