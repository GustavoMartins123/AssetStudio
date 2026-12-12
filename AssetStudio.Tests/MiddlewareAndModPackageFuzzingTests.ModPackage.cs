#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

public sealed partial class MiddlewareAndModPackageFuzzingTests
{
    private const string ModPkgRawPayloadPath = "Mods/raw.dat";

    // ------------------------------------------------------------------
    // .asmod package fuzzing
    // ------------------------------------------------------------------

    [Fact]
    public void ModPkg_ValidBaselinePackage_AppliesCleanlyThroughHarness()
    {
        using var sb = new ModPkgSandbox();
        ModPkgBaseline baseline = ModPkgCreateBaseline(sb, seed: 11);
        sb.CaptureBaseline();

        ModPkgOutcome outcome = ModPkgRunPipeline(sb, baseline.PackagePath, "baseline", baseline.Payloads);

        Assert.Equal(ModPkgOutcome.Applied, outcome);
    }

    [Fact]
    public void ModPkg_RawZipBuilder_ProducesApplicablePackages()
    {
        using var sb = new ModPkgSandbox();
        sb.CaptureBaseline();
        byte[] content = ModPkgRawContent();
        var legit = new Dictionary<string, byte[]>(SafePathValidator.PathComparer) { [ModPkgRawPayloadPath] = content };

        string stored = sb.WritePackage("raw-stored", ModPkgBuildRawZip(ModPkgLegitRawEntries(content, deflate: false)));
        string deflated = sb.WritePackage("raw-deflated", ModPkgBuildRawZip(ModPkgLegitRawEntries(content, deflate: true)));

        Assert.Equal(ModPkgOutcome.Applied, ModPkgRunPipeline(sb, stored, "raw-stored", legit));
        Assert.Equal(ModPkgOutcome.Applied, ModPkgRunPipeline(sb, deflated, "raw-deflated", legit));
    }

    [Fact]
    public void ModPkg_SeededRandomByteMutations_NeverCrashEscapeOrApplyTamperedContent()
    {
        using var sb = new ModPkgSandbox();
        ModPkgBaseline baseline = ModPkgCreateBaseline(sb, seed: 23);
        sb.CaptureBaseline();
        var rng = new Random(0x5EED01);
        uint[] interesting = { 0u, 0xFFFFFFFFu, 0x7FFFFFFFu, 0x80000000u, 0xFFFFu, 1u };
        int applied = 0;

        for (int iteration = 0; iteration < 400; iteration++)
        {
            byte[] mutated = (byte[])baseline.PackageBytes.Clone();
            int mutationKind = rng.Next(7);
            switch (mutationKind)
            {
                case 0:
                    for (int k = rng.Next(1, 5); k > 0; k--)
                    {
                        int pos = rng.Next(mutated.Length);
                        mutated[pos] ^= (byte)(1 << rng.Next(8));
                    }
                    break;
                case 1:
                    for (int k = rng.Next(1, 9); k > 0; k--)
                    {
                        mutated[rng.Next(mutated.Length)] = (byte)rng.Next(256);
                    }
                    break;
                case 2:
                {
                    int pos = rng.Next(Math.Max(1, mutated.Length - 4));
                    uint value = interesting[rng.Next(interesting.Length)];
                    ModPkgWriteUInt32(mutated, pos, value);
                    break;
                }
                case 3:
                {
                    int start = rng.Next(mutated.Length);
                    int len = Math.Min(mutated.Length - start, rng.Next(1, 64));
                    Array.Fill(mutated, rng.Next(2) == 0 ? (byte)0x00 : (byte)0xFF, start, len);
                    break;
                }
                case 4:
                {
                    int start = rng.Next(mutated.Length);
                    int len = Math.Min(mutated.Length - start, rng.Next(1, 128));
                    mutated = mutated.Take(start).Concat(mutated.Skip(start + len)).ToArray();
                    break;
                }
                case 5:
                {
                    int start = rng.Next(mutated.Length);
                    byte[] insert = new byte[rng.Next(1, 64)];
                    rng.NextBytes(insert);
                    mutated = mutated.Take(start).Concat(insert).Concat(mutated.Skip(start)).ToArray();
                    break;
                }
                default:
                {
                    int src = rng.Next(mutated.Length);
                    int dst = rng.Next(mutated.Length);
                    int len = Math.Min(Math.Min(mutated.Length - src, mutated.Length - dst), rng.Next(1, 256));
                    Buffer.BlockCopy((byte[])mutated.Clone(), src, mutated, dst, len);
                    break;
                }
            }

            string pkg = sb.WritePackage($"mutation-{iteration:D4}", mutated);
            if (ModPkgRunPipeline(sb, pkg, $"mutation #{iteration} kind {mutationKind}", baseline.Payloads) == ModPkgOutcome.Applied)
            {
                applied++;
            }
            File.Delete(pkg);
        }

        Assert.True(applied < 400, "Random mutations should reject at least some packages.");
    }

    [Fact]
    public void ModPkg_StructuredZipHeaderFieldMutations_NeverCrashEscapeOrApplyTamperedContent()
    {
        using var sb = new ModPkgSandbox();
        ModPkgBaseline baseline = ModPkgCreateBaseline(sb, seed: 37);
        sb.CaptureBaseline();
        byte[] original = baseline.PackageBytes;
        uint[] values = { 0u, 0xFFFFu, 0xFFFFFFFFu, 0x7FFFFFFFu, 0x80000000u };
        var headers = new List<(int Offset, int Length, string Kind)>();
        for (int i = 0; i + 4 <= original.Length; i++)
        {
            if (original[i] != 0x50 || original[i + 1] != 0x4B)
            {
                continue;
            }

            if (original[i + 2] == 0x03 && original[i + 3] == 0x04)
            {
                headers.Add((i, 30, "local"));
            }
            else if (original[i + 2] == 0x01 && original[i + 3] == 0x02)
            {
                headers.Add((i, 46, "central"));
            }
            else if (original[i + 2] == 0x05 && original[i + 3] == 0x06)
            {
                headers.Add((i, 22, "eocd"));
            }
        }

        Assert.Contains(headers, static h => h.Kind == "eocd");
        Assert.True(headers.Count(static h => h.Kind == "central") >= 4);

        int run = 0;
        foreach (var (offset, length, kind) in headers)
        {
            for (int field = 4; field + 2 <= length && offset + field + 2 <= original.Length; field += 2)
            {
                foreach (uint value in values)
                {
                    byte[] mutated = (byte[])original.Clone();
                    if (field + 4 <= length && offset + field + 4 <= mutated.Length)
                    {
                        ModPkgWriteUInt32(mutated, offset + field, value);
                    }
                    else
                    {
                        mutated[offset + field] = (byte)value;
                        mutated[offset + field + 1] = (byte)(value >> 8);
                    }

                    string pkg = sb.WritePackage($"field-{run:D4}", mutated);
                    ModPkgRunPipeline(sb, pkg, $"{kind} header @{offset} field +{field} = 0x{value:X8}", baseline.Payloads);
                    File.Delete(pkg);
                    run++;
                }
            }
        }

        Assert.True(run > 100);
    }

    [Fact]
    public void ModPkg_TruncationSweep_RejectsEveryTruncatedPackage()
    {
        using var sb = new ModPkgSandbox();
        ModPkgBaseline baseline = ModPkgCreateBaseline(sb, seed: 41);
        sb.CaptureBaseline();
        byte[] original = baseline.PackageBytes;
        var lengths = new SortedSet<int>();
        int step = Math.Max(1, original.Length / 160);
        for (int len = 0; len < original.Length; len += step)
        {
            lengths.Add(len);
        }
        for (int len = Math.Max(0, original.Length - 80); len < original.Length; len++)
        {
            lengths.Add(len);
        }

        foreach (int len in lengths)
        {
            string pkg = sb.WritePackage($"truncated-{len:D6}", original.AsSpan(0, len).ToArray());
            ModPkgOutcome outcome = ModPkgRunPipeline(sb, pkg, $"truncated to {len} of {original.Length} bytes", baseline.Payloads);
            Assert.True(outcome == ModPkgOutcome.Rejected, $"Truncated package ({len} of {original.Length} bytes) must never be applied.");
            File.Delete(pkg);
        }
    }

    [Fact]
    public void ModPkg_MaliciousArchiveEntryNames_AreRejectedWithoutEscapingSandbox()
    {
        using var sb = new ModPkgSandbox();
        sb.CaptureBaseline();
        byte[] content = ModPkgRawContent();
        string marker = "modpkg-evil-" + Guid.NewGuid().ToString("N")[..12];
        string[] vectors =
        {
            $"files/../../{marker}.txt",
            $"files/../../../../{marker}.txt",
            $"files/..\\..\\{marker}.txt",
            $"files/..\\{marker}",
            $"../{marker}.txt",
            $"files/Mods/../../../{marker}.txt",
            $"/etc/{marker}",
            $"files//etc/{marker}",
            $"/files/Mods/{marker}",
            $"C:\\{marker}",
            $"C:/{marker}",
            $"files/C:\\{marker}",
            $"files/C:{marker}",
            $"\\\\server\\share\\{marker}",
            $"//server/share/{marker}",
            $"\\\\?\\C:\\{marker}",
            $"\\\\.\\C:\\{marker}",
            $"files/\\\\?\\C:\\{marker}",
            "files/CON",
            "files/NUL.txt",
            "files/COM1",
            "files/Mods/con.txt",
            "files/Mods/LPT9.bin",
            "files/Mods/aux .json",
            $"files/Mods/{marker}\u0000.txt",
            $"files/Mods/a\u0001{marker}",
            $"files/Mods/a\u007f{marker}",
            $"files/Mods/{marker}.",
            $"files/Mods/{marker} ",
            $"files/Mods/ {marker}",
            $"files/Mods/./{marker}",
            $"files/Mods//{marker}",
            $"files/Mods/{marker}:stream",
            $"files/Mods/{marker}?.txt",
            $"files/Mods/{marker}*.txt",
            $"files/Mods/{marker}|x",
            $"files\\Mods\\{marker}",
            $"files/Mods/{marker}/",
        };

        for (int i = 0; i < vectors.Length; i++)
        {
            string vector = vectors[i];
            var legit = new Dictionary<string, byte[]>(SafePathValidator.PathComparer) { [ModPkgRawPayloadPath] = content };

            // Variant A: legit manifest + legit payload + one extra malicious archive entry.
            var extraEntries = ModPkgLegitRawEntries(content, deflate: false);
            extraEntries.Add(ModPkgRawEntry.Stored(Encoding.UTF8.GetBytes(vector), Encoding.UTF8.GetBytes("evil payload")));
            string pkgA = sb.WritePackage($"evil-extra-{i:D3}", ModPkgBuildRawZip(extraEntries));
            ModPkgOutcome outcomeA = ModPkgRunPipeline(sb, pkgA, $"extra entry '{ModPkgPrintable(vector)}'", legit);
            Assert.True(outcomeA == ModPkgOutcome.Rejected, $"Package with malicious extra entry '{ModPkgPrintable(vector)}' must not be applied.");

            // Variant B: manifest relative path and payload entry name both carry the malicious path.
            string manifestRelative = vector.StartsWith("files/", StringComparison.Ordinal) ? vector["files/".Length..] : vector;
            byte[] evil = Encoding.UTF8.GetBytes("evil payload B");
            string manifestJson = ModPkgManifestJson(
                "[" + ModPkgAddEntryJson(JsonSerializer.Serialize(manifestRelative), ModPkgSha(evil), evil.Length.ToString()) + "]");
            var entriesB = new List<ModPkgRawEntry>
            {
                ModPkgRawEntry.Stored(Encoding.UTF8.GetBytes(ModPatchPackage.ManifestFileName), Encoding.UTF8.GetBytes(manifestJson)),
                ModPkgRawEntry.Stored(Encoding.UTF8.GetBytes("files/" + manifestRelative), evil),
            };
            string pkgB = sb.WritePackage($"evil-manifest-{i:D3}", ModPkgBuildRawZip(entriesB));
            ModPkgOutcome outcomeB = ModPkgRunPipeline(sb, pkgB, $"manifest path '{ModPkgPrintable(manifestRelative)}'", legitPayloads: null);
            Assert.True(outcomeB == ModPkgOutcome.Rejected, $"Package whose manifest path is '{ModPkgPrintable(manifestRelative)}' must not be applied.");
        }

        ModPkgAssertMarkerNowhere(sb, marker);
    }

