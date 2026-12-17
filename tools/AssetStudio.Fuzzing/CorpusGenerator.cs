using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetStudio.Fuzzing.Engine;
using AssetStudio.Fuzzing.Targets;

namespace AssetStudio.Fuzzing
{
    /// <summary>
    /// Regenerates Corpus/&lt;target&gt;/*.bin from the structure-aware builders plus small slices of the committed
    /// Unity fixtures (real bundles, SerializedFiles with TypeTrees and per-class object payloads), and writes the
    /// libFuzzer/AFL dictionaries under Corpus/dictionaries.
    /// </summary>
    public static class CorpusGenerator
    {
        private const int MaxSeedBytes = 96 * 1024;
        private const int MaxObjectSeedBytes = 48 * 1024;

        private static readonly ClassIDType[] InterestingObjectClasses =
        {
            ClassIDType.Texture2D, ClassIDType.Mesh, ClassIDType.AudioClip, ClassIDType.Shader, ClassIDType.Sprite,
            ClassIDType.Material, ClassIDType.AnimationClip, ClassIDType.VideoClip, ClassIDType.Font, ClassIDType.MonoBehaviour,
            ClassIDType.TextAsset, ClassIDType.SpriteAtlas, ClassIDType.Cubemap, ClassIDType.Texture2DArray, ClassIDType.Texture3D,
            ClassIDType.AnimatorController, ClassIDType.Avatar, ClassIDType.SkinnedMeshRenderer, ClassIDType.Terrain, ClassIDType.TerrainData,
            ClassIDType.GameObject, ClassIDType.Transform, ClassIDType.MeshRenderer, ClassIDType.Light, ClassIDType.Camera, ClassIDType.AssetBundle
        };

        public static int Generate(string corpusRoot, string? fixturesRoot)
        {
            corpusRoot = Path.GetFullPath(corpusRoot);
            int written = 0;
            foreach (var target in FuzzTargetRegistry.All)
            {
                string dir = Path.Combine(corpusRoot, target.Name);
                Directory.CreateDirectory(dir);
                foreach (var stale in Directory.EnumerateFiles(dir, "*.bin"))
                {
                    File.Delete(stale);
                }
                foreach (var seed in target.BuiltinSeeds())
                {
                    File.WriteAllBytes(Path.Combine(dir, seed.Name + ".bin"), seed.Data);
                    written++;
                }
                Dictionaries.WriteDictionaryFile(Path.Combine(corpusRoot, "dictionaries", target.Name + ".dict"), Dictionaries.ForTarget(target.Name));
            }

            fixturesRoot ??= CorpusLocator.RepositoryRoot() is { } repo ? Path.Combine(repo, "AssetStudio.Tests", "Fixtures", "Unity") : null;
            if (fixturesRoot != null && Directory.Exists(fixturesRoot))
            {
                written += ExtractFixtureSeeds(corpusRoot, fixturesRoot);
            }
            else
            {
                Console.WriteLine("fixtures not found; generated synthetic seeds only");
            }

            Console.WriteLine($"corpus: wrote {written} seed(s) to {corpusRoot}");
            return Program.ExitOk;
        }

        private static int ExtractFixtureSeeds(string corpusRoot, string fixturesRoot)
        {
            int written = 0;
            var perClassVersion = new HashSet<string>(StringComparer.Ordinal);
            var bundles = Directory.EnumerateFiles(fixturesRoot, "*", SearchOption.AllDirectories)
                .Where(f => new FileInfo(f).Length is > 64 and < 64L * 1024 * 1024)
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToList();

            using var manager = new AssetsManager { LazyLoading = true };
            foreach (var path in bundles)
            {
                string rel = Path.GetRelativePath(fixturesRoot, path).Replace('\\', '/');
                string label = Sanitize(rel);
                try
                {
                    using var reader = new FileReader(path);
                    if (reader.FileType == FileType.BundleFile)
                    {
                        if (new FileInfo(path).Length <= MaxSeedBytes)
                        {
                            File.WriteAllBytes(Path.Combine(corpusRoot, "containers", "fixture_" + label + ".bin"), File.ReadAllBytes(path));
                            written++;
                        }
                        using var bundle = new BundleFile(reader);
                        foreach (var file in bundle.fileList)
                        {
                            var bytes = Fz.ReadAll(file.stream, 64 * 1024 * 1024);
                            using var ms = new MemoryStream(bytes, writable: false);
                            using var inner = new FileReader(file.fileName, ms);
                            if (inner.FileType == FileType.AssetsFile)
                            {
                                written += FromSerializedFile(corpusRoot, label, bytes, inner, manager, perClassVersion);
                            }
                        }
                    }
                    else if (reader.FileType == FileType.AssetsFile)
                    {
                        var bytes = File.ReadAllBytes(path);
                        using var ms = new MemoryStream(bytes, writable: false);
                        using var inner = new FileReader(path, ms);
                        written += FromSerializedFile(corpusRoot, label, bytes, inner, manager, perClassVersion);
                    }
                }
                catch (Exception ex) when (ExceptionPolicy.IsControlled(ex))
                {
                    // Not a Unity container (PNG, WAV, JSON truth files…): ignore.
                }
            }
            return written;
        }

        private static int FromSerializedFile(string corpusRoot, string label, byte[] bytes, FileReader reader, AssetsManager manager, HashSet<string> perClassVersion)
        {
            int written = 0;
            reader.Position = 0;
            var sf = new SerializedFile(reader, manager);
            bool hasTrees = sf.m_Types.Any(t => t.m_Type?.m_Nodes.Count > 0);
            if (bytes.Length <= MaxSeedBytes)
            {
                string target = hasTrees ? "typetrees" : "serialized-file";
                File.WriteAllBytes(Path.Combine(corpusRoot, target, "fixture_" + label + ".bin"), bytes);
                written++;
            }

            int platformIndex = Array.IndexOf(new[]
            {
                BuildTarget.StandaloneWindows64, BuildTarget.Android, BuildTarget.iOS, BuildTarget.Switch,
                BuildTarget.PS4, BuildTarget.WebGL, BuildTarget.XboxOne, BuildTarget.StandaloneOSX
            }, sf.m_TargetPlatform);
            foreach (var info in sf.m_Objects)
            {
                var type = (ClassIDType)info.classID;
                if (!InterestingObjectClasses.Contains(type) || info.byteSize is 0 or > MaxObjectSeedBytes)
                {
                    continue;
                }
                string key = $"{type}|{sf.unityVersion}";
                if (!perClassVersion.Add(key))
                {
                    continue;
                }
                if (info.byteStart < 0 || info.byteStart + info.byteSize > bytes.Length)
                {
                    continue;
                }
                var payload = bytes.AsSpan((int)info.byteStart, (int)info.byteSize);
                var envelope = AssetsTarget.Envelope(info.classID, sf.unityVersion, payload, Math.Max(0, platformIndex));
                File.WriteAllBytes(Path.Combine(corpusRoot, "assets", $"fixture_{type}_{Sanitize(sf.unityVersion)}.bin"), envelope);
                written++;
            }
            return written;
        }

        private static string Sanitize(string s) =>
            new string(s.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' ? c : '_').ToArray()).Trim('_');
    }
}
