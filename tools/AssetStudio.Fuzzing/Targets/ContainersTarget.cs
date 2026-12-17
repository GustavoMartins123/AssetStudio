using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using AssetStudio.Editing;
using AssetStudio.Fuzzing.Engine;
using AssetStudio.Fuzzing.Formats;

namespace AssetStudio.Fuzzing.Targets
{
    /// <summary>
    /// UnityFS / UnityWeb / UnityRaw bundles (LZ4, LZ4HC, LZMA, Zstd blocks; blocks-info at start/end; padding),
    /// UnityWebData, gzip / brotli wrappers, nested containers, .asmod mod packages (zip) and Addressables catalogs.
    /// Inputs are raw files exactly as they appear on disk, so the corpus is directly usable by external fuzzers.
    /// </summary>
    public sealed class ContainersTarget : IFuzzTarget
    {
        private const int MaxNestedDepth = 2;
        private const int MaxChildBytes = 4 * 1024 * 1024;

        public string Name => "containers";
        public string Description => "UnityFS/UnityWeb/UnityRaw/WebFile, LZ4/LZMA/Zstd/Brotli/GZip, nested bundles, .asmod, Addressables";

        public MutationHints Hints { get; } = new()
        {
            ProtectedPrefix = 8,
            PreferBigEndian = true,
            MaxInputBytes = 512 * 1024,
            Dictionary = Dictionaries.Containers
        };

        public IEnumerable<NamedSeed> BuiltinSeeds()
        {
            var sf = SeedFactory.SerializedTextAssets(22, false, typeTrees: false);
            var sfTree = SeedFactory.SerializedMonoBehaviour(21, false);
            var resS = Enumerable.Range(0, 512).Select(i => (byte)(i * 31)).ToArray();
            var nodes = new[] { new BundleNode("CAB-fuzz/CAB-fuzz", sf), new BundleNode("CAB-fuzz/CAB-fuzz.resS", resS, 0) };

            yield return new NamedSeed("unityfs_v6_none", BundleBuilder.UnityFs(nodes, CompressionType.None, CompressionType.None));
            yield return new NamedSeed("unityfs_v6_lz4", BundleBuilder.UnityFs(nodes, CompressionType.Lz4, CompressionType.Lz4));
            yield return new NamedSeed("unityfs_v6_lz4hc_multiblock", BundleBuilder.UnityFs(nodes, CompressionType.Lz4HC, CompressionType.Lz4, blockSize: 256));
            yield return new NamedSeed("unityfs_v6_lzma_info_lz4", BundleBuilder.UnityFs(nodes, CompressionType.Lzma, CompressionType.Lz4));
            yield return new NamedSeed("unityfs_v6_info_at_end", BundleBuilder.UnityFs(nodes, CompressionType.Lz4, CompressionType.Lz4, blocksInfoAtEnd: true));
            yield return new NamedSeed("unityfs_v7_padded_lzma_info", BundleBuilder.UnityFs(nodes, CompressionType.Lz4, CompressionType.Lzma, version: 7));
            yield return new NamedSeed("unityfs_v8_typetrees", BundleBuilder.UnityFs(new[] { new BundleNode("CAB-tt/CAB-tt", sfTree) }, CompressionType.Lz4, CompressionType.Lz4, version: 8, unityVersion: "2022.3.20f1"));
            yield return new NamedSeed("unityraw_v3", BundleBuilder.Legacy(nodes, unityWeb: false));
            yield return new NamedSeed("unityweb_v3_lzma", BundleBuilder.Legacy(nodes, unityWeb: true));
            yield return new NamedSeed("unityweb_v4_hash", BundleBuilder.Legacy(nodes, unityWeb: true, version: 4));
            yield return new NamedSeed("webdata_two_files", BundleBuilder.WebData(new[] { new BundleNode("data.unity3d", BundleBuilder.UnityFs(nodes)), new BundleNode("Il2CppData/Metadata/global-metadata.dat", SeedFactory.Il2CppMetadata()) }));
            yield return new NamedSeed("gzip_unityfs", BundleBuilder.GZip(BundleBuilder.UnityFs(nodes)));
            yield return new NamedSeed("brotli_unityfs_raw", BundleBuilder.Brotli(BundleBuilder.UnityFs(nodes)));
            yield return new NamedSeed("nested_bundle_in_bundle", BundleBuilder.UnityFs(new[] { new BundleNode("inner.bundle", BundleBuilder.UnityFs(nodes), 0) }));
            yield return new NamedSeed("split_second_bundle_appended", BundleBuilder.UnityFs(nodes).Concat(BundleBuilder.UnityFs(nodes, CompressionType.None, CompressionType.None)).ToArray());
            yield return new NamedSeed("asmod_package", ModPackage());
            yield return new NamedSeed("asmod_zip_slip", ZipSlipPackage());
            yield return new NamedSeed("addressables_catalog_json", Encoding.UTF8.GetBytes(AddressablesCatalogJson()));
        }