    [Fact]
    public void ModPkg_DuplicateAndDirectoryEntries_AreHandledSafely()
    {
        using var sb = new ModPkgSandbox();
        sb.CaptureBaseline();
        byte[] content = ModPkgRawContent();
        byte[] other = (byte[])content.Clone();
        other[^1] ^= 0x5A;
        var legit = new Dictionary<string, byte[]>(SafePathValidator.PathComparer) { [ModPkgRawPayloadPath] = content };
        byte[] payloadName = Encoding.UTF8.GetBytes("files/" + ModPkgRawPayloadPath);
        byte[] manifestName = Encoding.UTF8.GetBytes(ModPatchPackage.ManifestFileName);

        var mustReject = new List<(string Label, List<ModPkgRawEntry> Entries)>();

        var dupSame = ModPkgLegitRawEntries(content, deflate: false);
        dupSame.Add(ModPkgRawEntry.Stored(payloadName, content));
        mustReject.Add(("duplicate identical payload", dupSame));

        var dupDifferent = ModPkgLegitRawEntries(content, deflate: false);
        dupDifferent.Add(ModPkgRawEntry.Stored(payloadName, other));
        mustReject.Add(("duplicate payload with different content", dupDifferent));

        var dupFirstTampered = ModPkgLegitRawEntries(content, deflate: false);
        dupFirstTampered.Insert(1, ModPkgRawEntry.Stored(payloadName, other));
        mustReject.Add(("tampered duplicate before legit payload", dupFirstTampered));

        var dupCase = ModPkgLegitRawEntries(content, deflate: false);
        dupCase.Add(ModPkgRawEntry.Stored(Encoding.UTF8.GetBytes("files/MODS/RAW.DAT"), other));
        mustReject.Add(("case-variant duplicate payload", dupCase));

        var dupManifest = ModPkgLegitRawEntries(content, deflate: false);
        dupManifest.Add(ModPkgRawEntry.Stored(manifestName, dupManifest[0].Data));
        mustReject.Add(("duplicate manifest", dupManifest));

        var traversalDir = ModPkgLegitRawEntries(content, deflate: false);
        traversalDir.Add(ModPkgRawEntry.Stored(Encoding.UTF8.GetBytes("files/../"), Array.Empty<byte>()));
        mustReject.Add(("traversal directory entry", traversalDir));

        var rootedDir = ModPkgLegitRawEntries(content, deflate: false);
        rootedDir.Add(ModPkgRawEntry.Stored(Encoding.UTF8.GetBytes("/abs/dir/"), Array.Empty<byte>()));
        mustReject.Add(("rooted directory entry", rootedDir));

        var nonEmptyDir = ModPkgLegitRawEntries(content, deflate: false);
        nonEmptyDir.Add(ModPkgRawEntry.Stored(Encoding.UTF8.GetBytes("files/../x/"), Encoding.UTF8.GetBytes("data")));
        mustReject.Add(("directory-named entry with data and traversal", nonEmptyDir));

        var symlink = ModPkgLegitRawEntries(content, deflate: false);
        var link = ModPkgRawEntry.Stored(Encoding.UTF8.GetBytes("files/Mods/link"), Encoding.UTF8.GetBytes("../../../outside"));
        link.VersionMadeBy = 3 << 8 | 20;
        link.ExternalAttributes = 0xA1FFu << 16;
        symlink.Add(link);
        mustReject.Add(("unix symlink entry", symlink));

        for (int i = 0; i < mustReject.Count; i++)
        {
            string pkg = sb.WritePackage($"dup-{i:D2}", ModPkgBuildRawZip(mustReject[i].Entries));
            ModPkgOutcome outcome = ModPkgRunPipeline(sb, pkg, mustReject[i].Label, legit);
            Assert.True(outcome == ModPkgOutcome.Rejected, $"'{mustReject[i].Label}' must not be applied.");
        }

        var benignDir = ModPkgLegitRawEntries(content, deflate: false);
        benignDir.Insert(1, ModPkgRawEntry.Stored(Encoding.UTF8.GetBytes("files/"), Array.Empty<byte>()));
        benignDir.Insert(2, ModPkgRawEntry.Stored(Encoding.UTF8.GetBytes("files/Mods/"), Array.Empty<byte>()));
        string benignPkg = sb.WritePackage("dup-benign-dirs", ModPkgBuildRawZip(benignDir));
        Assert.Equal(ModPkgOutcome.Applied, ModPkgRunPipeline(sb, benignPkg, "benign directory entries", legit));
    }

