#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.CLI;
using AssetStudio.Interchange;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class CliSceneExportUnityProjectTests : IDisposable
{
    private readonly string _tempRoot = Directory.CreateTempSubdirectory("assetstudio-cli-unity-export-").FullName;

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static Type CliSceneExportType =>
        typeof(CliRunner).Assembly.GetType("AssetStudio.CLI.CliSceneExport", throwOnError: true)!;

    private static Type SceneTargetModeType =>
        CliSceneExportType.GetNestedType("SceneTargetMode", BindingFlags.NonPublic | BindingFlags.Public)!;

    private static Type ResolverContextType =>
        CliSceneExportType.GetNestedType("HeadlessSceneResolverContext", BindingFlags.NonPublic | BindingFlags.Public)!;

    [Theory]
    [InlineData("UnityProject", false, true)]
    [InlineData("UnityPackage", false, true)]
    [InlineData("UnityProject", true, false)]
    [InlineData("UnityPackage", true, false)]
    [InlineData("Prefab", false, false)]
    [InlineData("Prefab", true, false)]
    [InlineData("Glb", false, false)]
    [InlineData("Glb", true, false)]
    [InlineData("Gltf", false, false)]
    [InlineData("Fbx", false, false)]
    [InlineData("Fbx", true, false)]
    public void FullSceneVsPartialUnityProject_Policy_AppliesStreamingOnlyToFullSceneUnityProjectFamily(
        string modeName,
        bool hasExplicitSelection,
        bool expectedStreaming)
    {
        var method = CliSceneExportType.GetMethod(
            "ShouldUseFullSceneUnityProjectTextureStreaming",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        var modeValue = Enum.Parse(SceneTargetModeType, modeName, ignoreCase: false);

        var actual = (bool)method.Invoke(null, new[] { modeValue, (object)hasExplicitSelection })!;
        Assert.Equal(expectedStreaming, actual);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(4, 4)]
    [InlineData(8, 8)]
    [InlineData(12, 12)]
    [InlineData(16, 12)]
    [InlineData(64, 12)]
    public void ComputeFullSceneTextureExportParallelism_ClampsCleanlyWithoutRunawayThreads(
        int processorCount,
        int expectedWorkers)
    {
        var method = CliSceneExportType.GetMethod(
            "ComputeFullSceneTextureExportParallelism",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;

        var actual = (int)method.Invoke(null, new object[] { processorCount })!;
        Assert.Equal(expectedWorkers, actual);
    }

    [Theory]
    [InlineData(false, false, false, false, false)]
    [InlineData(true, true, false, false, false)]
    [InlineData(false, true, true, true, true)]
    [InlineData(true, true, true, true, true)]
    public void BuildRequiredObjectTypes_NeverEagerlyMaterializesTexture2D_AcrossAllModes(
        bool includeAnimations,
        bool includeCamerasAndLights,
        bool includeUnityProjectExtras,
        bool includeUi,
        bool includeParticles)
    {
        var method = CliSceneExportType.GetMethod(
            "BuildRequiredObjectTypes",
            BindingFlags.Static | BindingFlags.NonPublic)!;

        var types = (HashSet<ClassIDType>)method.Invoke(
            null,
            new object[] { includeAnimations, includeCamerasAndLights, includeUnityProjectExtras, includeUi, includeParticles })!;

        Assert.DoesNotContain(ClassIDType.Texture2D, types);
        Assert.Contains(ClassIDType.GameObject, types);
        Assert.Contains(ClassIDType.Transform, types);
        Assert.Contains(ClassIDType.Material, types);
        if (includeUnityProjectExtras)
        {
            Assert.Contains(ClassIDType.MonoBehaviour, types);
            Assert.Contains(ClassIDType.Sprite, types);
        }
    }

    [Fact]
    public void StreamingTextureExport_ParallelVsSingleWorker_ProducesBitExactOutputsAndDeterministicDiagnostics()
    {
        Assert.InRange(UnityProjectExporterService.TextureExportMaxLiveBitmaps, 2, 4);

        using var am = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(am, "CAB-tex-streaming-parity", "2022.3.40f1");
        var shader = CreateSyntheticShader(sf, 100, "Standard");

        var rootGo = CreateSyntheticGameObject(sf, 1, "StreamingSceneRoot");
        var rootTr = CreateSyntheticTransform(sf, 2, rootGo, null, Vector3.Zero);
        var children = new List<PPtr<Transform>>();

        const int validTextureCount = 14;
        long nextId = 200;
        for (int i = 0; i < validTextureCount; i++)
        {
            int size = (i % 3) switch
            {
                0 => 128,
                1 => 64,
                _ => 32
            };
            bool isNormal = (i % 4) == 0;
            var tex = CreateGradientRgbaTexture2D(sf, nextId++, isNormal ? $"Tex_{i:D2}_Normal" : $"Tex_{i:D2}_Albedo", size, size, seed: i + 7);
            var propName = isNormal ? "_BumpMap" : "_MainTex";
            var mat = CreateSyntheticMaterial(sf, nextId++, $"Mat_{i:D2}", shader, new[] { (propName, tex) });

            var go = CreateSyntheticGameObject(sf, nextId++, $"Prop_{i:D2}");
            var tr = CreateSyntheticTransform(sf, nextId++, go, rootTr, new Vector3(i * 1.25f, 0f, 0f));
            var mr = CreateSyntheticMeshRenderer(sf, nextId++, go, new[] { new PPtr<Material>(0, mat.m_PathID, sf) });
            AttachComponents(go, tr, mr);
            children.Add(new PPtr<Transform>(0, tr.m_PathID, sf));
        }

        // Add two intentionally invalid 0x0 textures to prove failure diagnostics remain deterministically ordered.
        var badTexA = CreateInvalidEmptyTexture2D(sf, nextId++, "BrokenTex_A");
        var badTexB = CreateInvalidEmptyTexture2D(sf, nextId++, "BrokenTex_B");
        var badMat = CreateSyntheticMaterial(sf, nextId++, "Mat_Broken", shader, new[] { ("_MainTex", badTexA), ("_BumpMap", badTexB) });
        var badGo = CreateSyntheticGameObject(sf, nextId++, "Prop_Broken");
        var badTr = CreateSyntheticTransform(sf, nextId++, badGo, rootTr, Vector3.Zero);
        var badMr = CreateSyntheticMeshRenderer(sf, nextId++, badGo, new[] { new PPtr<Material>(0, badMat.m_PathID, sf) });
        AttachComponents(badGo, badTr, badMr);
        children.Add(new PPtr<Transform>(0, badTr.m_PathID, sf));

        rootTr.m_Children = children.ToArray();
        AttachComponents(rootGo, rootTr);

        var exporter = new UnityProjectExporterService();
        var dirSingle = Path.Combine(_tempRoot, "parity_single");
        var dirDefault = Path.Combine(_tempRoot, "parity_default");
        var dirParallel = Path.Combine(_tempRoot, "parity_parallel");

        var resSingle = exporter.ExportSceneToUnityProject(new[] { rootGo }, new UnityProjectExportOptions
        {
            OutputDirectory = dirSingle,
            SceneName = "TexParityScene",
            MaxTextureExportParallelism = 1,
            WriteManifest = true
        });
        var resDefault = exporter.ExportSceneToUnityProject(new[] { rootGo }, new UnityProjectExportOptions
        {
            OutputDirectory = dirDefault,
            SceneName = "TexParityScene",
            MaxTextureExportParallelism = null,
            WriteManifest = true
        });
        var resParallel = exporter.ExportSceneToUnityProject(new[] { rootGo }, new UnityProjectExportOptions
        {
            OutputDirectory = dirParallel,
            SceneName = "TexParityScene",
            MaxTextureExportParallelism = 8,
            WriteManifest = true
        });

        Assert.True(resSingle.Success, resSingle.ErrorMessage);
        Assert.True(resDefault.Success, resDefault.ErrorMessage);
        Assert.True(resParallel.Success, resParallel.ErrorMessage);

        Assert.Equal(validTextureCount, resSingle.Manifest!.Statistics.UniqueTextures);
        Assert.Equal(validTextureCount, Directory.GetFiles(Path.Combine(dirSingle, "Assets", "Textures"), "*.png").Length);

        AssertDirectoriesBitExact(dirSingle, dirDefault);
        AssertDirectoriesBitExact(dirSingle, dirParallel);

        // Failure diagnostics must appear in identical deterministic order across single, default, and parallel exports.
        var singleDiagKeys = resSingle.Manifest.Diagnostics.Select(d => $"{d.Code}:{d.AssetName}:{d.PathId}").ToArray();
        var defaultDiagKeys = resDefault.Manifest!.Diagnostics.Select(d => $"{d.Code}:{d.AssetName}:{d.PathId}").ToArray();
        var parallelDiagKeys = resParallel.Manifest!.Diagnostics.Select(d => $"{d.Code}:{d.AssetName}:{d.PathId}").ToArray();
        Assert.Contains(singleDiagKeys, k => k.Contains("BrokenTex_A", StringComparison.Ordinal));
        Assert.Contains(singleDiagKeys, k => k.Contains("BrokenTex_B", StringComparison.Ordinal));
        Assert.Equal(singleDiagKeys, defaultDiagKeys);
        Assert.Equal(singleDiagKeys, parallelDiagKeys);
    }

    [Fact]
    public void DecodedTextureByteBudget_BoundsConcurrentLiveBytes_RunsOversizedSolo_AndCancelsCleanly()
    {
        var budgetType = typeof(UnityProjectExporterService).GetNestedType("DecodedTextureByteBudget", BindingFlags.NonPublic)!;
        var acquire = budgetType.GetMethod("Acquire", BindingFlags.Instance | BindingFlags.Public)!;
        var release = budgetType.GetMethod("Release", BindingFlags.Instance | BindingFlags.Public)!;

        const long maxBudget = 16L * 1024 * 1024; // 16 MB
        var budget = Activator.CreateInstance(budgetType, new object[] { maxBudget })!;

        // 1. Concurrent workers never exceed maxBudget, and an oversized 64 MB request runs solo without deadlocking.
        long liveBytes = 0;
        long peakLiveBytes = 0;
        var requests = new long[]
        {
            64L * 1024 * 1024, // oversized (> maxBudget): must clamp & run solo
            8L * 1024 * 1024,
            8L * 1024 * 1024,
            4L * 1024 * 1024,
            4L * 1024 * 1024,
            4L * 1024 * 1024,
            12L * 1024 * 1024,
            2L * 1024 * 1024
        };

        Parallel.ForEach(requests, new ParallelOptions { MaxDegreeOfParallelism = 6 }, req =>
        {
            long permit = (long)acquire.Invoke(budget, new object[] { req, CancellationToken.None })!;
            try
            {
                long cur = Interlocked.Add(ref liveBytes, permit);
                long observedPeak;
                do
                {
                    observedPeak = Volatile.Read(ref peakLiveBytes);
                    if (cur <= observedPeak)
                    {
                        break;
                    }
                }
                while (Interlocked.CompareExchange(ref peakLiveBytes, cur, observedPeak) != observedPeak);

                Thread.Sleep(10);
            }
            finally
            {
                Interlocked.Add(ref liveBytes, -permit);
                release.Invoke(budget, new object[] { permit });
            }
        });

        Assert.Equal(0L, liveBytes);
        Assert.InRange(peakLiveBytes, maxBudget / 2, maxBudget);

        // 2. Waiting waiter wakes and throws OperationCanceledException immediately on cancellation.
        long heldPermit = (long)acquire.Invoke(budget, new object[] { maxBudget, CancellationToken.None })!;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(75));
            var tie = Assert.Throws<TargetInvocationException>(() => acquire.Invoke(budget, new object[] { 4L * 1024 * 1024, cts.Token }));
            Assert.IsType<OperationCanceledException>(tie.InnerException);
        }
        finally
        {
            release.Invoke(budget, new object[] { heldPermit });
        }
    }

    [Fact]
    public void UnityProjectExport_SkipsMaterializingUnsupportedLocalComponents_WhileExportingSupportedComponents()
    {
        using var am = new AssetsManager { LazyLoading = true };
        var sf = CreateSyntheticSerializedFile(am, "CAB-skip-unsupported-comp", "2022.3.40f1");

        const long audioSourcePathId = 500;
        const long rigidbodyPathId = 501;
        const long boxColliderPathId = 502;

        sf.ObjectInfoDic[audioSourcePathId] = new ObjectInfo { m_PathID = audioSourcePathId, classID = (int)ClassIDType.AudioSource };
        sf.ObjectInfoDic[rigidbodyPathId] = new ObjectInfo { m_PathID = rigidbodyPathId, classID = (int)ClassIDType.Rigidbody };
        sf.ObjectInfoDic[boxColliderPathId] = new ObjectInfo { m_PathID = boxColliderPathId, classID = (int)ClassIDType.BoxCollider };

        var boxCollider = CreateSyntheticGenericObject(sf, boxColliderPathId, ClassIDType.BoxCollider);
        var rootGo = CreateSyntheticGameObject(sf, 10, "CompFilterRoot");
        var rootTr = CreateSyntheticTransform(sf, 11, rootGo, null, Vector3.Zero);
        rootGo.m_Transform = rootTr;
        rootGo.m_Components = new[]
        {
            new PPtr<Component>(0, rootTr.m_PathID, sf),
            new PPtr<Component>(0, audioSourcePathId, sf),
            new PPtr<Component>(0, rigidbodyPathId, sf),
            new PPtr<Component>(0, boxColliderPathId, sf)
        };

        var queriedPathIds = new List<long>();
        var outDir = Path.Combine(_tempRoot, "skip_unsupported");
        var result = new UnityProjectExporterService().ExportSceneToUnityProject(
            new[] { rootGo },
            new UnityProjectExportOptions
            {
                OutputDirectory = outDir,
                SceneName = "UnsupportedCompTest",
                ExportColliders = true,
                WriteManifest = true,
                ObjectResolver = (file, fileId, pathId) =>
                {
                    queriedPathIds.Add(pathId);
                    if (pathId == boxColliderPathId)
                    {
                        return boxCollider;
                    }
                    return null;
                }
            });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(audioSourcePathId, queriedPathIds);
        Assert.DoesNotContain(rigidbodyPathId, queriedPathIds);
        Assert.Contains(boxColliderPathId, queriedPathIds);
        Assert.False(sf.TryGetObject(audioSourcePathId, out _));
        Assert.False(sf.TryGetObject(rigidbodyPathId, out _));
        Assert.Equal(1, result.Manifest!.Statistics.Colliders);
    }

    [Fact]
    public void HeadlessSceneResolverContext_ReusesPooledReader_CachesLookups_SkipsBuiltIns_AndDisposesCleanly()
    {
        string fixturePath = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
        using var am = new AssetsManager { LazyLoading = true };
        am.LoadFiles(fixturePath);
        using var lruSuspension = am.LruCache.SuspendEviction();

        var sf = Assert.Single(am.assetsFileList);
        var texInfos = sf.m_Objects
            .Where(o => ClassIDTypeHelper.FromClassId(o.classID) == ClassIDType.Texture2D)
            .Take(3)
            .ToList();
        Assert.NotEmpty(texInfos);

        // Add a synthetic built-in virtual resource external entry to verify built-in fast-skip.
        sf.m_Externals.Add(new FileIdentifier
        {
            fileName = "unity_builtin_extra",
            pathName = "Resources/unity_builtin_extra"
        });
        int builtInFileId = sf.m_Externals.Count;

        var resolver = Activator.CreateInstance(ResolverContextType, new object[] { am })!;
        var activeCountProp = ResolverContextType.GetProperty("ActivePooledReaderCount", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        var resolveObject = ResolverContextType.GetMethod("ResolveObject", BindingFlags.Instance | BindingFlags.Public)!;
        var materializeFromFile = ResolverContextType.GetMethod("MaterializeFromFile", BindingFlags.Instance | BindingFlags.Public)!;
        var releasePooled = ResolverContextType.GetMethod("ReleasePooledReaders", BindingFlags.Instance | BindingFlags.Public)!;

        try
        {
            Assert.Equal(0, (int)activeCountProp.GetValue(resolver)!);

            // Missing PathIDs and built-in virtual resources must NOT open any pooled reader.
            Assert.Null(resolveObject.Invoke(resolver, new object[] { sf, 0, 999_999_999L }));
            Assert.Null(resolveObject.Invoke(resolver, new object[] { sf, builtInFileId, 10001L }));
            Assert.Null(resolveObject.Invoke(resolver, new object[] { sf, builtInFileId, 10001L }));
            Assert.Equal(0, (int)activeCountProp.GetValue(resolver)!);

            // Materializing multiple lazy Texture2D objects from the same SerializedFile reuses a SINGLE pooled FileReader.
            foreach (var info in texInfos)
            {
                var obj = materializeFromFile.Invoke(resolver, new object[] { sf, info.m_PathID });
                Assert.IsType<Texture2D>(obj);
                Assert.Equal(1, (int)activeCountProp.GetValue(resolver)!);
            }

            // Cached ResolveObject hits return identical instances without opening additional readers.
            var firstHit = resolveObject.Invoke(resolver, new object[] { sf, 0, texInfos[0].m_PathID });
            var secondHit = resolveObject.Invoke(resolver, new object[] { sf, 0, texInfos[0].m_PathID });
            Assert.Same(firstHit, secondHit);
            Assert.Equal(1, (int)activeCountProp.GetValue(resolver)!);

            // ReleasePooledReaders disposes all pooled FileReaders cleanly.
            releasePooled.Invoke(resolver, Array.Empty<object>());
            Assert.Equal(0, (int)activeCountProp.GetValue(resolver)!);
        }
        finally
        {
            ((IDisposable)resolver).Dispose();
        }

        Assert.Equal(0, (int)activeCountProp.GetValue(resolver)!);
    }

    [Fact]
    public void CliSceneExport_FullVsPartialUnityProject_GlbAndFbx_PreserveLazyTexturesAndOutputParity()
    {
        string fixturePath = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");

        // 1. Full unity-project export (2 independent runs -> bit-exact parity).
        string fullOut1 = Path.Combine(_tempRoot, "cli_full_1");
        string fullOut2 = Path.Combine(_tempRoot, "cli_full_2");
        string fullReport1 = Path.Combine(_tempRoot, "cli_full_1.report.json");
        var fullRes1 = RunCli("export-scene", fixturePath, "--mode", "unity-project", "--output", fullOut1, "--report", fullReport1, "--json");
        var fullRes2 = RunCli("export-scene", fixturePath, "--mode", "unity-project", "--output", fullOut2, "--json");

        Assert.True(fullRes1.ExitCode is CliRunner.ExitSuccess or CliRunner.ExitPartialFailure, fullRes1.StdErr);
        Assert.True(fullRes2.ExitCode is CliRunner.ExitSuccess or CliRunner.ExitPartialFailure, fullRes2.StdErr);
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(fullOut1, "Assets", "Textures"), "*.png"));
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(fullOut1, "Assets", "Materials"), "*.mat"));
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(fullOut1, "Assets", "Scenes"), "*.unity"));
        AssertDirectoriesBitExact(fullOut1, fullOut2);

        // 2. Partial unity-project export via --filter on a single root (keeps non-selected assets unloaded/unexported).
        string partialOut = Path.Combine(_tempRoot, "cli_partial_unity");
        var partialRes = RunCli("export-scene", fixturePath, "--mode", "unity-project", "--filter", "FixtureRoot", "--output", partialOut, "--json");
        Assert.True(partialRes.ExitCode is CliRunner.ExitSuccess or CliRunner.ExitPartialFailure, partialRes.StdErr);
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(partialOut, "Assets", "Scenes"), "*.unity"));
        Assert.True(File.Exists(Path.Combine(partialOut, "ExportManifest.json")));

        // 3. GLB mode stays valid and lazy.
        string glbOut = Path.Combine(_tempRoot, "cli_scene.glb");
        var glbRes = RunCli("export-scene", fixturePath, "--mode", "glb", "--output", glbOut, "--json");
        Assert.True(glbRes.ExitCode is CliRunner.ExitSuccess or CliRunner.ExitPartialFailure, glbRes.StdErr);
        Assert.True(File.Exists(glbOut));
        byte[] glbHeader = File.ReadAllBytes(glbOut);
        Assert.True(glbHeader.Length > 20);
        Assert.Equal("glTF", Encoding.ASCII.GetString(glbHeader, 0, 4));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(glbHeader.AsSpan(4, 4)));

        // 4. FBX mode stays valid and lazy.
        string fbxOut = Path.Combine(_tempRoot, "cli_scene.fbx");
        var fbxRes = RunCli("export-scene", fixturePath, "--mode", "fbx", "--output", fbxOut, "--json");
        Assert.True(fbxRes.ExitCode is CliRunner.ExitSuccess or CliRunner.ExitPartialFailure, fbxRes.StdErr);
        Assert.True(File.Exists(fbxOut));
        var fbxValidation = FbxFormatValidator.ValidateFile(fbxOut);
        Assert.True(fbxValidation.IsValid, string.Join("; ", fbxValidation.Errors));
        Assert.True(fbxValidation.GeometryCount > 0);
    }

    [Fact]
    public void CliSceneExport_UnityProject_RepeatedRunsMaintainStableHandleCountAndBitExactParity()
    {
        string fixturePath = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
        var handlesAfter = new List<int>(4);
        string? firstDir = null;

        for (int iter = 0; iter < 4; iter++)
        {
            string outDir = Path.Combine(_tempRoot, $"repeat_unity_{iter}");
            var res = RunCli("export-scene", fixturePath, "--mode", "unity-project", "--output", outDir);
            Assert.True(res.ExitCode is CliRunner.ExitSuccess or CliRunner.ExitPartialFailure, res.StdErr);

            if (firstDir == null)
            {
                firstDir = outDir;
            }
            else
            {
                AssertDirectoriesBitExact(firstDir, outDir);
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            using var proc = Process.GetCurrentProcess();
            proc.Refresh();
            handlesAfter.Add(proc.HandleCount);
        }

        int drift = handlesAfter[^1] - handlesAfter[0];
        Assert.True(drift <= 20, $"Handle count drifted by {drift} across repeated unity-project CLI exports ({string.Join(" -> ", handlesAfter)}).");
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static (int ExitCode, string StdOut, string StdErr) RunCli(params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var fullArgs = args.Concat(new[] { "--no-local-profiles", "--no-decompression-cache" }).ToArray();
        int exit = CliRunner.Run(fullArgs, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private static void AssertDirectoriesBitExact(string dirA, string dirB)
    {
        var filesA = Directory.GetFiles(dirA, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(dirA, f).Replace('\\', '/'))
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();
        var filesB = Directory.GetFiles(dirB, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(dirB, f).Replace('\\', '/'))
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(filesA, filesB);

        foreach (var rel in filesA)
        {
            string pathA = Path.Combine(dirA, rel);
            string pathB = Path.Combine(dirB, rel);
            if (rel.EndsWith("ExportManifest.json", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Equal(NormalizeManifestJson(File.ReadAllText(pathA)), NormalizeManifestJson(File.ReadAllText(pathB)));
            }
            else
            {
                Assert.Equal(File.ReadAllBytes(pathA), File.ReadAllBytes(pathB));
            }
        }
    }

    private static string NormalizeManifestJson(string json)
    {
        var lines = json.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
            .Where(l => !l.Contains("\"exportTimestampUtc\"", StringComparison.Ordinal)
                     && !l.Contains("\"elapsedMs\"", StringComparison.Ordinal)
                     && !l.Contains("\"outputDirectory\"", StringComparison.Ordinal)
                     && !l.Contains("\"sceneFilePath\"", StringComparison.Ordinal));
        return string.Join("\n", lines);
    }

    private static SerializedFile CreateSyntheticSerializedFile(AssetsManager am, string fileName, string unityVersion)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = am;
        sf.fileName = fileName;
        sf.originalPath = fileName;
        sf.fullName = fileName;
        sf.unityVersion = unityVersion;
        sf.version = unityVersion.Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(static p => int.TryParse(new string(p.TakeWhile(char.IsDigit).ToArray()), out int v) ? v : 0)
            .ToArray();
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        sf.SetVersion(unityVersion);
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(sf, new object());
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Types = new List<SerializedType>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        am.assetsFileList.Add(sf);
        return sf;
    }

    private static void RegisterSyntheticObject(SerializedFile sf, AssetStudio.Object obj, long pathId, ClassIDType type)
    {
        obj.assetsFile = sf;
        obj.m_PathID = pathId;
        obj.type = type;
        obj.version = sf.version;
        obj.platform = sf.m_TargetPlatform;
        sf.AddObject(obj);
    }

    private static GameObject CreateSyntheticGameObject(SerializedFile sf, long pathId, string name)
    {
        var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        go.m_Name = name;
        go.m_IsActive = true;
        go.m_Layer = 0;
        go.m_Tag = 0;
        go.m_Components = Array.Empty<PPtr<Component>>();
        RegisterSyntheticObject(sf, go, pathId, ClassIDType.GameObject);
        return go;
    }

    private static Transform CreateSyntheticTransform(
        SerializedFile sf,
        long pathId,
        GameObject owner,
        Transform? parent,
        Vector3 localPosition)
    {
        var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
        tr.m_GameObject = new PPtr<GameObject>(0, owner.m_PathID, sf);
        tr.m_LocalPosition = localPosition;
        tr.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
        tr.m_LocalScale = Vector3.One;
        tr.m_Father = parent != null ? new PPtr<Transform>(0, parent.m_PathID, sf) : new PPtr<Transform>(0, 0, sf);
        tr.m_Children = Array.Empty<PPtr<Transform>>();
        RegisterSyntheticObject(sf, tr, pathId, ClassIDType.Transform);
        return tr;
    }

    private static MeshRenderer CreateSyntheticMeshRenderer(
        SerializedFile sf,
        long pathId,
        GameObject owner,
        PPtr<Material>[] materials)
    {
        var mr = (MeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(MeshRenderer));
        mr.m_GameObject = new PPtr<GameObject>(0, owner.m_PathID, sf);
        mr.m_Enabled = true;
        mr.m_Materials = materials;
        mr.m_CastShadows = 1;
        mr.m_ReceiveShadows = 1;
        RegisterSyntheticObject(sf, mr, pathId, ClassIDType.MeshRenderer);
        return mr;
    }

    private static Shader CreateSyntheticShader(SerializedFile sf, long pathId, string name)
    {
        var shader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        shader.m_Name = name;
        RegisterSyntheticObject(sf, shader, pathId, ClassIDType.Shader);
        return shader;
    }

    private static Material CreateSyntheticMaterial(
        SerializedFile sf,
        long pathId,
        string name,
        Shader shader,
        (string PropName, Texture2D Texture)[] texEnvs)
    {
        var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        mat.m_Name = name;
        mat.m_Shader = new PPtr<Shader>(0, shader.m_PathID, sf);
        mat.m_SavedProperties = new UnityPropertySheet
        {
            m_TexEnvs = texEnvs
                .Select(t =>
                {
                    var env = (UnityTexEnv)RuntimeHelpers.GetUninitializedObject(typeof(UnityTexEnv));
                    env.m_Texture = new PPtr<Texture>(0, t.Texture.m_PathID, sf);
                    env.m_Scale = new Vector2(1f, 1f);
                    env.m_Offset = new Vector2(0f, 0f);
                    return new KeyValuePair<string, UnityTexEnv>(t.PropName, env);
                })
                .ToArray(),
            m_Floats = Array.Empty<KeyValuePair<string, float>>(),
            m_Colors = Array.Empty<KeyValuePair<string, Color>>()
        };
        RegisterSyntheticObject(sf, mat, pathId, ClassIDType.Material);
        return mat;
    }

    private static Texture2D CreateGradientRgbaTexture2D(
        SerializedFile sf,
        long pathId,
        string name,
        int width,
        int height,
        int seed)
    {
        var raw = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int idx = (y * width + x) * 4;
                raw[idx] = (byte)((x * 3 + seed * 17) & 0xFF);
                raw[idx + 1] = (byte)((y * 5 + seed * 29) & 0xFF);
                raw[idx + 2] = (byte)(((x + y) * 2 + seed * 43) & 0xFF);
                raw[idx + 3] = 255;
            }
        }

        var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        tex.m_Name = name;
        tex.m_Width = width;
        tex.m_Height = height;
        tex.m_TextureFormat = TextureFormat.RGBA32;
        tex.m_MipCount = 1;
        tex.m_ImageCount = 1;
        tex.m_TextureDimension = 2;
        tex.m_ColorSpace = 1;
        tex.image_data = new ResourceReader(raw);
        RegisterSyntheticObject(sf, tex, pathId, ClassIDType.Texture2D);
        return tex;
    }

    private static Texture2D CreateInvalidEmptyTexture2D(SerializedFile sf, long pathId, string name)
    {
        var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        tex.m_Name = name;
        tex.m_Width = 0;
        tex.m_Height = 0;
        tex.m_TextureFormat = TextureFormat.RGBA32;
        tex.m_MipCount = 1;
        tex.m_ImageCount = 1;
        tex.m_TextureDimension = 2;
        tex.image_data = new ResourceReader(Array.Empty<byte>());
        RegisterSyntheticObject(sf, tex, pathId, ClassIDType.Texture2D);
        return tex;
    }

    private static AssetStudio.Object CreateSyntheticGenericObject(SerializedFile sf, long pathId, ClassIDType classId)
    {
        var obj = (AssetStudio.Object)RuntimeHelpers.GetUninitializedObject(typeof(AssetStudio.Object));
        obj.assetsFile = sf;
        obj.m_PathID = pathId;
        obj.type = classId;
        obj.version = sf.version;
        obj.platform = sf.m_TargetPlatform;
        return obj;
    }

    private static void AttachComponents(GameObject go, params Component[] components)
    {
        go.m_Components = components.Select(c => new PPtr<Component>(0, c.m_PathID, go.assetsFile)).ToArray();
        foreach (var comp in components)
        {
            if (comp is Transform tr) go.m_Transform = tr;
            else if (comp is MeshFilter mf) go.m_MeshFilter = mf;
            else if (comp is MeshRenderer mr) go.m_MeshRenderer = mr;
            else if (comp is SkinnedMeshRenderer smr) go.m_SkinnedMeshRenderer = smr;
        }
    }
}