        public byte[] Generate(FuzzRng rng)
        {
            var inner = rng.Chance(50) ? SeedFactory.RandomSerializedFile(rng) : SeedFactory.SerializedTextAssets(rng.Pick(new[] { 15, 17, 21, 22 }), rng.Chance(20), rng.NextBool());
            int nodeCount = rng.Next(1, 4);
            var nodes = new List<BundleNode>();
            for (int i = 0; i < nodeCount; i++)
            {
                byte[] data = i == 0 ? inner : new byte[rng.Next(0, 300)];
                if (i > 0) rng.NextBytes(data);
                string path = rng.Chance(10) ? rng.Pick(new[] { "../escape", "C:\\abs\\path", "", "a/../../b", new string('d', 300) }) : $"CAB-{rng.Next(1000)}/n{i}";
                nodes.Add(new BundleNode(path, data, (uint)rng.Pick(new[] { 0, 4, 4, 5 })));
            }

            switch (rng.Next(8))
            {
                case 0: return BundleBuilder.Legacy(nodes, unityWeb: rng.NextBool(), version: (uint)rng.Pick(new[] { 2, 3, 4 }));
                case 1: return BundleBuilder.WebData(nodes);
                case 2: return BundleBuilder.GZip(BundleBuilder.UnityFs(nodes));
                default:
                    var compressions = new[] { CompressionType.None, CompressionType.Lz4, CompressionType.Lz4HC, CompressionType.Lzma };
                    return BundleBuilder.UnityFs(
                        nodes,
                        rng.Pick(compressions),
                        rng.Pick(compressions),
                        version: (uint)rng.Pick(new[] { 6, 6, 7, 8 }),
                        blocksInfoAtEnd: rng.Chance(25),
                        blockSize: rng.Pick(new[] { 64, 333, 4096, 0x20000 }),
                        unityVersion: SeedFactory.RandomUnityVersion(rng));
            }
        }

        public string Execute(byte[] data, FuzzContext context)
        {
            var fb = new Feedback();
            using var ms = new MemoryStream(data, writable: false);
            using var reader = new FileReader("fuzz.bundle", ms);
            ProcessReader(reader, data, context, fb, depth: 0);
            return fb.ToString();
        }