    [Fact]
    public void ModPkg_MalformedManifests_AreRejectedWithControlledErrors()
    {
        using var sb = new ModPkgSandbox();
        sb.CaptureBaseline();
        byte[] content = ModPkgRawContent();
        string sha = ModPkgSha(content);
        string size = content.Length.ToString();
        string path = JsonSerializer.Serialize(ModPkgRawPayloadPath);
        string goodEntry = ModPkgAddEntryJson(path, sha, size);
        string zeroSha = new string('0', 64);
        var legit = new Dictionary<string, byte[]>(SafePathValidator.PathComparer) { [ModPkgRawPayloadPath] = content };

        string Entries(string entry) => "[" + entry + "]";
        string Top(string fields) => "{" + fields + "}";
        const string Header = "\"schemaVersion\":2,\"id\":\"fuzz.raw\",\"name\":\"Fuzz Raw\",\"version\":\"1.0.0\",\"createdUtc\":\"2024-01-01T00:00:00+00:00\"";

        var cases = new List<(string Label, byte[]? Manifest, bool MustReject)>
        {
            ("missing manifest", null, true),
            ("empty manifest", Array.Empty<byte>(), true),
            ("truncated json", Encoding.UTF8.GetBytes("{"), true),
            ("json null", Encoding.UTF8.GetBytes("null"), true),
            ("json array", Encoding.UTF8.GetBytes("[]"), true),
            ("json string", Encoding.UTF8.GetBytes("\"manifest\""), true),
            ("json number", Encoding.UTF8.GetBytes("12345678901234567890"), true),
            ("empty object", Encoding.UTF8.GetBytes("{}"), true),
            ("binary garbage", Enumerable.Range(0, 512).Select(static i => (byte)(i * 37 + 11)).ToArray(), true),
            ("invalid utf8", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(goodEntry), "\"author\":\"X\"")).Select(static b => b == (byte)'X' ? (byte)0xFF : b).ToArray(), true),
            ("deeply nested unknown property", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(goodEntry), "\"deep\":" + new string('[', 20000) + new string(']', 20000))), true),
            ("deeply nested entries", Encoding.UTF8.GetBytes(Top(Header + ",\"entries\":" + new string('[', 5000) + new string(']', 5000))), true),
            ("schema version zero", Encoding.UTF8.GetBytes(Top(Header.Replace("\"schemaVersion\":2", "\"schemaVersion\":0") + ",\"entries\":" + Entries(goodEntry))), true),
            ("schema version future", Encoding.UTF8.GetBytes(Top(Header.Replace("\"schemaVersion\":2", "\"schemaVersion\":99") + ",\"entries\":" + Entries(goodEntry))), true),
            ("schema version overflow", Encoding.UTF8.GetBytes(Top(Header.Replace("\"schemaVersion\":2", "\"schemaVersion\":2147483648") + ",\"entries\":" + Entries(goodEntry))), true),
            ("schema version fractional", Encoding.UTF8.GetBytes(Top(Header.Replace("\"schemaVersion\":2", "\"schemaVersion\":2.5") + ",\"entries\":" + Entries(goodEntry))), true),
            ("schema version string", Encoding.UTF8.GetBytes(Top(Header.Replace("\"schemaVersion\":2", "\"schemaVersion\":\"2\"") + ",\"entries\":" + Entries(goodEntry))), true),
            ("missing id", Encoding.UTF8.GetBytes(Top(Header.Replace("\"id\":\"fuzz.raw\",", string.Empty) + ",\"entries\":" + Entries(goodEntry))), true),
            ("whitespace name", Encoding.UTF8.GetBytes(Top(Header.Replace("\"name\":\"Fuzz Raw\"", "\"name\":\"   \"") + ",\"entries\":" + Entries(goodEntry))), true),
            ("null version", Encoding.UTF8.GetBytes(Top(Header.Replace("\"version\":\"1.0.0\"", "\"version\":null") + ",\"entries\":" + Entries(goodEntry))), true),
            ("garbage createdUtc", Encoding.UTF8.GetBytes(Top(Header.Replace("2024-01-01T00:00:00+00:00", "not-a-date") + ",\"entries\":" + Entries(goodEntry))), true),
            ("entries null", Encoding.UTF8.GetBytes(ModPkgManifestJson("null")), true),
            ("entries empty", Encoding.UTF8.GetBytes(ModPkgManifestJson("[]")), true),
            ("entries null item", Encoding.UTF8.GetBytes(ModPkgManifestJson("[null]")), true),
            ("entries object", Encoding.UTF8.GetBytes(ModPkgManifestJson("{}")), true),
            ("duplicate entries", Encoding.UTF8.GetBytes(ModPkgManifestJson("[" + goodEntry + "," + goodEntry + "]")), true),
            ("case duplicate entries", Encoding.UTF8.GetBytes(ModPkgManifestJson("[" + goodEntry + "," + ModPkgAddEntryJson(JsonSerializer.Serialize("MODS/RAW.DAT"), sha, size) + "]")), true),
            ("negative patchedSize", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(ModPkgAddEntryJson(path, sha, "-1")))), true),
            ("long.MinValue patchedSize", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(ModPkgAddEntryJson(path, sha, long.MinValue.ToString())))), true),
            ("long.MaxValue patchedSize", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(ModPkgAddEntryJson(path, sha, long.MaxValue.ToString())))), true),
            ("overflowing patchedSize", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(ModPkgAddEntryJson(path, sha, "9223372036854775808")))), true),
            ("exponent patchedSize", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(ModPkgAddEntryJson(path, sha, "1e400")))), true),
            ("string patchedSize", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(ModPkgAddEntryJson(path, sha, "\"" + size + "\"")))), true),
            ("off-by-one patchedSize", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(ModPkgAddEntryJson(path, sha, (content.Length + 1).ToString())))), true),
            ("uppercase sha", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(ModPkgAddEntryJson(path, sha.ToUpperInvariant(), size)))), true),
            ("short sha", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(ModPkgAddEntryJson(path, sha[..63], size)))), true),
            ("non-hex sha", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(ModPkgAddEntryJson(path, "g" + sha[1..], size)))), true),
            ("tampered sha", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(ModPkgAddEntryJson(path, zeroSha, size)))), true),
            ("numeric invalid operation", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(goodEntry.Replace("\"operation\":\"Add\"", "\"operation\":99")))), true),
            ("unknown operation", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(goodEntry.Replace("\"operation\":\"Add\"", "\"operation\":\"Delete\"")))), true),
            ("null operation", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(goodEntry.Replace("\"operation\":\"Add\"", "\"operation\":null")))), true),
            ("invalid operationKind", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(ModPkgAddEntryJson(path, sha, size, "\"operationKind\":7")))), true),
            ("override without original", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(goodEntry.Replace("\"operation\":\"Add\"", "\"operation\":\"Override\"")))), true),
            ("override negative original size", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(goodEntry.Replace("\"operation\":\"Add\"", "\"operation\":\"Override\"") .TrimEnd('}') + ",\"originalSha256\":\"" + zeroSha + "\",\"originalSize\":-5}"))), true),
            ("add with original sha", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(ModPkgAddEntryJson(path, sha, size, "\"originalSha256\":\"" + zeroSha + "\"")))), true),
            ("structured without target", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(ModPkgAddEntryJson(path, sha, size, "\"operationKind\":\"StructuredAssetEdit\"")))), true),
            ("structured null edit", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(ModPkgAddEntryJson(path, sha, size, "\"operationKind\":\"StructuredAssetEdit\",\"structuredEdits\":[null]")))), true),
            ("structured traversal file name", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(ModPkgAddEntryJson(path, sha, size, "\"operationKind\":\"StructuredAssetEdit\",\"targetPathId\":1,\"targetSerializedFileName\":\"../x\"")))), true),
            ("binary with structured field", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(ModPkgAddEntryJson(path, sha, size, "\"fieldPath\":\"m_Name\"")))), true),
            ("bad min unity version", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(goodEntry), "\"targetCompatibility\":{\"minUnityVersion\":\"99999999999999999999.1.1\"}")), true),
            ("inverted unity range", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(goodEntry), "\"targetCompatibility\":{\"minUnityVersion\":\"2022.1\",\"maxUnityVersion\":\"2019.1\"}")), true),
            ("null exact unity version", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(goodEntry), "\"targetCompatibility\":{\"exactUnityVersions\":[null]}")), true),
            ("traversal required file", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(goodEntry), "\"targetCompatibility\":{\"requiredTargetFiles\":[\"../outside.txt\"]}")), true),
            ("null dependency", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(goodEntry), "\"targetCompatibility\":{\"packageDependencies\":[null]}")), true),
            ("empty incompatible id", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(goodEntry), "\"targetCompatibility\":{\"incompatiblePackageIds\":[\"\"]}")), true),
            ("huge whitespace manifest", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(goodEntry)) + new string(' ', 17 * 1024 * 1024)), true),
            ("unknown properties", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(ModPkgAddEntryJson(path, sha, size, "\"futureField\":{\"a\":[1,2,3]}")), "\"futureTop\":true")), false),
            ("utf8 bom", new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(goodEntry)))).ToArray(), false),
            ("duplicate json property", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(ModPkgAddEntryJson(path, sha, size, "\"patchedSize\":-1")))), false),
        };

        string[] pathVectors =
        {
            "../outside.dat", "Mods/../../outside.dat", "/abs/outside.dat", "C:\\outside.dat", "C:outside.dat",
            "\\\\server\\share\\outside.dat", "\\\\?\\C:\\outside.dat", "Mods\\raw.dat", "Mods/./raw.dat", "Mods//raw.dat",
            "CON", "Mods/nul.txt", "Mods/raw.dat ", "Mods/raw.dat.", "Mods/raw\u0000.dat", "", " ",
        };
        foreach (string vector in pathVectors)
        {
            cases.Add(($"manifest path '{ModPkgPrintable(vector)}'", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(ModPkgAddEntryJson(JsonSerializer.Serialize(vector), sha, size)))), true));
        }
        cases.Add(("manifest path null", Encoding.UTF8.GetBytes(ModPkgManifestJson(Entries(ModPkgAddEntryJson("null", sha, size)))), true));

        for (int i = 0; i < cases.Count; i++)
        {
            var (label, manifestBytes, mustReject) = cases[i];
            var entries = new List<ModPkgRawEntry>();
            if (manifestBytes != null)
            {
                entries.Add(ModPkgRawEntry.Deflated(Encoding.UTF8.GetBytes(ModPatchPackage.ManifestFileName), manifestBytes));
            }
            entries.Add(ModPkgRawEntry.Stored(Encoding.UTF8.GetBytes("files/" + ModPkgRawPayloadPath), content));

            string pkg = sb.WritePackage($"manifest-{i:D3}", ModPkgBuildRawZip(entries));
            ModPkgOutcome outcome = ModPkgRunPipeline(sb, pkg, label, legit);
            if (mustReject)
            {
                Assert.True(outcome == ModPkgOutcome.Rejected, $"Manifest case '{label}' must not be applied.");
            }
            File.Delete(pkg);
        }

        // Manifest size cap honoured when tightened explicitly by the caller.
        var tight = new ModPatchSafetyLimits(MaxManifestBytes: 64);
        var tightEntries = ModPkgLegitRawEntries(content, deflate: false);
        string tightPkg = sb.WritePackage("manifest-tight-limit", ModPkgBuildRawZip(tightEntries));
        Assert.Equal(ModPkgOutcome.Rejected, ModPkgRunPipeline(sb, tightPkg, "manifest over caller limit", legit, tight));
    }

    [Fact]
    public void ModPkg_TamperedOrInconsistentPayloads_AreNeverApplied()
    {
        using var sb = new ModPkgSandbox();
        sb.CaptureBaseline();
        byte[] content = ModPkgRawContent();
        var legit = new Dictionary<string, byte[]>(SafePathValidator.PathComparer) { [ModPkgRawPayloadPath] = content };
        string manifest = ModPkgManifestJson("[" + ModPkgAddEntryJson(JsonSerializer.Serialize(ModPkgRawPayloadPath), ModPkgSha(content), content.Length.ToString()) + "]");
        byte[] manifestBytes = Encoding.UTF8.GetBytes(manifest);
        byte[] manifestName = Encoding.UTF8.GetBytes(ModPatchPackage.ManifestFileName);
        byte[] payloadName = Encoding.UTF8.GetBytes("files/" + ModPkgRawPayloadPath);

        byte[] flipped = (byte[])content.Clone();
        flipped[content.Length / 2] ^= 0x01;
        byte[] truncated = content.AsSpan(0, content.Length - 17).ToArray();
        byte[] extended = content.Concat(new byte[] { 1, 2, 3 }).ToArray();

        var cases = new List<(string Label, List<ModPkgRawEntry> Entries)>
        {
            ("same-length tampered payload (valid CRC)", new() { ModPkgRawEntry.Stored(manifestName, manifestBytes), ModPkgRawEntry.Stored(payloadName, flipped) }),
            ("same-length tampered deflated payload", new() { ModPkgRawEntry.Stored(manifestName, manifestBytes), ModPkgRawEntry.Deflated(payloadName, flipped) }),
            ("truncated payload", new() { ModPkgRawEntry.Stored(manifestName, manifestBytes), ModPkgRawEntry.Stored(payloadName, truncated) }),
            ("extended payload", new() { ModPkgRawEntry.Stored(manifestName, manifestBytes), ModPkgRawEntry.Stored(payloadName, extended) }),
            ("missing payload", new() { ModPkgRawEntry.Stored(manifestName, manifestBytes) }),
            ("payload under wrong directory", new() { ModPkgRawEntry.Stored(manifestName, manifestBytes), ModPkgRawEntry.Stored(Encoding.UTF8.GetBytes("payload/" + ModPkgRawPayloadPath), content) }),
        };

        // CRC forged to match the tampered bytes is still caught by the manifest SHA-256.
        var forgedCrc = ModPkgRawEntry.Stored(payloadName, flipped);
        cases.Add(("tampered payload with recomputed CRC", new() { ModPkgRawEntry.Stored(manifestName, manifestBytes), forgedCrc }));

        // CRC left at the original value while bytes are tampered.
        var staleCrc = ModPkgRawEntry.Stored(payloadName, flipped);
        staleCrc.Crc = ModPkgCrc32(content);
        cases.Add(("tampered payload with stale CRC", new() { ModPkgRawEntry.Stored(manifestName, manifestBytes), staleCrc }));

        for (int i = 0; i < cases.Count; i++)
        {
            string pkg = sb.WritePackage($"tamper-{i:D2}", ModPkgBuildRawZip(cases[i].Entries));
            ModPkgOutcome outcome = ModPkgRunPipeline(sb, pkg, cases[i].Label, legit);
            Assert.True(outcome == ModPkgOutcome.Rejected, $"'{cases[i].Label}' must not be applied.");

            ModPatchSimulationReport sim = ModPatchManager.SimulateApply(
                pkg,
                sb.Target,
                new ModPatchApplyOptions(BackupRootDirectory: sb.Backup, AutoDetectTargetUnityVersion: false));
            Assert.False(sim.CanApply, $"'{cases[i].Label}' simulation must report CanApply=false.");
        }
    }

    [Fact]
    public void ModPkg_ForgedZipHeadersAndCentralDirectories_FailClosed()
    {
        using var sb = new ModPkgSandbox();
        sb.CaptureBaseline();
        byte[] content = ModPkgRawContent();
        var legit = new Dictionary<string, byte[]>(SafePathValidator.PathComparer) { [ModPkgRawPayloadPath] = content };

        var mustReject = new List<(string Label, byte[] Bytes)>();

        List<ModPkgRawEntry> Fresh() => ModPkgLegitRawEntries(content, deflate: false);
        void AddPayloadForge(string label, Action<ModPkgRawEntry> forge)
        {
            var entries = Fresh();
            forge(entries[1]);
            mustReject.Add((label, ModPkgBuildRawZip(entries)));
        }

        AddPayloadForge("zip64 negative sizes", e =>
        {
            e.CompressedSize32 = 0xFFFFFFFFu;
            e.UncompressedSize32 = 0xFFFFFFFFu;
            e.CentralExtra = ModPkgZip64Extra(ulong.MaxValue, ulong.MaxValue);
        });
        AddPayloadForge("zip64 long.MaxValue uncompressed", e =>
        {
            e.UncompressedSize32 = 0xFFFFFFFFu;
            e.CentralExtra = ModPkgZip64Extra(long.MaxValue);
        });
        AddPayloadForge("zip64 long.MaxValue both sizes", e =>
        {
            e.CompressedSize32 = 0xFFFFFFFFu;
            e.UncompressedSize32 = 0xFFFFFFFFu;
            e.CentralExtra = ModPkgZip64Extra(long.MaxValue, long.MaxValue);
        });
        AddPayloadForge("zip64 compressed long.MaxValue with true uncompressed", e =>
        {
            e.CompressedSize32 = 0xFFFFFFFFu;
            e.CentralExtra = ModPkgZip64Extra(long.MaxValue);
        });
        AddPayloadForge("zip64 overflowing local header offset", e =>
        {
            e.LocalHeaderOffset32 = 0xFFFFFFFFu;
            e.CentralExtra = ModPkgZip64Extra(long.MaxValue - 5);
        });
        AddPayloadForge("zip64 negative local header offset", e =>
        {
            e.LocalHeaderOffset32 = 0xFFFFFFFFu;
            e.CentralExtra = ModPkgZip64Extra(0xFFFFFFFFFFFFFFF0UL);
        });
        AddPayloadForge("zip64 truncated extra field", e =>
        {
            e.UncompressedSize32 = 0xFFFFFFFFu;
            e.CentralExtra = new byte[] { 0x01, 0x00, 0x10, 0x00, 0xFF, 0xFF };
        });
        AddPayloadForge("local header offset beyond file", e => e.LocalHeaderOffset32 = 0x7FFFFFF0u);
        AddPayloadForge("local header offset points at manifest", e => e.LocalHeaderOffset32 = 0);
        AddPayloadForge("wrong central CRC", e => e.Crc ^= 0xA5A5A5A5u);
        AddPayloadForge("wrong local CRC", e => e.LocalCrc = e.Crc ^ 1u);
        AddPayloadForge("local method disagrees", e => e.LocalMethod = 8);
        AddPayloadForge("stored size mismatch", e => e.UncompressedSize32 = (uint)content.Length + 1);
        AddPayloadForge("declared smaller than stored", e =>
        {
            e.CompressedSize32 = (uint)content.Length - 100;
            e.UncompressedSize32 = (uint)content.Length - 100;
        });
        AddPayloadForge("declared zero bytes", e =>
        {
            e.CompressedSize32 = 0;
            e.UncompressedSize32 = 0;
        });
        AddPayloadForge("huge local name length", e => e.LocalNameLength = 0xFFFF);
        AddPayloadForge("unsupported method 12", e => e.Method = 12);
        AddPayloadForge("unsupported method 99", e => e.Method = 99);
        AddPayloadForge("deflate method on garbage", e => e.Method = 8);

        // Deflate bomb: declared tiny, actually large.
        {
            var entries = Fresh();
            byte[] zeros = new byte[8 * 1024 * 1024];
            var bomb = ModPkgRawEntry.Deflated(Encoding.UTF8.GetBytes("files/Mods/bomb.dat"), zeros);
            bomb.UncompressedSize32 = 100;
            bomb.Crc = ModPkgCrc32(zeros.AsSpan(0, 100));
            entries.Add(bomb);
            mustReject.Add(("deflate bomb with forged size", ModPkgBuildRawZip(entries)));
        }

        // Invalid UTF-8 and NUL bytes directly in entry names.
        {
            var entries = Fresh();
            entries.Add(ModPkgRawEntry.Stored(new byte[] { (byte)'f', (byte)'i', (byte)'l', (byte)'e', (byte)'s', (byte)'/', 0xFF, 0xFE, 0x00, (byte)'x' }, new byte[] { 1 }));
            mustReject.Add(("invalid utf8 entry name", ModPkgBuildRawZip(entries)));
        }
        {
            var entries = Fresh();
            entries.Add(ModPkgRawEntry.Stored(Array.Empty<byte>(), new byte[] { 1 }));
            mustReject.Add(("empty entry name", ModPkgBuildRawZip(entries)));
        }
        string deepName = string.Join('/', Enumerable.Repeat("d", 2000)) + "/" + new string('n', 400);
        {
            byte[] deepPayload = Encoding.UTF8.GetBytes("deep");
            string deepManifest = ModPkgManifestJson("[" + ModPkgAddEntryJson(JsonSerializer.Serialize(deepName), ModPkgSha(deepPayload), deepPayload.Length.ToString()) + "]");
            var entries = new List<ModPkgRawEntry>
            {
                ModPkgRawEntry.Stored(Encoding.UTF8.GetBytes(ModPatchPackage.ManifestFileName), Encoding.UTF8.GetBytes(deepManifest)),
                ModPkgRawEntry.Stored(Encoding.UTF8.GetBytes("files/" + deepName), deepPayload),
            };
            mustReject.Add(("manifest entry with over-long segment under a very deep tree", ModPkgBuildRawZip(entries)));
        }

        // EOCD / central directory forgeries.
        byte[] valid = ModPkgBuildRawZip(Fresh());
        int eocd = valid.Length - 22;
        mustReject.Add(("eocd entry count too large", ModPkgPatch(valid, eocd + 8, 0xFF, 0xFF, 0xFF, 0xFF)));
        mustReject.Add(("eocd entry count zero", ModPkgPatch(valid, eocd + 8, 0, 0, 0, 0)));
        mustReject.Add(("eocd cd offset beyond file", ModPkgPatchUInt32(valid, eocd + 16, 0x7FFFFFFFu)));
        mustReject.Add(("eocd cd offset max", ModPkgPatchUInt32(valid, eocd + 16, 0xFFFFFFFFu)));
        mustReject.Add(("eocd cd size max", ModPkgPatchUInt32(valid, eocd + 12, 0xFFFFFFFFu)));
        mustReject.Add(("eocd cd size zero", ModPkgPatchUInt32(valid, eocd + 12, 0u)));
        mustReject.Add(("eocd comment length overrun", ModPkgPatch(valid, eocd + 20, 0xFF, 0xFF)));
        mustReject.Add(("eocd only", valid.AsSpan(eocd).ToArray()));
        mustReject.Add(("empty file", Array.Empty<byte>()));
        mustReject.Add(("21 bytes", new byte[21]));
        mustReject.Add(("random 4 KiB", ModPkgRandomBytes(4096, 99)));
        {
            byte[] locator = new byte[20];
            locator[0] = 0x50; locator[1] = 0x4B; locator[2] = 0x06; locator[3] = 0x07;
            ModPkgWriteUInt64(locator, 8, 0x7FFFFFFFFFFFFFFFUL);
            mustReject.Add(("zip64 locator out of bounds", valid.Take(eocd).Concat(locator).Concat(valid.Skip(eocd)).ToArray()));

            byte[] locatorZero = (byte[])locator.Clone();
            ModPkgWriteUInt64(locatorZero, 8, 0UL);
            mustReject.Add(("zip64 locator pointing at local header", valid.Take(eocd).Concat(locatorZero).Concat(valid.Skip(eocd)).ToArray()));

            byte[] tiny = new byte[20 + 22];
            Buffer.BlockCopy(locatorZero, 0, tiny, 0, 20);
            tiny[20] = 0x50; tiny[21] = 0x4B; tiny[22] = 0x05; tiny[23] = 0x06;
            mustReject.Add(("zip64 locator in sub-56-byte file", tiny));

            byte[] tinyHighBit = (byte[])tiny.Clone();
            ModPkgWriteUInt64(tinyHighBit, 8, 0x8000000000000000UL);
            mustReject.Add(("zip64 high-bit locator in sub-56-byte file", tinyHighBit));
        }

        for (int i = 0; i < mustReject.Count; i++)
        {
            string pkg = sb.WritePackage($"forged-{i:D3}", mustReject[i].Bytes);
            ModPkgOutcome outcome = ModPkgRunPipeline(sb, pkg, mustReject[i].Label, legit);
            Assert.True(outcome == ModPkgOutcome.Rejected, $"Forged package '{mustReject[i].Label}' must not be applied.");
            File.Delete(pkg);
        }

        // Header oddities that do not alter the verified bytes may be accepted, but only with legitimate content.
        var encrypted = Fresh();
        encrypted[1].Flags = 0x0001;
        var descriptorFlag = Fresh();
        descriptorFlag[1].Flags = 0x0008;
        var deepExtra = Fresh();
        deepExtra.Add(ModPkgRawEntry.Stored(Encoding.UTF8.GetBytes("files/" + deepName), new byte[] { 1 }));
        var either = new List<(string Label, byte[] Bytes)>
        {
            ("encrypted flag on plain payload", ModPkgBuildRawZip(encrypted)),
            ("data descriptor flag without descriptor", ModPkgBuildRawZip(descriptorFlag)),
            ("unreferenced extra entry with very deep valid path", ModPkgBuildRawZip(deepExtra)),
        };
        for (int i = 0; i < either.Count; i++)
        {
            string pkg = sb.WritePackage($"oddity-{i:D2}", either[i].Bytes);
            ModPkgRunPipeline(sb, pkg, either[i].Label, legit);
            File.Delete(pkg);
        }

        // Nested TAR edge cases when caller allows nested archive depth 1: truncated GNU LongLink and base-256 long.MaxValue size.
        var allowNested = new ModPatchSafetyLimits(MaxNestedArchiveDepth: 1);
        byte[] truncatedLongLinkTar = ModPkgBuildSingleHeaderTar("longlink", (byte)'L', base256Size: null, octalSize: 64, payloadBytes: new byte[10]);
        byte[] hugeBase256Tar = ModPkgBuildSingleHeaderTar("huge.dat", (byte)'0', base256Size: new byte[] { 0x80, 0x00, 0x00, 0x00, 0x7F, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF }, octalSize: 0, payloadBytes: Array.Empty<byte>());
        foreach (var (tarLabel, tarBytes) in new[] { ("truncated-tar-longlink", truncatedLongLinkTar), ("tar-base256-longmax", hugeBase256Tar) })
        {
            string tarRel = "Mods/" + tarLabel + ".tar";
            string tarManifest = ModPkgManifestJson("[" + ModPkgAddEntryJson(JsonSerializer.Serialize(tarRel), ModPkgSha(tarBytes), tarBytes.Length.ToString()) + "]");
            var tarEntries = new List<ModPkgRawEntry>
            {
                ModPkgRawEntry.Stored(Encoding.UTF8.GetBytes(ModPatchPackage.ManifestFileName), Encoding.UTF8.GetBytes(tarManifest)),
                ModPkgRawEntry.Stored(Encoding.UTF8.GetBytes("files/" + tarRel), tarBytes),
            };
            string tarPkg = sb.WritePackage(tarLabel, ModPkgBuildRawZip(tarEntries));
            ModPatchSafetyReport tarReport = ModPatchPackage.InspectPackageSafety(tarPkg, allowNested);
            Assert.False(tarReport.IsSafe, $"Nested TAR case '{tarLabel}' must report IsSafe=false.");
            ModPkgOutcome tarOutcome = ModPkgRunPipeline(sb, tarPkg, tarLabel, legitPayloads: null, limits: allowNested);
            Assert.Equal(ModPkgOutcome.Rejected, tarOutcome);
            File.Delete(tarPkg);
        }
    }

    [Fact]
    public void ModPkg_RealDirectorySymlinkInTarget_BlocksApplyWithoutWritingOutside()
    {
        using var sb = new ModPkgSandbox();
        byte[] content = ModPkgRawContent();
        string outside = Path.Combine(sb.Root, "outside");
        Directory.CreateDirectory(outside);

        string manifest = ModPkgManifestJson("[" + ModPkgAddEntryJson(JsonSerializer.Serialize("Linked/escaped.dat"), ModPkgSha(content), content.Length.ToString()) + "]");
        var entries = new List<ModPkgRawEntry>
        {
            ModPkgRawEntry.Stored(Encoding.UTF8.GetBytes(ModPatchPackage.ManifestFileName), Encoding.UTF8.GetBytes(manifest)),
            ModPkgRawEntry.Stored(Encoding.UTF8.GetBytes("files/Linked/escaped.dat"), content),
        };
        string pkg = sb.WritePackage("symlink-target", ModPkgBuildRawZip(entries));

        string linkPath = Path.Combine(sb.Target, "Linked");
        try
        {
            Directory.CreateSymbolicLink(linkPath, outside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return;
        }

        sb.CaptureBaseline();
        ModPkgInvoke("symlink/simulate", () => ModPatchManager.SimulateApply(pkg, sb.Target, new ModPatchApplyOptions(BackupRootDirectory: sb.Backup, AutoDetectTargetUnityVersion: false)));
        ModApplyResult? applied = ModPkgInvoke("symlink/apply", () => ModPatchManager.Apply(pkg, sb.Target, sb.Backup, allowOriginalHashMismatch: false));

        Assert.Null(applied);
        Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
        sb.AssertNoWritesOutsideAllowedAreas("symlink apply");
        Assert.False(SafePathValidator.TryResolveSafeOutputPath(sb.Target, "Linked/escaped.dat", out _, out _));
    }

    // ------------------------------------------------------------------
    // SafePathValidator property tests
    // ------------------------------------------------------------------

    [Fact]
    public void ModPkg_SafePath_RejectsTraversalInjectionAndDeviceVectors()
    {
        string root = Path.Combine(Path.GetTempPath(), "modpkg-safepath-" + Guid.NewGuid().ToString("N")[..8]);
        string[] vectors =
        {
            "", " ", "\t", ".", "..", "...", "./a", "a/.", "a/..", "../x", "a/../../x", "a/b/../../../x", "..\\x", "a\\..\\..\\x",
            "a/./b", "a//b", "a/", "a\\", "/", "\\", "/etc/passwd", "\\x", "\\\\x", "C:\\x", "C:/x", "C:x", "C:", "c:foo\\bar",
            "\\\\server\\share\\x", "//server/share/x", "\\\\?\\C:\\x", "\\\\.\\COM1", "//?/C:/x", "//./pipe/x", "\\??\\C:\\x",
            "a\0b", "\0", "a\u0001", "a\u001f", "\u007f", "a\nb", "a/\tb", "a\rb",
            " a", "a ", "a/ b", "a /b", "a.", "a/b.", "a/b..", ". .", "a/ ./b",
            "CON", "con", "Con", "con.txt", "Con.tar.gz", "CON ", "CON .txt", "NUL", "nul.txt", "PRN", "prn.log", "AUX", "aux.json",
            "COM1", "com9.log", "COM5.tar", "LPT1", "LPT9", "lpt5.dat", "a/CON/b", "a/aux.json", "a/b/nul",
            "COM\u00B9", "lpt\u00B2.txt", "Com\u00B3.log",
            "a<b", "a>b", "a|b", "a?b", "a*b", "a\"b", "a:b", "file.txt:stream", "file.txt::$DATA",
        };

        foreach (string vector in vectors)
        {
            string label = ModPkgPrintable(vector);
            Assert.False(SafePathValidator.TryNormalizeRelativePath(vector, out _, out string? error), $"'{label}' must be rejected.");
            Assert.False(string.IsNullOrEmpty(error), $"'{label}' must report an error.");
            Assert.False(SafePathValidator.TryResolveSafeOutputPath(root, vector, out string resolved, out _), $"'{label}' must not resolve.");
            Assert.Equal(string.Empty, resolved);
            Assert.Throws<InvalidDataException>(() => SafePathValidator.NormalizeRelativePath(vector));
            Assert.Throws<InvalidDataException>(() => SafePathValidator.ResolveSafeOutputPath(root, vector));
        }

        Assert.False(SafePathValidator.TryNormalizeRelativePath(null, out _, out _));
        Assert.Throws<InvalidDataException>(() => SafePathValidator.NormalizeRelativePath(null));
    }

    [Fact]
    public void ModPkg_SafePath_DeviceNameClassification()
    {
        string[] reserved =
        {
            "CON", "con", "PRN", "AUX", "NUL", "nul", "COM1", "com9", "LPT1", "lpt9", "con.txt", "NUL.tar.gz", "COM1 ", "COM1 .txt",
            "LPT9.bin", "aux .json", "COM\u00B9", "LPT\u00B2", "com\u00B3.txt",
        };
        string[] notReserved =
        {
            "", " ", "CONSOLE", "CONx", "xCON", "COM10", "LPT", "COM", "LPT10", "CO", "NULL", "AUXILIARY", "con_", "_con", "COMA", "COM\u00B4",
            "a.CON", "readme.txt",
        };

        foreach (string name in reserved)
        {
            Assert.True(SafePathValidator.IsWindowsReservedDeviceName(name), $"'{ModPkgPrintable(name)}' must be reserved.");
        }
        foreach (string name in notReserved)
        {
            Assert.False(SafePathValidator.IsWindowsReservedDeviceName(name), $"'{ModPkgPrintable(name)}' must not be reserved.");
        }
        Assert.False(SafePathValidator.IsWindowsReservedDeviceName(null));
    }

    [Fact]
    public void ModPkg_SafePath_AcceptedPathsResolveInsideRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "modpkg-safepath-" + Guid.NewGuid().ToString("N")[..8]);
        string[] accepted =
        {
            "a", "a/b/c.txt", "Data/level0.bin", "CONSOLE.txt", "COM10", "LPT", "xCON", "con_", ".hidden", "a..b", "a/.b", "..a",
            "a b/c d", "\u00FCn\u00EFc\u00F6d\u00E9/\u6587\u4EF6.txt", "a\\b\\c.txt", "Mods/raw.dat", "a/b/c/d/e/f/g/h/i/j.bin",
        };

        foreach (string path in accepted)
        {
            Assert.True(SafePathValidator.TryNormalizeRelativePath(path, out string normalized, out string? error), $"'{path}' should be accepted: {error}");
            Assert.DoesNotContain('\\', normalized);
            Assert.True(SafePathValidator.TryResolveSafeOutputPath(root, path, out string resolved, out error), $"'{path}' should resolve: {error}");
            ModPkgAssertInside(root, resolved, path);
        }
    }

    [Fact]
    public void ModPkg_SafePath_SeededRandomStrings_NeverThrowAndNeverEscape()
    {
        string root = Path.Combine(Path.GetTempPath(), "modpkg-safepath-" + Guid.NewGuid().ToString("N")[..8]);
        string[] alphabet =
        {
            "a", "b", "Z", "C", "O", "N", "L", "P", "T", "1", "9", "0", ".", "..", "/", "\\", ":", " ", "\0", "\u0001", "\u007f",
            "?", "*", "<", "|", "\"", "~", "\u00E9", "\u202E", "\uFF0F", "\u2215", "\u00B9", "con", "nul", "com1", "lpt2",
            "\\\\?\\", "\\\\.\\", "//", "C:", "$", "%2e%2e", "\uFEFF", "\u3000",
        };
        var rng = new Random(0xC0FFEE);
        int acceptedCount = 0;

        for (int i = 0; i < 6000; i++)
        {
            var sbuilder = new StringBuilder();
            int parts = rng.Next(1, 12);
            for (int p = 0; p < parts; p++)
            {
                sbuilder.Append(alphabet[rng.Next(alphabet.Length)]);
            }
            string candidate = sbuilder.ToString();
            string label = ModPkgPrintable(candidate);

            bool ok;
            string normalized;
            try
            {
                ok = SafePathValidator.TryNormalizeRelativePath(candidate, out normalized, out _);
                _ = SafePathValidator.IsWindowsReservedDeviceName(candidate);
            }
            catch (Exception ex)
            {
                Assert.Fail($"TryNormalizeRelativePath threw {ex.GetType().Name} for '{label}': {ex.Message}");
                return;
            }

            bool resolvedOk;
            string resolved;
            try
            {
                resolvedOk = SafePathValidator.TryResolveSafeOutputPath(root, candidate, out resolved, out _);
            }
            catch (Exception ex)
            {
                Assert.Fail($"TryResolveSafeOutputPath threw {ex.GetType().Name} for '{label}': {ex.Message}");
                return;
            }

            Assert.True(ok == resolvedOk, $"Normalization and resolution disagree for '{label}'.");
            if (!ok)
            {
                continue;
            }

            acceptedCount++;
            string[] segments = normalized.Split('/');
            foreach (string segment in segments)
            {
                Assert.False(segment.Length == 0 || segment == "." || segment == "..", $"'{label}' produced unsafe segment '{segment}'.");
                bool hasForbiddenChar = segment.Any(static c => c < 0x20 || c == 0x7F || c == ':' || c == '\\');
                Assert.False(hasForbiddenChar, $"'{label}' produced segment with forbidden characters.");
                Assert.False(SafePathValidator.IsWindowsReservedDeviceName(segment), $"'{label}' produced device-name segment '{segment}'.");
                Assert.Equal(segment.Trim(), segment);
                Assert.False(segment.EndsWith('.'), $"'{label}' produced trailing-dot segment.");
            }
            ModPkgAssertInside(root, resolved, label);
            Assert.Equal(Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar))), resolved);
        }

        Assert.True(acceptedCount > 50, $"Random corpus should exercise accepted paths (accepted {acceptedCount}).");
    }

    [Fact]
    public void ModPkg_SafePath_RootContainmentAndSiblingPrefix()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "modpkg-contain-" + Guid.NewGuid().ToString("N")[..8]);
        string root = Path.Combine(baseDir, "root");
        string sep = Path.DirectorySeparatorChar.ToString();

        Assert.False(SafePathValidator.IsPathWithinRoot(root, root + "2"));
        Assert.False(SafePathValidator.IsPathWithinRoot(root, Path.Combine(root + "2", "x")));
        Assert.False(SafePathValidator.IsPathWithinRoot(root, root + "-sibling" + sep + "x"));
        Assert.False(SafePathValidator.IsPathWithinRoot(root, Path.Combine(root, "..", "root2", "x")));
        Assert.False(SafePathValidator.IsPathWithinRoot(root, Path.Combine(root, "a", "..", "..", "x")));
        Assert.False(SafePathValidator.IsPathWithinRoot(root, baseDir));
        Assert.False(SafePathValidator.IsPathWithinRoot(root, root));
        Assert.False(SafePathValidator.IsPathWithinRoot(root, root + sep));
        Assert.True(SafePathValidator.IsPathWithinRoot(root, root, allowEqualToRoot: true));
        Assert.True(SafePathValidator.IsPathWithinRoot(root, Path.Combine(root, "x")));
        Assert.True(SafePathValidator.IsPathWithinRoot(root + sep, Path.Combine(root, "x", "y")));
        Assert.True(SafePathValidator.IsPathWithinRoot(root, Path.Combine(root, "a", "..", "x")));
        Assert.False(SafePathValidator.IsPathWithinRoot(root, Path.Combine(root, "x\0y")));
        Assert.False(SafePathValidator.IsPathWithinRoot(root, "   "));
        Assert.False(SafePathValidator.IsPathWithinRoot("", Path.Combine(root, "x")));
        Assert.False(SafePathValidator.IsPathWithinRoot(root, Path.Combine(root.ToUpperInvariant(), "x"), caseSensitive: true));
        Assert.True(SafePathValidator.IsPathWithinRoot(root, Path.Combine(root.ToUpperInvariant(), "x"), caseSensitive: false));

        Assert.False(SafePathValidator.TryResolveSafeOutputPath("", "x", out _, out _));
        Assert.False(SafePathValidator.TryResolveSafeOutputPath(root + "\0", "x", out _, out _));
        Assert.Throws<ArgumentException>(() => SafePathValidator.ResolveSafeOutputPath(" ", "x"));
        Assert.True(SafePathValidator.TryResolveSafeOutputPath(root + sep, "x/y.txt", out string resolved, out _));
        ModPkgAssertInside(root, resolved, "x/y.txt");
    }

    [Fact]
    public void ModPkg_SafePath_SimulatedSymlinkEscapesAreBlocked()
    {
        string root = Path.Combine(Path.GetTempPath(), "modpkg-links-" + Guid.NewGuid().ToString("N")[..8]);
        string fsRoot = Path.GetPathRoot(root)!;
        string outsideAbs = Path.Combine(fsRoot, "modpkg-outside-" + Guid.NewGuid().ToString("N")[..8]);
        string sep = Path.DirectorySeparatorChar.ToString();
        string R(params string[] parts) => Path.Combine(new[] { root }.Concat(parts).ToArray());

        var cases = new List<(string Label, Dictionary<string, SymlinkProbeResult> Links, string Target, bool Expected)>
        {
            ("absolute escape", ModPkgLinks((R("a"), outsideAbs)), R("a", "f.txt"), false),
            ("absolute sibling-prefix escape", ModPkgLinks((R("a"), root + "2")), R("a", "f.txt"), false),
            ("absolute escape with dot-dot", ModPkgLinks((R("a"), root + sep + ".." + sep + "out")), R("a", "f.txt"), false),
            ("relative escape", ModPkgLinks((R("a"), "../../outside")), R("a", "f.txt"), false),
            ("relative escape from nested", ModPkgLinks((R("x", "y", "a"), "../../../z")), R("x", "y", "a", "f.txt"), false),
            ("relative stays inside", ModPkgLinks((R("x", "y", "a"), "../../z")), R("x", "y", "a", "f.txt"), true),
            ("chain inside", ModPkgLinks((R("a"), "b"), (R("b"), "c/d")), R("a", "f.txt"), true),
            ("chain escaping at the end", ModPkgLinks((R("a"), "b"), (R("b"), "../out")), R("a", "f.txt"), false),
            ("intermediate dir link then escape", ModPkgLinks((R("dir"), "other"), (R("other", "sub"), "../../escape")), R("dir", "sub", "f.txt"), false),
            ("two-node loop", ModPkgLinks((R("a"), "b"), (R("b"), "a")), R("a", "f.txt"), false),
            ("self loop", ModPkgLinks((R("a"), "a")), R("a", "f.txt"), false),
            ("dot loop", ModPkgLinks((R("a"), "./a")), R("a", "f.txt"), false),
            ("absolute inside", ModPkgLinks((R("a"), R("real"))), R("a", "f.txt"), true),
            ("link to root", ModPkgLinks((R("a"), root)), R("a", "f.txt"), true),
            ("link to dot", ModPkgLinks((R("a"), ".")), R("a", "f.txt"), true),
            ("link to parent from root level", ModPkgLinks((R("a"), "..")), R("a", "f.txt"), false),
            ("final component link escape", ModPkgLinks((R("f.txt"), outsideAbs)), R("f.txt"), false),
            ("final component relative escape", ModPkgLinks((R("d", "f.txt"), "../../x")), R("d", "f.txt"), false),
            ("UNC target", ModPkgLinks((R("a"), "\\\\server\\share\\x")), R("a", "f.txt"), false),
            ("forward UNC target", ModPkgLinks((R("a"), "//server/share/x")), R("a", "f.txt"), false),
            ("extended prefix target", ModPkgLinks((R("a"), "\\\\?\\C:\\x")), R("a", "f.txt"), false),
            ("empty target", ModPkgLinks((R("a"), "")), R("a", "f.txt"), false),
            ("whitespace target", ModPkgLinks((R("a"), "   ")), R("a", "f.txt"), false),
            ("control char target", ModPkgLinks((R("a"), "b\0c")), R("a", "f.txt"), false),
            ("lexical escape without links", ModPkgLinks(), R("..", "x"), false),
            ("lexical sibling without links", ModPkgLinks(), root + "2" + sep + "x", false),
            ("plain inside without links", ModPkgLinks(), R("a", "b", "c"), true),
            ("root itself", ModPkgLinks(), root, false),
        };

        var longChain = new List<(string, string)>();
        for (int i = 0; i < 40; i++)
        {
            longChain.Add((R("l" + i), "l" + (i + 1)));
        }
        cases.Add(("chain longer than hop budget", ModPkgLinks(longChain.ToArray()), R("l0", "f.txt"), false));
        var shortChain = new List<(string, string)>();
        for (int i = 0; i < 10; i++)
        {
            shortChain.Add((R("s" + i), "s" + (i + 1)));
        }
        cases.Add(("chain within hop budget", ModPkgLinks(shortChain.ToArray()), R("s0", "f.txt"), true));

        if (OperatingSystem.IsWindows())
        {
            cases.Add(("drive-relative target", ModPkgLinks((R("a"), "C:foo")), R("a", "f.txt"), false));
            cases.Add(("rooted unqualified target", ModPkgLinks((R("a"), "\\Windows")), R("a", "f.txt"), false));
        }

        foreach (var (label, links, target, expected) in cases)
        {
            SymlinkProbeResult Probe(string path) =>
                links.TryGetValue(path, out SymlinkProbeResult result) ? result : new SymlinkProbeResult(Exists: false, IsLink: false, ResolvedTargetPath: null);

            bool actual = SafePathValidator.TryValidateTargetWithinRoot(root, target, out string? error, Probe);
            Assert.True(expected == actual, $"Link case '{label}': expected {expected}, got {actual} ({error}).");
            if (!actual)
            {
                Assert.False(string.IsNullOrEmpty(error), $"Link case '{label}' must report an error.");
                Assert.Throws<InvalidDataException>(() => SafePathValidator.ValidateTargetWithinRoot(root, target, Probe));
            }
        }

        Assert.True(SafePathValidator.TryValidateTargetWithinRoot(root, root, out _, static _ => default, allowEqualToRoot: true));
        Assert.False(SafePathValidator.TryValidateTargetWithinRoot(
            root,
            R("a", "f.txt"),
            out string? failedError,
            static _ => new SymlinkProbeResult(Exists: false, IsLink: true, ResolvedTargetPath: null, ResolutionFailed: true, FailureReason: "probe failure")));
        Assert.False(string.IsNullOrEmpty(failedError));
    }

    [Fact]
    public void ModPkg_SafePath_RealSymlinksAreValidatedWhenSupported()
    {
        using var sb = new ModPkgSandbox();
        string root = Path.Combine(sb.Root, "linkroot");
        string outside = Path.Combine(sb.Root, "linkoutside");
        string inside = Path.Combine(root, "real");
        Directory.CreateDirectory(inside);
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "secret");

        try
        {
            Directory.CreateSymbolicLink(Path.Combine(root, "escape"), outside);
            Directory.CreateSymbolicLink(Path.Combine(root, "internal"), inside);
            File.CreateSymbolicLink(Path.Combine(root, "file-escape.txt"), Path.Combine(outside, "secret.txt"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return;
        }

        Assert.False(SafePathValidator.TryResolveSafeOutputPath(root, "escape/new.txt", out _, out _));
        Assert.False(SafePathValidator.TryValidateNoSymlinkEscape(root, Path.Combine(root, "escape", "secret.txt"), out _));
        Assert.False(SafePathValidator.TryResolveSafeOutputPath(root, "file-escape.txt", out _, out _));
        Assert.Throws<InvalidDataException>(() => SafePathValidator.ValidateWritableOutputFilePath(Path.Combine(root, "file-escape.txt")));
        Assert.True(SafePathValidator.TryResolveSafeOutputPath(root, "internal/new.txt", out string resolved, out string? error), error);
        ModPkgAssertInside(root, resolved, "internal/new.txt");
        Assert.Equal("secret", File.ReadAllText(Path.Combine(outside, "secret.txt")));
    }

    // ------------------------------------------------------------------
    // Harness
    // ------------------------------------------------------------------

    private enum ModPkgOutcome
    {
        Rejected,
        Applied,
    }

    private sealed record ModPkgBaseline(string PackagePath, IReadOnlyDictionary<string, byte[]> Payloads, byte[] PackageBytes);

    private sealed class ModPkgSandbox : IDisposable
    {
        private Dictionary<string, string>? _outsideFiles;
        private HashSet<string>? _outsideDirectories;

        public ModPkgSandbox()
        {
            Root = Directory.CreateTempSubdirectory("as-modpkg-fuzz-").FullName;
            string deep = Path.Combine(Root, "l1", "l2", "l3");
            Pristine = Path.Combine(Root, "pristine");
            Target = Path.Combine(deep, "target");
            Backup = Path.Combine(deep, "backup");
            Packages = Path.Combine(Root, "packages");
            Staging = Path.Combine(Root, "staging");
            Directory.CreateDirectory(Pristine);
            Directory.CreateDirectory(Target);
            Directory.CreateDirectory(Backup);
            Directory.CreateDirectory(Packages);
            Directory.CreateDirectory(Staging);
        }

        public string Root { get; }
        public string Pristine { get; }
        public string Target { get; }
        public string Backup { get; }
        public string Packages { get; }
        public string Staging { get; }

        public void SeedTargetFile(string relativePath, byte[] bytes)
        {
            foreach (string dir in new[] { Pristine, Target })
            {
                string full = Path.Combine(dir, relativePath.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllBytes(full, bytes);
            }
        }

        public string WritePackage(string name, byte[] bytes)
        {
            string path = Path.Combine(Packages, name + ".asmod");
            File.WriteAllBytes(path, bytes);
            return path;
        }

        public void CaptureBaseline()
        {
            (_outsideFiles, _outsideDirectories) = SnapshotOutside();
        }

        public void AssertNoWritesOutsideAllowedAreas(string context)
        {
            Assert.NotNull(_outsideFiles);
            var (files, dirs) = SnapshotOutside();
            foreach (var kvp in files)
            {
                Assert.True(_outsideFiles!.TryGetValue(kvp.Key, out string? before), $"{context}: unexpected file created outside sandbox areas: '{kvp.Key}'.");
                Assert.True(before == kvp.Value, $"{context}: file outside sandbox areas was modified: '{kvp.Key}'.");
            }
            foreach (string removed in _outsideFiles!.Keys.Where(k => !files.ContainsKey(k)))
            {
                Assert.Fail($"{context}: file outside sandbox areas was removed: '{removed}'.");
            }
            foreach (string dir in dirs)
            {
                Assert.True(_outsideDirectories!.Contains(dir), $"{context}: unexpected directory created outside sandbox areas: '{dir}'.");
            }
        }

        public void AssertTargetMatchesPristine(string context)
        {
            Dictionary<string, string> expected = HashTree(Pristine);
            Dictionary<string, string> actual = HashTree(Target);
            Assert.True(
                expected.Count == actual.Count && expected.All(kvp => actual.TryGetValue(kvp.Key, out string? v) && v == kvp.Value),
                $"{context}: target directory differs from pristine copy after a rejected apply. Expected [{string.Join(", ", expected.Keys)}], actual [{string.Join(", ", actual.Keys)}].");
            Assert.True(!Directory.EnumerateFiles(Backup, "*", SearchOption.AllDirectories).Any(), $"{context}: rejected apply left files in the backup directory.");
        }

        public void ResetTarget()
        {
            Directory.Delete(Target, recursive: true);
            Directory.CreateDirectory(Target);
            foreach (string file in Directory.EnumerateFiles(Pristine, "*", SearchOption.AllDirectories))
            {
                string dest = Path.Combine(Target, Path.GetRelativePath(Pristine, file));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest);
            }
            Directory.Delete(Backup, recursive: true);
            Directory.CreateDirectory(Backup);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        private bool IsAllowedArea(string path)
        {
            StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (string area in new[] { Target, Backup, Packages })
            {
                if (string.Equals(path, area, cmp) || path.StartsWith(area + Path.DirectorySeparatorChar, cmp))
                {
                    return true;
                }
            }
            return false;
        }

        private (Dictionary<string, string> Files, HashSet<string> Dirs) SnapshotOutside()
        {
            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            var dirs = new HashSet<string>(StringComparer.Ordinal);
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
            foreach (string dir in Directory.EnumerateDirectories(Root, "*", options))
            {
                if (!IsAllowedArea(dir))
                {
                    dirs.Add(dir);
                }
            }
            foreach (string file in Directory.EnumerateFiles(Root, "*", options))
            {
                if (!IsAllowedArea(file))
                {
                    files[file] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));
                }
            }
            return (files, dirs);
        }

        private static Dictionary<string, string> HashTree(string dir)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                map[Path.GetRelativePath(dir, file).Replace('\\', '/')] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));
            }
            return map;
        }
    }

    private sealed class ModPkgRawEntry
    {
        private ModPkgRawEntry(byte[] nameBytes, byte[] data, ushort method, uint crc, uint uncompressedLength)
        {
            NameBytes = nameBytes;
            Data = data;
            Method = method;
            Crc = crc;
            CompressedSize32 = (uint)data.Length;
            UncompressedSize32 = uncompressedLength;
        }

        public byte[] NameBytes { get; }
        public byte[] Data { get; }
        public ushort Method { get; set; }
        public ushort? LocalMethod { get; set; }
        public ushort Flags { get; set; }
        public uint Crc { get; set; }
        public uint? LocalCrc { get; set; }
        public uint CompressedSize32 { get; set; }
        public uint UncompressedSize32 { get; set; }
        public uint? LocalHeaderOffset32 { get; set; }
        public ushort? LocalNameLength { get; set; }
        public byte[]? CentralExtra { get; set; }
        public ushort VersionMadeBy { get; set; } = 20;
        public uint ExternalAttributes { get; set; }

        public static ModPkgRawEntry Stored(byte[] nameBytes, byte[] content) =>
            new(nameBytes, content, 0, ModPkgCrc32(content), (uint)content.Length);

        public static ModPkgRawEntry Deflated(byte[] nameBytes, byte[] content) =>
            new(nameBytes, ModPkgDeflate(content), 8, ModPkgCrc32(content), (uint)content.Length);
    }

    private static ModPkgOutcome ModPkgRunPipeline(
        ModPkgSandbox sb,
        string packagePath,
        string context,
        IReadOnlyDictionary<string, byte[]>? legitPayloads,
        ModPatchSafetyLimits? limits = null)
    {
        ModPatchSafetyReport? report = ModPkgInvoke($"{context} / InspectPackageSafety", () => ModPatchPackage.InspectPackageSafety(packagePath, limits));
        ModPkgInvoke($"{context} / ReadManifest", () => ModPatchPackage.ReadManifest(packagePath, limits));

        var options = new ModPatchApplyOptions(BackupRootDirectory: sb.Backup, SafetyLimits: limits, AutoDetectTargetUnityVersion: false);
        ModPatchSimulationReport? sim = ModPkgInvoke($"{context} / SimulateApply", () => ModPatchManager.SimulateApply(packagePath, sb.Target, options));
        if (report != null && sim != null && !report.IsSafe)
        {
            Assert.False(sim.CanApply, $"{context}: unsafe package simulated as applicable.");
        }
        if (sim != null)
        {
            _ = sim.ToSummaryString();
        }
        sb.AssertNoWritesOutsideAllowedAreas($"{context} (simulate)");

        ModApplyResult? applied = ModPkgInvoke($"{context} / Apply", () => ModPatchManager.Apply(packagePath, sb.Target, sb.Backup, options));
        sb.AssertNoWritesOutsideAllowedAreas($"{context} (apply)");

        if (applied == null)
        {
            sb.AssertTargetMatchesPristine(context);
            return ModPkgOutcome.Rejected;
        }

        Assert.True(report?.IsSafe == true, $"{context}: package applied although InspectPackageSafety did not report it safe.");
        Assert.True(sim?.CanApply == true, $"{context}: package applied although SimulateApply reported CanApply=false.");
        foreach (var entry in applied.Manifest.Entries)
        {
            Assert.True(SafePathValidator.TryResolveSafeOutputPath(sb.Target, entry.RelativePath, out string targetFile, out string? error), $"{context}: applied entry path unsafe: {error}");
            byte[] written = File.ReadAllBytes(targetFile);
            Assert.Equal(entry.PatchedSha256, ModPkgSha(written));
            if (legitPayloads != null)
            {
                Assert.True(legitPayloads.TryGetValue(entry.RelativePath, out byte[]? expected), $"{context}: applied unexpected entry '{entry.RelativePath}'.");
                Assert.True(expected!.AsSpan().SequenceEqual(written), $"{context}: applied content for '{entry.RelativePath}' differs from the legitimate payload.");
            }
        }

        sb.ResetTarget();
        return ModPkgOutcome.Applied;
    }

    private static T? ModPkgInvoke<T>(string context, Func<T> action)
        where T : class
    {
        try
        {
            return action();
        }
        catch (Exception ex) when (ModPkgIsControlledException(ex))
        {
            return null;
        }
        catch (Exception ex)
        {
            Assert.Fail($"{context}: uncontrolled {ex.GetType().FullName}: {ex}");
            return null;
        }
    }

    private static bool ModPkgIsControlledException(Exception ex) =>
        ex is InvalidDataException
            or IOException
            or JsonException
            or InvalidOperationException
            or ArgumentException
            or UnauthorizedAccessException
            or NotSupportedException;

    private static ModPkgBaseline ModPkgCreateBaseline(ModPkgSandbox sb, int seed)
    {
        var rng = new Random(seed);
        sb.SeedTargetFile("Data/level0.bin", ModPkgPayload(rng, 3000, "ORIGINAL-LEVEL"));
        sb.SeedTargetFile("Data/sub/config.txt", ModPkgPayload(rng, 700, "ORIGINAL-CONFIG"));

        var payloads = new Dictionary<string, byte[]>(SafePathValidator.PathComparer)
        {
            ["Data/level0.bin"] = ModPkgPayload(rng, 3100, "MODDED-LEVEL"),
            ["Data/sub/config.txt"] = ModPkgPayload(rng, 640, "MODDED-CONFIG"),
            ["Mods/extra/new.dat"] = ModPkgPayload(rng, 1500, "MODDED-ADDED"),
        };

        var staged = new List<ModPatchStagedFile>();
        int index = 0;
        foreach (var kvp in payloads)
        {
            string stagedPath = Path.Combine(sb.Staging, $"staged-{index++}.bin");
            File.WriteAllBytes(stagedPath, kvp.Value);
            staged.Add(new ModPatchStagedFile(kvp.Key, stagedPath));
        }

        string pkg = Path.Combine(sb.Packages, "baseline.asmod");
        ModPatchPackage.CreatePackage(sb.Target, staged, new ModPatchMetadata("fuzz.sample", "Fuzz Sample", "1.0.0"), pkg);
        byte[] bytes = File.ReadAllBytes(pkg);
        return new ModPkgBaseline(pkg, payloads, bytes);
    }

    private static byte[] ModPkgPayload(Random rng, int length, string header)
    {
        byte[] bytes = new byte[length];
        rng.NextBytes(bytes);
        byte[] prefix = Encoding.ASCII.GetBytes(header + "\n");
        Buffer.BlockCopy(prefix, 0, bytes, 0, prefix.Length);
        return bytes;
    }

    private static byte[] ModPkgRawContent() => ModPkgPayload(new Random(77), 2048, "RAW-PAYLOAD");

    private static byte[] ModPkgRandomBytes(int length, int seed)
    {
        byte[] bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static List<ModPkgRawEntry> ModPkgLegitRawEntries(byte[] content, bool deflate)
    {
        string manifest = ModPkgManifestJson("[" + ModPkgAddEntryJson(JsonSerializer.Serialize(ModPkgRawPayloadPath), ModPkgSha(content), content.Length.ToString()) + "]");
        byte[] manifestName = Encoding.UTF8.GetBytes(ModPatchPackage.ManifestFileName);
        byte[] payloadName = Encoding.UTF8.GetBytes("files/" + ModPkgRawPayloadPath);
        return new List<ModPkgRawEntry>
        {
            deflate ? ModPkgRawEntry.Deflated(manifestName, Encoding.UTF8.GetBytes(manifest)) : ModPkgRawEntry.Stored(manifestName, Encoding.UTF8.GetBytes(manifest)),
            deflate ? ModPkgRawEntry.Deflated(payloadName, content) : ModPkgRawEntry.Stored(payloadName, content),
        };
    }

    private static string ModPkgManifestJson(string entriesJson, string? extraTopLevel = null) =>
        "{\"schemaVersion\":2,\"id\":\"fuzz.raw\",\"name\":\"Fuzz Raw\",\"version\":\"1.0.0\",\"createdUtc\":\"2024-01-01T00:00:00+00:00\""
        + (extraTopLevel == null ? string.Empty : "," + extraTopLevel)
        + ",\"entries\":" + entriesJson + "}";

    private static string ModPkgAddEntryJson(string relativePathJson, string sha, string sizeJson, string? extra = null) =>
        "{\"relativePath\":" + relativePathJson + ",\"operation\":\"Add\",\"patchedSha256\":\"" + sha + "\",\"patchedSize\":" + sizeJson
        + (extra == null ? string.Empty : "," + extra) + "}";

    private static byte[] ModPkgBuildRawZip(IReadOnlyList<ModPkgRawEntry> entries)
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            var offsets = new long[entries.Count];
            for (int i = 0; i < entries.Count; i++)
            {
                ModPkgRawEntry e = entries[i];
                offsets[i] = ms.Position;
                w.Write(0x04034B50u);
                w.Write((ushort)20);
                w.Write(e.Flags);
                w.Write(e.LocalMethod ?? e.Method);
                w.Write((ushort)0);
                w.Write((ushort)0x21);
                w.Write(e.LocalCrc ?? e.Crc);
                w.Write(e.CompressedSize32);
                w.Write(e.UncompressedSize32);
                w.Write(e.LocalNameLength ?? (ushort)e.NameBytes.Length);
                w.Write((ushort)0);
                w.Write(e.NameBytes);
                w.Write(e.Data);
            }

            long cdStart = ms.Position;
            for (int i = 0; i < entries.Count; i++)
            {
                ModPkgRawEntry e = entries[i];
                byte[] extra = e.CentralExtra ?? Array.Empty<byte>();
                w.Write(0x02014B50u);
                w.Write(e.VersionMadeBy);
                w.Write((ushort)20);
                w.Write(e.Flags);
                w.Write(e.Method);
                w.Write((ushort)0);
                w.Write((ushort)0x21);
                w.Write(e.Crc);
                w.Write(e.CompressedSize32);
                w.Write(e.UncompressedSize32);
                w.Write((ushort)e.NameBytes.Length);
                w.Write((ushort)extra.Length);
                w.Write((ushort)0);
                w.Write((ushort)0);
                w.Write((ushort)0);
                w.Write(e.ExternalAttributes);
                w.Write(e.LocalHeaderOffset32 ?? (uint)offsets[i]);
                w.Write(e.NameBytes);
                w.Write(extra);
            }

            long cdEnd = ms.Position;
            w.Write(0x06054B50u);
            w.Write((ushort)0);
            w.Write((ushort)0);
            w.Write((ushort)entries.Count);
            w.Write((ushort)entries.Count);
            w.Write((uint)(cdEnd - cdStart));
            w.Write((uint)cdStart);
            w.Write((ushort)0);
        }

        return ms.ToArray();
    }

    private static byte[] ModPkgZip64Extra(params ulong[] values)
    {
        byte[] extra = new byte[4 + 8 * values.Length];
        extra[0] = 0x01;
        extra[1] = 0x00;
        extra[2] = (byte)(8 * values.Length);
        extra[3] = 0x00;
        for (int i = 0; i < values.Length; i++)
        {
            ModPkgWriteUInt64(extra, 4 + 8 * i, values[i]);
        }
        return extra;
    }

    private static byte[] ModPkgZip64Extra(long value) => ModPkgZip64Extra(unchecked((ulong)value));

    private static byte[] ModPkgZip64Extra(long first, long second) => ModPkgZip64Extra(unchecked((ulong)first), unchecked((ulong)second));

    private static byte[] ModPkgPatch(byte[] source, int offset, params byte[] bytes)
    {
        byte[] copy = (byte[])source.Clone();
        Buffer.BlockCopy(bytes, 0, copy, offset, bytes.Length);
        return copy;
    }

    private static byte[] ModPkgPatchUInt32(byte[] source, int offset, uint value)
    {
        byte[] copy = (byte[])source.Clone();
        ModPkgWriteUInt32(copy, offset, value);
        return copy;
    }

    private static void ModPkgWriteUInt32(byte[] buffer, int offset, uint value)
    {
        for (int i = 0; i < 4 && offset + i < buffer.Length; i++)
        {
            buffer[offset + i] = (byte)(value >> (8 * i));
        }
    }

    private static void ModPkgWriteUInt64(byte[] buffer, int offset, ulong value)
    {
        for (int i = 0; i < 8; i++)
        {
            buffer[offset + i] = (byte)(value >> (8 * i));
        }
    }

    private static uint ModPkgCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }
        return ~crc;
    }

    private static byte[] ModPkgDeflate(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var ds = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            ds.Write(data);
        }
        return ms.ToArray();
    }

    private static string ModPkgSha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static string ModPkgPrintable(string value)
    {
        var sbuilder = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (c < 0x20 || c == 0x7F || c > 0x7E)
            {
                sbuilder.Append("\\u").Append(((int)c).ToString("X4"));
            }
            else
            {
                sbuilder.Append(c);
            }
        }
        return sbuilder.ToString();
    }

    private static void ModPkgAssertInside(string root, string resolved, string label)
    {
        string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        Assert.True(SafePathValidator.IsPathWithinRoot(fullRoot, resolved), $"'{ModPkgPrintable(label)}' resolved outside root: '{resolved}'.");
        Assert.StartsWith(fullRoot + Path.DirectorySeparatorChar, resolved, SafePathValidator.PathComparison);
        Assert.DoesNotContain(Path.DirectorySeparatorChar + ".." + Path.DirectorySeparatorChar, resolved + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static void ModPkgAssertMarkerNowhere(ModPkgSandbox sb, string marker)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        Assert.Empty(Directory.EnumerateFileSystemEntries(sb.Root, "*" + marker + "*", options));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.GetTempPath(), "*" + marker + "*", SearchOption.TopDirectoryOnly));
        string? fsRoot = Path.GetPathRoot(sb.Root);
        if (!string.IsNullOrEmpty(fsRoot))
        {
            Assert.False(File.Exists(Path.Combine(fsRoot, marker)));
            Assert.False(File.Exists(Path.Combine(fsRoot, marker + ".txt")));
        }
    }

    private static Dictionary<string, SymlinkProbeResult> ModPkgLinks(params (string Path, string Target)[] links)
    {
        var map = new Dictionary<string, SymlinkProbeResult>(SafePathValidator.PathComparer);
        foreach (var (path, target) in links)
        {
            map[Path.GetFullPath(path)] = new SymlinkProbeResult(Exists: true, IsLink: true, ResolvedTargetPath: target);
        }
        return map;
    }

    private static byte[] ModPkgBuildSingleHeaderTar(
        string name,
        byte typeFlag,
        byte[]? base256Size,
        long octalSize,
        byte[] payloadBytes)
    {
        byte[] header = new byte[512];
        byte[] nameBytes = Encoding.ASCII.GetBytes(name);
        Buffer.BlockCopy(nameBytes, 0, header, 0, Math.Min(nameBytes.Length, 100));
        Encoding.ASCII.GetBytes("0000644\0").CopyTo(header, 100);
        Encoding.ASCII.GetBytes("0000000\0").CopyTo(header, 108);
        Encoding.ASCII.GetBytes("0000000\0").CopyTo(header, 116);
        if (base256Size != null)
        {
            Buffer.BlockCopy(base256Size, 0, header, 124, Math.Min(base256Size.Length, 12));
        }
        else
        {
            string oct = Convert.ToString(octalSize, 8).PadLeft(11, '0') + "\0";
            Encoding.ASCII.GetBytes(oct).CopyTo(header, 124);
        }
        Encoding.ASCII.GetBytes("00000000000\0").CopyTo(header, 136);
        Array.Fill(header, (byte)' ', 148, 8);
        header[156] = typeFlag;
        Encoding.ASCII.GetBytes("ustar\0").CopyTo(header, 257);
        Encoding.ASCII.GetBytes("00").CopyTo(header, 263);

        int checksum = 0;
        for (int i = 0; i < header.Length; i++)
        {
            checksum += header[i];
        }
        string chkStr = Convert.ToString(checksum, 8).PadLeft(6, '0') + "\0 ";
        Encoding.ASCII.GetBytes(chkStr).CopyTo(header, 148);

        byte[] result = new byte[header.Length + payloadBytes.Length];
        Buffer.BlockCopy(header, 0, result, 0, header.Length);
        Buffer.BlockCopy(payloadBytes, 0, result, header.Length, payloadBytes.Length);
        return result;
    }
}