        private void ProcessReader(FileReader reader, byte[] raw, FuzzContext context, Feedback fb, int depth)
        {
            fb.Add(reader.FileType.ToString());
            switch (reader.FileType)
            {
                case FileType.BundleFile:
                    {
                        reader.Position = 0;
                        using var bundle = new BundleFile(reader, null, allowParallelDecompression: false, lowMemoryThresholdOverride: null,
                            serializedFilesOnly: false, lazyBlockDecompression: false, limits: context.Limits);
                        fb.Add("files=" + Fz.Bucket(bundle.fileList.Length));
                        foreach (var file in bundle.fileList.Take(6))
                        {
                            ProcessChild(file.stream, file.fileName, context, fb, depth + 1);
                        }

                        if (depth == 0 && raw.Length <= 128 * 1024)
                        {
                            // Alternative decode paths: lazy block decompression and serialized-files-only partial reads.
                            Fz.Controlled(() =>
                            {
                                using var ms2 = new MemoryStream(raw, writable: false);
                                using var r2 = new FileReader("fuzz-lazy.bundle", ms2);
                                using var lazy = new BundleFile(r2, null, allowParallelDecompression: true, lowMemoryThresholdOverride: null,
                                    serializedFilesOnly: true, lazyBlockDecompression: true, limits: context.Limits);
                                foreach (var file in lazy.fileList.Take(4))
                                {
                                    Fz.ReadAll(file.stream, 64 * 1024);
                                }
                            }, fb, "lazy");
                        }
                        break;
                    }
                case FileType.WebFile:
                    {
                        reader.Position = 0;
                        var web = new WebFile(reader);
                        fb.Add("web=" + Fz.Bucket(web.fileList.Length));
                        foreach (var file in web.fileList.Take(6))
                        {
                            ProcessChild(file.stream, file.fileName, context, fb, depth + 1);
                        }
                        break;
                    }
                case FileType.GZipFile:
                    {
                        using var inner = ImportHelper.DecompressGZip(reader);
                        if (depth < MaxNestedDepth)
                        {
                            ProcessReader(inner, Fz.ReadAll(inner.BaseStream, MaxChildBytes), context, fb, depth + 1);
                        }
                        break;
                    }
                case FileType.BrotliFile:
                    {
                        using var inner = ImportHelper.DecompressBrotli(reader);
                        if (depth < MaxNestedDepth)
                        {
                            ProcessReader(inner, Fz.ReadAll(inner.BaseStream, MaxChildBytes), context, fb, depth + 1);
                        }
                        break;
                    }
                case FileType.ZipFile:
                    ProcessModPackage(raw, context, fb);
                    break;
                case FileType.AssetsFile:
                    {
                        reader.Position = 0;
                        var sf = new SerializedFile(reader, context.Manager);
                        SerializedFileTarget.Walk(sf, context, fb, maxObjects: 4);
                        break;
                    }
                default:
                    if (depth == 0)
                    {
                        ProcessUnrecognized(raw, context, fb);
                    }
                    break;
            }
        }

        private void ProcessChild(Stream stream, string name, FuzzContext context, Feedback fb, int depth)
        {
            if (depth > MaxNestedDepth)
            {
                return;
            }
            var bytes = Fz.ReadAll(stream, MaxChildBytes);
            if (bytes.Length == 0)
            {
                fb.Add("empty");
                return;
            }
            Fz.Controlled(() =>
            {
                using var ms = new MemoryStream(bytes, writable: false);
                using var child = new FileReader(string.IsNullOrEmpty(name) ? "child.bin" : SafeName(name), ms);
                ProcessReader(child, bytes, context, fb, depth);
            }, fb, "child");
        }

        private static string SafeName(string name)
        {
            var cleaned = new string(name.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_').ToArray());
            return cleaned.Length is > 0 and <= 64 ? cleaned : "child.bin";
        }

        private static void ProcessUnrecognized(byte[] raw, FuzzContext context, Feedback fb)
        {
            // Brotli streams carry no magic: always give the decoder a shot.
            Fz.Controlled(() =>
            {
                using var ms = new MemoryStream(raw, writable: false);
                using var reader = new FileReader("fuzz.br", ms);
                using var inner = ImportHelper.DecompressBrotli(reader);
                Fz.ReadAll(inner.BaseStream, MaxChildBytes);
            }, fb, "brotli");

            if (raw.Length >= 13)
            {
                Fz.Controlled(() =>
                {
                    using var ms = new MemoryStream(raw, writable: false);
                    using var outStream = SevenZipHelper.StreamDecompress(ms);
                }, fb, "lzma-alone");
            }

            int first = 0;
            while (first < raw.Length && first < 8 && raw[first] is (byte)' ' or (byte)'\n' or (byte)'\r' or (byte)'\t' or 0xEF or 0xBB or 0xBF)
            {
                first++;
            }
            if (first < raw.Length && raw[first] == (byte)'{')
            {
                string path = context.WriteScratch("catalog.json", raw);
                Fz.Controlled(() => AddressablesCatalogDependencyResolver.TryParseJsonCatalog(path, out _), fb, "catalog-json");
            }
            else
            {
                string path = context.WriteScratch("catalog.bin", raw);
                Fz.Controlled(() => AddressablesCatalogDependencyResolver.TryParseBinaryCatalog(path, out _), fb, "catalog-bin");
            }
        }

        private static void ProcessModPackage(byte[] raw, FuzzContext context, Feedback fb)
        {
            string path = context.WriteScratch("fuzz.asmod", raw);
            Fz.Controlled(() => ModPatchPackage.InspectPackageSafety(path), fb, "asmod-inspect");
            Fz.Controlled(() => ModPatchPackage.ReadManifest(path), fb, "asmod-manifest");
            string gameRoot = context.NewScratchDirectory("game");
            Fz.Controlled(() => ModPatchManager.SimulateApply(path, gameRoot), fb, "asmod-simulate");
        }

        // ------------------------------------------------------------------------------------------------
        // Seeds
        // ------------------------------------------------------------------------------------------------

        public static byte[] ModPackage()
        {
            string root = Path.Combine(Path.GetTempPath(), "asfuzz-mod-" + Guid.NewGuid().ToString("N"));
            try
            {
                string game = Path.Combine(root, "game");
                Directory.CreateDirectory(Path.Combine(game, "Data"));
                File.WriteAllBytes(Path.Combine(game, "Data", "level0"), SeedFactory.SerializedTextAssets(22, false, false));
                string staged = Path.Combine(root, "staged.bin");
                File.WriteAllBytes(staged, SeedFactory.SerializedTextAssets(21, false, false));
                string readme = Path.Combine(root, "readme.txt");
                File.WriteAllText(readme, "fuzz mod\n");
                string package = Path.Combine(root, "seed.asmod");
                ModPatchPackage.CreatePackage(
                    game,
                    new[] { new ModPatchStagedFile("Data/level0", staged, "Edited level"), new ModPatchStagedFile("Mods/readme.txt", readme, "Added") },
                    new ModPatchMetadata("fuzz.seed.mod", "Fuzz Seed", "1.0.0", Author: "fuzz"),
                    package,
                    asZipArchive: true);
                return File.ReadAllBytes(package);
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        /// <summary>A zip whose manifest and entries try to escape the extraction root.</summary>
        public static byte[] ZipSlipPackage()
        {
            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                void Add(string name, string content)
                {
                    var entry = zip.CreateEntry(name, CompressionLevel.Fastest);
                    using var s = entry.Open();
                    var bytes = Encoding.UTF8.GetBytes(content);
                    s.Write(bytes);
                }
                Add("manifest.json", "{\"SchemaVersion\":1,\"Id\":\"evil\",\"Name\":\"Evil\",\"Version\":\"1.0.0\",\"Files\":[{\"RelativePath\":\"../../outside.txt\",\"PayloadPath\":\"payload/../../../outside.txt\",\"Sha256\":\"00\"}]}");
                Add("payload/../../../outside.txt", "escape");
                Add("/abs/path.txt", "abs");
                Add("payload/ok.txt", "ok");
            }
            return ms.ToArray();
        }

        public static string AddressablesCatalogJson()
        {
            static string B64(byte[] b) => Convert.ToBase64String(b);
            // Keys: one string key (type 0 = ASCII string), bucket pointing at entry 0, entry data 1 entry.
            var key = new BinWriter(false);
            key.I32(1);               // count
            key.U8(0).I32(5).Bytes("hero1"u8);
            var bucket = new BinWriter(false);
            bucket.I32(1).I32(4).I32(1).I32(0);
            var entry = new BinWriter(false);
            entry.I32(1).I32(0).I32(0).I32(-1).I32(0).I32(0).I32(-1);
            return "{\"m_LocatorId\":\"AddressablesMainContentCatalog\",\"m_ProviderIds\":[\"UnityEngine.ResourceManagement.ResourceProviders.AssetBundleProvider\"]," +
                   "\"m_InternalIds\":[\"{UnityEngine.AddressableAssets.Addressables.RuntimePath}/StandaloneWindows64/hero_assets_all.bundle\",\"Assets/Hero.prefab\"]," +
                   "\"m_InternalIdPrefixes\":[],\"m_KeyDataString\":\"" + B64(key.ToArray()) + "\",\"m_BucketDataString\":\"" + B64(bucket.ToArray()) +
                   "\",\"m_EntryDataString\":\"" + B64(entry.ToArray()) + "\",\"m_ExtraDataString\":\"\"}";
        }
    }
}
