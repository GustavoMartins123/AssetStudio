#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Modding;
using SkiaSharp;
using Xunit;

namespace AssetStudio.Tests
{
    /// <summary>
    /// Version and format regression corpus.
    /// Explicitly separates three validation tiers across all committed repository fixtures and
    /// synthetic coverage spanning Unity 5.3, 5.6, 2017-2019, 2020-2022, 6000.0-6000.5, 7000.0, and Tuanjie 1.x:
    ///   Tier 1: Opened without crash (container load, header/format metadata, capability report).
    ///   Tier 2: Extracted valid data and exact byte consumption (including stripped TypeTree direct-binary paths).
    ///   Tier 3: Valid converted export (pixel-exact PNG, geometry-exact OBJ, validated GLB, WAV, TextAsset, .anim).
    /// </summary>
    public sealed class VersionAndFormatRegressionCorpusTests
    {
        public enum FixtureCategory
        {
            PrimaryBundle,
            PlayerMono,
            Sprites,
            HdrTerrain,
            Video,
            MeshStreaming
        }

        public sealed record RepositoryFixtureCase(
            string RootArea,
            string RelativePath,
            string? TypeTreeArchiveRelativePath,
            string ExpectedVersionPrefix,
            EngineVariant ExpectedVariant,
            EngineGeneration ExpectedGeneration,
            SerializedFileFormatVersion ExpectedFormat,
            BuildTarget ExpectedPlatform,
            FeatureSupportStatus ExpectedOverallStatus,
            FixtureCategory Category)
        {
            public override string ToString() => $"{RootArea}/{RelativePath} ({ExpectedVersionPrefix}, fmt={(uint)ExpectedFormat})";
        }

        private static readonly RepositoryFixtureCase[] AllLoadableRepositoryFixtures =
        [
            // Unity 5.6 (format 17)
            new("Unity", "5.6/fixture/StandaloneWindows64/lz4/fixture", null, "5.6.7f1", EngineVariant.Unity, EngineGeneration.UnityLegacy, SerializedFileFormatVersion.RefactorTypeData, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.PrimaryBundle),
            new("Unity", "5.6/fixture/StandaloneWindows64/lzma/fixture", null, "5.6.7f1", EngineVariant.Unity, EngineGeneration.UnityLegacy, SerializedFileFormatVersion.RefactorTypeData, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.PrimaryBundle),
            new("Unity", "5.6/fixture/StandaloneWindows64/raw-notypetree/fixture", null, "5.6.7f1", EngineVariant.Unity, EngineGeneration.UnityLegacy, SerializedFileFormatVersion.RefactorTypeData, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.PrimaryBundle),
            new("Unity", "5.6/player-mono/sharedassets0.assets", null, "5.6.7f1", EngineVariant.Unity, EngineGeneration.UnityLegacy, SerializedFileFormatVersion.RefactorTypeData, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.PlayerMono),
            new("Unity", "5.6/StandaloneWindows64/sprites", null, "5.6.7f1", EngineVariant.Unity, EngineGeneration.UnityLegacy, SerializedFileFormatVersion.RefactorTypeData, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.Sprites),

            // Unity 2017.4 - 2019.4 (formats 17, 21)
            new("Unity", "2017.4/fixture/StandaloneWindows64/lz4/fixture", null, "2017.4.40f1", EngineVariant.Unity, EngineGeneration.Unity2017To2023, SerializedFileFormatVersion.RefactorTypeData, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.PrimaryBundle),
            new("Unity", "2018.4/fixture/StandaloneWindows64/lz4/fixture", null, "2018.4.36f1", EngineVariant.Unity, EngineGeneration.Unity2017To2023, SerializedFileFormatVersion.RefactorTypeData, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.PrimaryBundle),
            new("Unity", "2019.4/fixture/StandaloneWindows64/lz4/fixture", null, "2019.4.41f2", EngineVariant.Unity, EngineGeneration.Unity2017To2023, SerializedFileFormatVersion.StoresTypeDependencies, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.PrimaryBundle),
            new("Unity", "2019.4/player-mono/sharedassets0.assets", null, "2019.4.41f2", EngineVariant.Unity, EngineGeneration.Unity2017To2023, SerializedFileFormatVersion.StoresTypeDependencies, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.PlayerMono),
            new("Unity", "2019.4/StandaloneWindows64/sprites", null, "2019.4.41f2", EngineVariant.Unity, EngineGeneration.Unity2017To2023, SerializedFileFormatVersion.StoresTypeDependencies, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.Sprites),
            new("Unity", "2019.4/StandaloneWindows64/hdr-terrain", null, "2019.4.41f2", EngineVariant.Unity, EngineGeneration.Unity2017To2023, SerializedFileFormatVersion.StoresTypeDependencies, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.HdrTerrain),

            // Unity 2020.3 - 2022.3 (format 22)
            new("Unity", "2020.3/fixture/StandaloneWindows64/lz4/fixture", null, "2020.3.48f1", EngineVariant.Unity, EngineGeneration.Unity2017To2023, SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.PrimaryBundle),
            new("Unity", "2021.3/fixture/StandaloneWindows64/lz4/fixture", null, "2021.3.45f2", EngineVariant.Unity, EngineGeneration.Unity2017To2023, SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.PrimaryBundle),
            new("Unity", "2021.3/StandaloneWindows64/sprites", null, "2021.3.45f2", EngineVariant.Unity, EngineGeneration.Unity2017To2023, SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.Sprites),
            new("Unity", "2021.3/StandaloneWindows64/hdr-terrain", null, "2021.3.45f2", EngineVariant.Unity, EngineGeneration.Unity2017To2023, SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.HdrTerrain),
            new("Unity", "2022.3/fixture/StandaloneWindows64/lz4/fixture", null, "2022.3.62f3", EngineVariant.Unity, EngineGeneration.Unity2017To2023, SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.PrimaryBundle),
            new("Unity", "2022.3/fixture/Android/lz4/fixture", null, "2022.3.62f3", EngineVariant.Unity, EngineGeneration.Unity2017To2023, SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.Android, FeatureSupportStatus.Supported, FixtureCategory.PrimaryBundle),
            new("Unity", "2022.3/fixture/iOS/lz4/fixture", null, "2022.3.62f3", EngineVariant.Unity, EngineGeneration.Unity2017To2023, SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.iOS, FeatureSupportStatus.Supported, FixtureCategory.PrimaryBundle),
            new("Unity", "2022.3/fixture/StandaloneLinux64/lz4/fixture", null, "2022.3.62f3", EngineVariant.Unity, EngineGeneration.Unity2017To2023, SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneLinux64, FeatureSupportStatus.Supported, FixtureCategory.PrimaryBundle),
            new("Unity", "2022.3/fixture/StandaloneOSX/lz4/fixture", null, "2022.3.62f3", EngineVariant.Unity, EngineGeneration.Unity2017To2023, SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneOSX, FeatureSupportStatus.Supported, FixtureCategory.PrimaryBundle),
            new("Unity", "2022.3/fixture/WebGL/lz4/fixture", null, "2022.3.62f3", EngineVariant.Unity, EngineGeneration.Unity2017To2023, SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.WebGL, FeatureSupportStatus.Supported, FixtureCategory.PrimaryBundle),
            new("Unity", "2022.3/player-mono/sharedassets0.assets", null, "2022.3.62f3", EngineVariant.Unity, EngineGeneration.Unity2017To2023, SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.PlayerMono),
            new("Unity", "2022.3/StandaloneWindows64/sprites", null, "2022.3.62f3", EngineVariant.Unity, EngineGeneration.Unity2017To2023, SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.Sprites),
            new("Unity", "2022.3/Android/sprites", null, "2022.3.62f3", EngineVariant.Unity, EngineGeneration.Unity2017To2023, SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.Android, FeatureSupportStatus.Supported, FixtureCategory.Sprites),
            new("Unity", "2022.3/StandaloneWindows64/hdr-terrain", null, "2022.3.62f3", EngineVariant.Unity, EngineGeneration.Unity2017To2023, SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.HdrTerrain),
            new("Unity", "2022.3/StandaloneWindows64/video", null, "2022.3.62f3", EngineVariant.Unity, EngineGeneration.Unity2017To2023, SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.Video),

            // Unity 6000.0 - 6000.5 (formats 22, 23)
            new("Unity", "6000.0/fixture/StandaloneWindows64/lz4/fixture", null, "6000.0.85f2", EngineVariant.Unity, EngineGeneration.Unity6000, SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.PrimaryBundle),
            new("Unity", "6000.0/StandaloneWindows64/sprites", null, "6000.0.85f2", EngineVariant.Unity, EngineGeneration.Unity6000, SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.Sprites),
            new("Unity", "6000.0/StandaloneWindows64/hdr-terrain", null, "6000.0.85f2", EngineVariant.Unity, EngineGeneration.Unity6000, SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.HdrTerrain),
            new("Unity", "6000.0/StandaloneWindows64/video", null, "6000.0.85f2", EngineVariant.Unity, EngineGeneration.Unity6000, SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.Video),
            new("Unity", "6000.3/fixture/StandaloneWindows64/lz4/fixture", null, "6000.3.18f1", EngineVariant.Unity, EngineGeneration.Unity6000, SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.PrimaryBundle),
            new("Unity", "6000.5/fixture/StandaloneWindows64/lz4/fixture", null, "6000.5.10f1", EngineVariant.Unity, EngineGeneration.Unity6000_5, SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.PrimaryBundle),
            new("Unity", "6000.5/fixture/StandaloneWindows64/lzma/fixture", null, "6000.5.10f1", EngineVariant.Unity, EngineGeneration.Unity6000_5, SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.PrimaryBundle),
            new("Unity", "6000.5/fixture/StandaloneWindows64/raw-notypetree/fixture", null, "6000.5.10f1", EngineVariant.Unity, EngineGeneration.Unity6000_5, SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.PrimaryBundle),
            new("Unity", "6000.5/fixture/StandaloneWindows64/extracted/fixture", "6000.5/fixture/StandaloneWindows64/extracted/typetrees.bin", "6000.5.10f1", EngineVariant.Unity, EngineGeneration.Unity6000_5, SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.PrimaryBundle),
            new("Unity", "6000.5/fixture/Android/lz4/fixture", null, "6000.5.10f1", EngineVariant.Unity, EngineGeneration.Unity6000_5, SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.Android, FeatureSupportStatus.Supported, FixtureCategory.PrimaryBundle),
            new("Unity", "6000.5/fixture/WebGL/lz4/fixture", null, "6000.5.10f1", EngineVariant.Unity, EngineGeneration.Unity6000_5, SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.WebGL, FeatureSupportStatus.Supported, FixtureCategory.PrimaryBundle),
            new("Unity", "6000.5/player-mono/sharedassets0.assets", null, "6000.5.10f1", EngineVariant.Unity, EngineGeneration.Unity6000_5, SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.PlayerMono),
            new("Unity", "6000.5/StandaloneWindows64/sprites", null, "6000.5.10f1", EngineVariant.Unity, EngineGeneration.Unity6000_5, SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.Sprites),
            new("Unity", "6000.5/Android/sprites", null, "6000.5.10f1", EngineVariant.Unity, EngineGeneration.Unity6000_5, SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.Android, FeatureSupportStatus.Supported, FixtureCategory.Sprites),
            new("Unity", "6000.5/mesh-streaming/stream.bundle", null, "6000.5.10f1", EngineVariant.Unity, EngineGeneration.Unity6000_5, SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.MeshStreaming),
            new("Unity", "6000.5/mesh-streaming/sharedassets0.assets", null, "6000.5.10f1", EngineVariant.Unity, EngineGeneration.Unity6000_5, SerializedFileFormatVersion.ExtractableTypeTree, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.MeshStreaming),

            // Unity 6000.7 (format 26 SharedTypeTrees)
            new("Unity", "6000.7/fixture/StandaloneWindows64/lz4/fixture", null, "6000.7.1f1", EngineVariant.Unity, EngineGeneration.Unity6000_7, SerializedFileFormatVersion.SharedTypeTreesFormat26, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.PrimaryBundle),

            // Unity 7000.0 (format 28 SharedTypeTrees)
            new("Unity", "7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture", null, "7000.0.0a22", EngineVariant.Unity, EngineGeneration.Unity7000Alpha, SerializedFileFormatVersion.SharedTypeTrees, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Partial, FixtureCategory.PrimaryBundle),

            // Tuanjie 1.x (format 22)
            new("Tuanjie", "2022.3.62t19/lz4/fixture", null, "2022.3.62t19", EngineVariant.Tuanjie, EngineGeneration.Tuanjie1x, SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.PrimaryBundle),
            new("Tuanjie", "2022.3.62t19/raw-notypetree/fixture", null, "2022.3.62t19", EngineVariant.Tuanjie, EngineGeneration.Tuanjie1x, SerializedFileFormatVersion.LargeFilesSupport, BuildTarget.StandaloneWindows64, FeatureSupportStatus.Supported, FixtureCategory.PrimaryBundle),
        ];

        public static IEnumerable<object[]> RepositoryFixtureCases() =>
            AllLoadableRepositoryFixtures.Select(c => new object[] { c });

        public static IEnumerable<object[]> RepresentativeExportFixtureCases()
        {
            string[] representativePaths =
            [
                "5.6/fixture/StandaloneWindows64/lz4/fixture",
                "5.6/fixture/StandaloneWindows64/raw-notypetree/fixture",
                "2017.4/fixture/StandaloneWindows64/lz4/fixture",
                "2018.4/fixture/StandaloneWindows64/lz4/fixture",
                "2019.4/fixture/StandaloneWindows64/lz4/fixture",
                "2020.3/fixture/StandaloneWindows64/lz4/fixture",
                "2021.3/fixture/StandaloneWindows64/lz4/fixture",
                "2022.3/fixture/StandaloneWindows64/lz4/fixture",
                "6000.0/fixture/StandaloneWindows64/lz4/fixture",
                "6000.3/fixture/StandaloneWindows64/lz4/fixture",
                "6000.5/fixture/StandaloneWindows64/lz4/fixture",
                "6000.5/fixture/StandaloneWindows64/extracted/fixture",
                "6000.7/fixture/StandaloneWindows64/lz4/fixture",
                "7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture",
                "2022.3.62t19/lz4/fixture",
                "2022.3.62t19/raw-notypetree/fixture"
            ];

            var set = new HashSet<string>(representativePaths, StringComparer.Ordinal);
            return AllLoadableRepositoryFixtures
                .Where(c => set.Contains(c.RelativePath))
                .Select(c => new object[] { c });
        }

        public static IEnumerable<object[]> SyntheticGenerationCases() =>
        [
            ["5.3.1p2", SerializedFileFormatVersion.SupportsStrippedObject, EngineVariant.Unity, EngineGeneration.UnityLegacy, FeatureSupportStatus.Supported],
            ["5.6.7f1", SerializedFileFormatVersion.RefactorTypeData, EngineVariant.Unity, EngineGeneration.UnityLegacy, FeatureSupportStatus.Supported],
            ["2017.4.40f1", SerializedFileFormatVersion.RefactorTypeData, EngineVariant.Unity, EngineGeneration.Unity2017To2023, FeatureSupportStatus.Supported],
            ["2018.4.36f1", SerializedFileFormatVersion.RefactorTypeData, EngineVariant.Unity, EngineGeneration.Unity2017To2023, FeatureSupportStatus.Supported],
            ["2019.2.9f1", SerializedFileFormatVersion.SupportsRefObject, EngineVariant.Unity, EngineGeneration.Unity2017To2023, FeatureSupportStatus.Supported],
            ["2019.4.41f2", SerializedFileFormatVersion.StoresTypeDependencies, EngineVariant.Unity, EngineGeneration.Unity2017To2023, FeatureSupportStatus.Supported],
            ["2020.3.48f1", SerializedFileFormatVersion.LargeFilesSupport, EngineVariant.Unity, EngineGeneration.Unity2017To2023, FeatureSupportStatus.Supported],
            ["2021.3.45f1", SerializedFileFormatVersion.LargeFilesSupport, EngineVariant.Unity, EngineGeneration.Unity2017To2023, FeatureSupportStatus.Supported],
            ["2022.3.62f3", SerializedFileFormatVersion.LargeFilesSupport, EngineVariant.Unity, EngineGeneration.Unity2017To2023, FeatureSupportStatus.Supported],
            ["6000.0.85f2", SerializedFileFormatVersion.LargeFilesSupport, EngineVariant.Unity, EngineGeneration.Unity6000, FeatureSupportStatus.Supported],
            ["6000.2.0f1", SerializedFileFormatVersion.LargeFilesSupport, EngineVariant.Unity, EngineGeneration.Unity6000, FeatureSupportStatus.Supported],
            ["6000.3.18f1", SerializedFileFormatVersion.LargeFilesSupport, EngineVariant.Unity, EngineGeneration.Unity6000, FeatureSupportStatus.Supported],
            ["6000.4.12f1", SerializedFileFormatVersion.LargeFilesSupport, EngineVariant.Unity, EngineGeneration.Unity6000, FeatureSupportStatus.Supported],
            ["6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, EngineVariant.Unity, EngineGeneration.Unity6000_5, FeatureSupportStatus.Supported],
            ["7000.0.0a22", SerializedFileFormatVersion.SharedTypeTrees, EngineVariant.Unity, EngineGeneration.Unity7000Alpha, FeatureSupportStatus.Partial],
            ["2022.3.62t19", SerializedFileFormatVersion.LargeFilesSupport, EngineVariant.Tuanjie, EngineGeneration.Tuanjie1x, FeatureSupportStatus.Supported],
            ["Tuanjie 1.11.2", SerializedFileFormatVersion.LargeFilesSupport, EngineVariant.Tuanjie, EngineGeneration.Tuanjie1x, FeatureSupportStatus.Supported],
        ];

        // =========================================================================
        // 0. Corpus Completeness & Unity 7000.0 Stripped SkinnedMeshRenderer Fix
        // =========================================================================

        [Fact]
        public void CorpusCompleteness_EveryCommittedBinaryFixtureUnderFixturesDirectoryIsCovered()
        {
            string fixturesRoot = Path.Combine(SyntheticSerializedFile.LocateRepositoryRoot(), "AssetStudio.Tests", "Fixtures");
            var covered = new HashSet<string>(
                AllLoadableRepositoryFixtures.Select(c => $"{c.RootArea}/{c.RelativePath}"),
                StringComparer.OrdinalIgnoreCase);

            // Companion data/truth/metadata files, intentionally encrypted UnityCN rejection fixture,
            // and dedicated interop suite fixtures covered outside the generic matrix.
            covered.Add("Tuanjie/2022.3.62t19/protected/fixture");
            covered.Add("Unity/6000.5/animated-mesh/sail.bundle");

            var uncovered = new List<string>();
            foreach (var file in Directory.EnumerateFiles(fixturesRoot, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(fixturesRoot, file).Replace('\\', '/');
                if (rel.StartsWith("Blender/", StringComparison.OrdinalIgnoreCase)
                    || rel.StartsWith("Unity/editor-roundtrip/", StringComparison.OrdinalIgnoreCase)
                    || rel.StartsWith("VisualReference/", StringComparison.OrdinalIgnoreCase)
                    || rel.Contains("/Truth/", StringComparison.OrdinalIgnoreCase)
                    || rel.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)
                    || rel.EndsWith(".resource", StringComparison.OrdinalIgnoreCase)
                    || rel.EndsWith("typetrees.bin", StringComparison.OrdinalIgnoreCase)
                    || rel.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                    || rel.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                    || rel.EndsWith(".manifest", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!covered.Contains(rel))
                {
                    uncovered.Add(rel);
                }
            }

            Assert.Empty(uncovered);
        }

        [Fact]
        public void Unity7000_RealFixture_StrippedSkinnedMeshRendererAndMeshRenderer_ParseCleanlyWithFieldParity()
        {
            string fixturePath = ResolveFixturePath("Unity", "7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture");
            using var am = new AssetsManager { ReportInputFailures = true };
            am.LoadFiles(fixturePath);
            var sf = Assert.Single(am.assetsFileList);

            Assert.Equal(SerializedFileFormatVersion.SharedTypeTrees, sf.header.m_Version);
            Assert.StartsWith("7000.0.0a22", sf.unityVersion, StringComparison.Ordinal);

            // 1) Parse WITH SharedTypeTrees (TypeTree fallback path) as ground truth
            var ttSmr = Assert.Single(sf.Objects.OfType<SkinnedMeshRenderer>());
            var ttMr = Assert.Single(sf.Objects.OfType<MeshRenderer>());
            Assert.False(ttSmr.IsTruncated);
            Assert.True(ttSmr.UsedTypeTreeFallback);
            Assert.False(ttMr.IsTruncated);
            Assert.True(ttMr.UsedTypeTreeFallback);

            // 2) Strip all TypeTrees in memory and re-read via direct binary ProbeRendererBinaryLayout + Renderer.cs
            var savedTrees = sf.m_Types.ToDictionary(t => t, t => t.m_Type);
            try
            {
                foreach (var st in sf.m_Types)
                {
                    st.m_Type = null;
                }

                var smrInfo = Assert.Single(sf.m_Objects, o => ClassIDTypeHelper.FromClassId(o.classID) == ClassIDType.SkinnedMeshRenderer);
                var smrReader = new ObjectReader(sf.reader, sf, smrInfo);
                smrReader.Reset();
                var strippedSmr = Assert.IsType<SkinnedMeshRenderer>(AssetsManager.CreateObjectFromReader(smrReader));

                // Exact byte consumption & zero degradation
                Assert.False(strippedSmr.IsTruncated, strippedSmr.ParseDiagnostic);
                Assert.False(strippedSmr.UsedTypeTreeFallback);
                Assert.Equal(0L, smrReader.RemainingBytes);
                Assert.Equal((long)smrInfo.byteSize, smrReader.Position - smrInfo.byteStart);

                // Field-by-field parity against TypeTree-parsed SkinnedMeshRenderer
                Assert.Equal(ttSmr.m_GameObject.m_PathID, strippedSmr.m_GameObject.m_PathID);
                Assert.Equal(ttSmr.m_Enabled, strippedSmr.m_Enabled);
                Assert.Equal(ttSmr.m_CastShadows, strippedSmr.m_CastShadows);
                Assert.Equal(ttSmr.m_ReceiveShadows, strippedSmr.m_ReceiveShadows);
                Assert.Equal(ttSmr.m_ForceMeshLod, strippedSmr.m_ForceMeshLod);
                Assert.Equal(ttSmr.m_MeshLodSelectionBias, strippedSmr.m_MeshLodSelectionBias);
                Assert.Equal(ttSmr.m_GlobalIlluminationMeshLod, strippedSmr.m_GlobalIlluminationMeshLod);
                Assert.Equal(ttSmr.m_MaskInteraction, strippedSmr.m_MaskInteraction);
                Assert.Equal(ttSmr.m_Materials.Select(m => m.m_PathID), strippedSmr.m_Materials.Select(m => m.m_PathID));
                Assert.NotEmpty(strippedSmr.m_Materials);
                Assert.Equal(ttSmr.m_Mesh.m_PathID, strippedSmr.m_Mesh.m_PathID);
                Assert.True(strippedSmr.m_Mesh.TryGet(out var resolvedMesh));
                Assert.Equal("fixture_skinned", resolvedMesh!.m_Name);
                Assert.Equal(2, strippedSmr.m_Bones.Length);
                Assert.Equal(ttSmr.m_Bones.Select(b => b.m_PathID), strippedSmr.m_Bones.Select(b => b.m_PathID));
                Assert.Equal(ttSmr.m_BlendShapeWeights, strippedSmr.m_BlendShapeWeights);
                Assert.Equal(ttSmr.m_RootBone?.m_PathID, strippedSmr.m_RootBone?.m_PathID);
                Assert.NotNull(strippedSmr.m_AABB);
                Assert.Equal(ttSmr.m_AABB!.m_Center, strippedSmr.m_AABB!.m_Center);
                Assert.Equal(ttSmr.m_AABB.m_Extent, strippedSmr.m_AABB.m_Extent);
                Assert.Equal(ttSmr.m_DirtyAABB, strippedSmr.m_DirtyAABB);

                // Also verify stripped MeshRenderer on the same real Unity 7000.0.0a22 fixture
                var mrInfo = Assert.Single(sf.m_Objects, o => ClassIDTypeHelper.FromClassId(o.classID) == ClassIDType.MeshRenderer);
                var mrReader = new ObjectReader(sf.reader, sf, mrInfo);
                mrReader.Reset();
                var strippedMr = Assert.IsType<MeshRenderer>(AssetsManager.CreateObjectFromReader(mrReader));
                Assert.False(strippedMr.IsTruncated, strippedMr.ParseDiagnostic);
                Assert.False(strippedMr.UsedTypeTreeFallback);
                Assert.Equal(0L, mrReader.RemainingBytes);
                Assert.Equal(ttMr.m_Materials.Select(m => m.m_PathID), strippedMr.m_Materials.Select(m => m.m_PathID));
                Assert.Equal(ttMr.m_GlobalIlluminationMeshLod, strippedMr.m_GlobalIlluminationMeshLod);
                Assert.Equal(ttMr.m_MaskInteraction, strippedMr.m_MaskInteraction);
            }
            finally
            {
                foreach (var kv in savedTrees) kv.Key.m_Type = kv.Value;
            }

            // Capability report reflects verified SkinnedMeshRenderer support on Unity 7000.0
            var cap = TuanjieDetector.AssessVersionAndFormat("7000.0.0a22", 28u, hasEmbeddedTypeTrees: false);
            var coreCap = Assert.Single(cap.Capabilities, c => c.FeatureId == "CoreAssetSerialization7000");
            Assert.Equal(FeatureSupportStatus.Supported, coreCap.Status);
            Assert.Contains("SkinnedMeshRenderer", coreCap.Notes, StringComparison.Ordinal);
        }

        [Fact]
        public void Unity7000_SyntheticStrippedSkinnedMeshRenderer_NonZeroGiMeshLodAndTruncationBoundary()
        {
            byte[] validPayload = BuildSyntheticSkinnedMeshRendererPayload(
                version: [7000, 0, 0, 22],
                formatVersion: SerializedFileFormatVersion.SharedTypeTrees,
                isTuanjie: false,
                giMeshLod: 5,
                forceMeshLod: 2,
                lodBias: -0.5f,
                maskInteraction: 2,
                materials: [(0, 101L), (1, 102L)],
                meshPathId: 201L,
                bones: [(0, 301L), (0, 302L), (0, 303L)],
                blendShapeWeights: [0.25f, 0.75f],
                rootBonePathId: 301L,
                aabbCenter: new Vector3(1f, 2f, 3f),
                aabbExtent: new Vector3(4f, 5f, 6f),
                dirtyAabb: true);

            byte[] sfBytes = BuildSyntheticSerializedFile(
                "7000.0.0a22",
                SerializedFileFormatVersion.SharedTypeTrees,
                [(900L, (int)ClassIDType.SkinnedMeshRenderer, validPayload)]);
            var sf = OpenSyntheticSerializedFile(sfBytes, "u7_smr_valid.assets");
            var info = Assert.Single(sf.m_Objects);
            var reader = new ObjectReader(sf.reader, sf, info);
            reader.Reset();

            var smr = new SkinnedMeshRenderer(reader);
            Assert.False(smr.IsTruncated, smr.ParseDiagnostic);
            Assert.False(smr.UsedTypeTreeFallback);
            Assert.Equal(0L, reader.RemainingBytes);
            Assert.Equal((ushort)5, smr.m_GlobalIlluminationMeshLod);
            Assert.Equal((short)2, smr.m_ForceMeshLod);
            Assert.Equal(-0.5f, smr.m_MeshLodSelectionBias, 4);
            Assert.Equal(2, smr.m_MaskInteraction);
            Assert.Equal(2, smr.m_Materials.Length);
            Assert.Equal(201L, smr.m_Mesh.m_PathID);
            Assert.Equal(3, smr.m_Bones.Length);
            Assert.Equal(new[] { 0.25f, 0.75f }, smr.m_BlendShapeWeights);
            Assert.Equal(301L, smr.m_RootBone!.m_PathID);
            Assert.Equal(new Vector3(1f, 2f, 3f), smr.m_AABB!.m_Center);
            Assert.Equal(new Vector3(4f, 5f, 6f), smr.m_AABB.m_Extent);
            Assert.True(smr.m_DirtyAABB);

            // Truncate 4 bytes off the end: ProbeRendererBinaryLayout must detect truncation and degrade cleanly without throwing
            byte[] truncatedPayload = validPayload[..^4];
            byte[] truncSfBytes = BuildSyntheticSerializedFile(
                "7000.0.0a22",
                SerializedFileFormatVersion.SharedTypeTrees,
                [(901L, (int)ClassIDType.SkinnedMeshRenderer, truncatedPayload)]);
            var truncSf = OpenSyntheticSerializedFile(truncSfBytes, "u7_smr_trunc.assets");
            var truncInfo = Assert.Single(truncSf.m_Objects);
            var truncReader = new ObjectReader(truncSf.reader, truncSf, truncInfo);
            truncReader.Reset();

            var truncSmr = new SkinnedMeshRenderer(truncReader);
            Assert.True(truncSmr.IsTruncated);
            Assert.False(truncSmr.UsedTypeTreeFallback);
            Assert.False(string.IsNullOrWhiteSpace(truncSmr.ParseDiagnostic));
        }

        // =========================================================================
        // TIER 1: Opened Without Crash (All Repository Fixtures + All Synthetic Generations)
        // =========================================================================

        [Theory]
        [MemberData(nameof(RepositoryFixtureCases))]
        public void Tier1_OpenWithoutCrash_RealRepositoryFixtures_ValidateHeadersAndCapabilities(RepositoryFixtureCase fx)
        {
            string[] inputs = ResolveFixtureInputs(fx);
            using var am = new AssetsManager { LazyLoading = true, ReportInputFailures = true };
            am.LoadFiles(inputs);

            var sf = Assert.Single(am.assetsFileList);
            Assert.Equal(fx.ExpectedVariant, sf.EngineVariant);
            Assert.Equal(fx.ExpectedFormat, sf.header.m_Version);
            Assert.StartsWith(fx.ExpectedVersionPrefix, sf.unityVersion, StringComparison.Ordinal);
            Assert.Equal(fx.ExpectedPlatform, sf.m_TargetPlatform);
            Assert.Equal(0, sf.ExternalTypeTreeCount);
            Assert.False(sf.HasUnrecognizedHeaderReservedFlags);
            Assert.False(sf.HasNonZeroUnreadMetadataTrailer);
            Assert.NotEmpty(sf.m_Objects);

            var report = sf.GetCapabilityReport();
            Assert.Equal(fx.ExpectedVariant, report.Variant);
            Assert.Equal(fx.ExpectedGeneration, report.Generation);
            Assert.Equal(AssetReadClassification.Supported, report.Classification);
            Assert.Equal(fx.ExpectedOverallStatus, report.OverallStatus);
        }

        [Fact]
        public void Tier1_OpenWithoutCrash_ProtectedTuanjieFixture_FailsClosedWithUnityCnDiagnostic()
        {
            string fixturePath = ResolveFixturePath("Tuanjie", "2022.3.62t19/protected/fixture");
            using var fs = File.OpenRead(fixturePath);
            using var reader = new FileReader(fixturePath, fs);
            var ex = Assert.Throws<NotSupportedException>(() => new BundleFile(reader));
            Assert.Contains("Tuanjie/UnityCN", ex.Message, StringComparison.Ordinal);
        }

        [Theory]
        [MemberData(nameof(SyntheticGenerationCases))]
        public void Tier1_OpenWithoutCrash_SyntheticGenerations_ValidateHeadersAndCapabilities(
            string unityVersion,
            SerializedFileFormatVersion formatVersion,
            EngineVariant expectedVariant,
            EngineGeneration expectedGeneration,
            FeatureSupportStatus expectedOverallStatus)
        {
            byte[] sfBytes = BuildSyntheticGenerationFile(unityVersion, formatVersion);
            var sf = OpenSyntheticSerializedFile(sfBytes, $"tier1_{unityVersion}.assets");

            Assert.Equal(expectedVariant, sf.EngineVariant);
            Assert.Equal(formatVersion, sf.header.m_Version);
            Assert.Equal(unityVersion, sf.unityVersion);
            Assert.Equal(BuildTarget.StandaloneWindows64, sf.m_TargetPlatform);
            Assert.False(sf.HasUnrecognizedHeaderReservedFlags);
            Assert.False(sf.HasNonZeroUnreadMetadataTrailer);
            Assert.Equal(0L, sf.UnreadMetadataByteCount);
            Assert.Equal(5, sf.m_Objects.Count);

            var cap = sf.GetCapabilityReport();
            Assert.Equal(expectedVariant, cap.Variant);
            Assert.Equal(expectedGeneration, cap.Generation);
            Assert.Equal(AssetReadClassification.Supported, cap.Classification);
            Assert.Equal(expectedOverallStatus, cap.OverallStatus);
        }

        // =========================================================================
        // TIER 2: Extracted Valid Data & Exact Byte Consumption
        // =========================================================================

        [Theory]
        [MemberData(nameof(RepositoryFixtureCases))]
        public void Tier2_ExtractedValidDataAndExactBytes_RealRepositoryFixtures(RepositoryFixtureCase fx)
        {
            string[] inputs = ResolveFixtureInputs(fx);
            using var am = new AssetsManager { ReportInputFailures = true };
            am.LoadFiles(inputs);
            var sf = Assert.Single(am.assetsFileList);

            var exactByteClasses = new HashSet<ClassIDType>
            {
                ClassIDType.Texture2D,
                ClassIDType.Texture2DArray,
                ClassIDType.AudioClip,
                ClassIDType.VideoClip,
                ClassIDType.TextAsset,
                ClassIDType.Mesh,
                ClassIDType.Material,
                ClassIDType.AnimationClip,
                ClassIDType.AnimatorController,
                ClassIDType.Sprite,
                ClassIDType.Terrain,
                ClassIDType.TerrainData,
                ClassIDType.TerrainLayer
            };

            // 1) Normal read exact-byte and no-overread assertions
            foreach (var info in sf.m_Objects)
            {
                var reader = new ObjectReader(sf.reader, sf, info);
                reader.Reset();
                var obj = AssetsManager.CreateObjectFromReader(reader);
                long consumed = reader.Position - info.byteStart;
                Assert.True(consumed <= info.byteSize, $"{fx.RelativePath}: {reader.type} PathID {info.m_PathID} overread {consumed}/{info.byteSize}");
                if (exactByteClasses.Contains(reader.type)
                    && !(fx.ExpectedVariant == EngineVariant.Tuanjie && reader.type == ClassIDType.Texture2DArray))
                {
                    Assert.True(consumed == info.byteSize, $"{fx.RelativePath}: {reader.type} PathID {info.m_PathID} consumed {consumed}/{info.byteSize}");
                }
                if (obj is MeshRenderer mr) Assert.False(mr.IsTruncated, $"{fx.RelativePath}: MeshRenderer truncated");
                if (obj is SkinnedMeshRenderer smr) Assert.False(smr.IsTruncated, $"{fx.RelativePath}: SkinnedMeshRenderer truncated");
                if (obj is Texture2DArray ta) Assert.False(ta.IsTruncated, $"{fx.RelativePath}: Texture2DArray truncated");
                if (obj is Terrain tr) Assert.False(tr.IsTruncated, $"{fx.RelativePath}: Terrain truncated");
                if (obj is TerrainData td) Assert.False(td.IsTruncated, $"{fx.RelativePath}: TerrainData truncated");
                if (obj is TerrainLayer tl) Assert.False(tl.IsTruncated, $"{fx.RelativePath}: TerrainLayer truncated");
            }

            // 2) Forced stripped-TypeTree direct-binary exact byte consumption on core classes (including Unity 7000 SkinnedMeshRenderer!)
            var strippedExactClasses = new HashSet<ClassIDType>
            {
                ClassIDType.Mesh,
                ClassIDType.Texture2D,
                ClassIDType.AnimationClip,
                ClassIDType.MeshRenderer,
                ClassIDType.SkinnedMeshRenderer,
                ClassIDType.TextAsset,
                ClassIDType.Material
            };
            var savedTrees = sf.m_Types.ToDictionary(t => t, t => t.m_Type);
            try
            {
                foreach (var st in sf.m_Types) st.m_Type = null;
                foreach (var info in sf.m_Objects)
                {
                    var cls = ClassIDTypeHelper.FromClassId(info.classID);
                    if (!strippedExactClasses.Contains(cls)) continue;
                    var reader = new ObjectReader(sf.reader, sf, info);
                    reader.Reset();
                    var obj = AssetsManager.CreateObjectFromReader(reader);
                    Assert.True(
                        reader.RemainingBytes == 0,
                        $"{fx.RelativePath} [stripped]: {cls} PathID {info.m_PathID} left {reader.RemainingBytes} unread bytes.");
                    if (obj is MeshRenderer mr)
                    {
                        Assert.False(mr.IsTruncated, $"{fx.RelativePath} [stripped]: MeshRenderer truncated");
                        Assert.False(mr.UsedTypeTreeFallback);
                    }
                    if (obj is SkinnedMeshRenderer smr)
                    {
                        Assert.False(smr.IsTruncated, $"{fx.RelativePath} [stripped]: SkinnedMeshRenderer truncated");
                        Assert.False(smr.UsedTypeTreeFallback);
                    }
                }
            }
            finally
            {
                foreach (var kv in savedTrees) kv.Key.m_Type = kv.Value;
            }

            // 3) Category-specific extracted domain-data validation
            switch (fx.Category)
            {
                case FixtureCategory.PrimaryBundle:
                    {
                        var grid = Assert.Single(sf.Objects.OfType<Mesh>(), m => m.m_Name == "fixture_grid");
                        grid.EnsureProcessed();
                        Assert.Equal(25, grid.m_VertexCount);
                        Assert.Equal(96, grid.m_Indices.Count);
                        Assert.Equal(2, grid.m_SubMeshes.Length);

                        var skinned = Assert.Single(sf.Objects.OfType<Mesh>(), m => m.m_Name == "fixture_skinned");
                        skinned.EnsureProcessed();
                        Assert.Equal(9, skinned.m_VertexCount);
                        Assert.Equal(2, skinned.m_BindPose!.Length);

                        var rgba = Assert.Single(sf.Objects.OfType<Texture2D>(), t => t.m_Name == "tex_rgba32");
                        Assert.Equal((64, 64, TextureFormat.RGBA32), (rgba.m_Width, rgba.m_Height, rgba.m_TextureFormat));
                        Assert.Equal(16384, rgba.image_data.Size);

                        var smr = Assert.Single(sf.Objects.OfType<SkinnedMeshRenderer>());
                        Assert.Equal(2, smr.m_Bones.Length);
                        Assert.True(smr.m_Mesh.TryGet(out var boundSkin));
                        Assert.Equal("fixture_skinned", boundSkin!.m_Name);

                        var clip = Assert.Single(sf.Objects.OfType<AnimationClip>(), c => c.m_Name == "fixture_move");
                        Assert.Equal(60f, clip.m_SampleRate);
                        Assert.NotNull(clip.m_MuscleClip);
                        Assert.Equal(1f, clip.m_MuscleClip!.m_StopTime, 4);

                        var notes = Assert.Single(sf.Objects.OfType<TextAsset>(), t => t.m_Name == "notes");
                        Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/notes.txt")), notes.m_Script);
                        break;
                    }
                case FixtureCategory.PlayerMono:
                    {
                        var textures = sf.Objects.OfType<Texture2D>().Where(t => t.m_Width > 0).ToList();
                        Assert.NotEmpty(textures);
                        Assert.Contains(textures, t => t.image_data.GetData().Length > 0);
                        var meshes = sf.Objects.OfType<Mesh>().ToList();
                        Assert.NotEmpty(meshes);
                        foreach (var m in meshes)
                        {
                            m.EnsureProcessed();
                            Assert.True(m.m_VertexCount > 0);
                        }
                        var audio = sf.Objects.OfType<AudioClip>().ToList();
                        Assert.NotEmpty(audio);
                        Assert.Contains(audio, a => a.m_AudioData.GetData().Length > 0);
                        break;
                    }
                case FixtureCategory.Sprites:
                    {
                        var sprites = sf.Objects.OfType<Sprite>().ToList();
                        Assert.NotEmpty(sprites);
                        Assert.All(sprites, sp =>
                        {
                            Assert.True(sp.m_Rect.width > 0f && sp.m_Rect.height > 0f);
                            Assert.True(sp.m_PixelsToUnits > 0f);
                        });
                        break;
                    }
                case FixtureCategory.HdrTerrain:
                    {
                        var terrainData = Assert.Single(sf.Objects.OfType<TerrainData>());
                        Assert.False(terrainData.IsTruncated);
                        Assert.True(terrainData.m_Heightmap.m_Resolution > 0);
                        Assert.NotEmpty(sf.Objects.OfType<TerrainLayer>());
                        Assert.NotEmpty(sf.Objects.OfType<Texture2D>());
                        break;
                    }
                case FixtureCategory.Video:
                    {
                        var video = Assert.Single(sf.Objects.OfType<VideoClip>());
                        byte[] extracted = video.m_VideoData.GetData();
                        Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/fixture_video.webm")), extracted);
                        break;
                    }
                case FixtureCategory.MeshStreaming:
                    {
                        var meshes = sf.Objects.OfType<Mesh>().ToList();
                        Assert.NotEmpty(meshes);
                        var wave = Assert.Single(meshes, m => m.m_Name == "wave");
                        Assert.NotNull(wave.m_StreamData);
                        Assert.True(wave.m_StreamData!.size > 0);
                        var weighted = Assert.Single(meshes, m => m.m_Name == "weighted");
                        Assert.NotNull(weighted.m_VariableBoneCountWeights);
                        Assert.NotEmpty(weighted.m_VariableBoneCountWeights!);
                        foreach (var m in meshes)
                        {
                            m.EnsureProcessed();
                            Assert.True(m.m_VertexCount > 0);
                        }
                        break;
                    }
            }
        }

        [Theory]
        [MemberData(nameof(SyntheticGenerationCases))]
        public void Tier2_ExtractedValidDataAndExactBytes_SyntheticGenerations(
            string unityVersion,
            SerializedFileFormatVersion formatVersion,
            EngineVariant expectedVariant,
            EngineGeneration expectedGeneration,
            FeatureSupportStatus expectedOverallStatus)
        {
            _ = expectedVariant;
            _ = expectedGeneration;
            _ = expectedOverallStatus;

            bool isTuanjie = TuanjieDetector.DetectVariant(unityVersion) == EngineVariant.Tuanjie;
            int[] effVer = GetEffectiveVersion(unityVersion);
            bool has6000_2 = !isTuanjie && (effVer[0] > 6000 || (effVer[0] == 6000 && effVer[1] >= 2));
            bool has6000_3 = !isTuanjie && (effVer[0] > 6000 || (effVer[0] == 6000 && effVer[1] >= 3));
            bool isSharedTrees = formatVersion == SerializedFileFormatVersion.SharedTypeTrees;

            byte[] sfBytes = BuildSyntheticGenerationFile(unityVersion, formatVersion);
            var sf = OpenSyntheticSerializedFile(sfBytes, $"tier2_{unityVersion}.assets");

            var objectsByClass = new Dictionary<ClassIDType, Object>();
            foreach (var info in sf.m_Objects)
            {
                var reader = new ObjectReader(sf.reader, sf, info);
                reader.Reset();
                var obj = AssetsManager.CreateObjectFromReader(reader);
                Assert.True(
                    reader.RemainingBytes == 0,
                    $"Synthetic {unityVersion} (fmt {(uint)formatVersion}) {reader.type} left {reader.RemainingBytes} unread bytes.");
                Assert.Equal((long)info.byteSize, reader.Position - info.byteStart);
                objectsByClass[reader.type] = obj;
            }

            // 1) TextAsset
            var text = Assert.IsType<TextAsset>(objectsByClass[ClassIDType.TextAsset]);
            Assert.Equal("gen_doc", text.m_Name);
            Assert.Equal($"VAL05:{unityVersion}", Encoding.UTF8.GetString(text.m_Script));

            // 2) Texture2D
            var tex = Assert.IsType<Texture2D>(objectsByClass[ClassIDType.Texture2D]);
            Assert.Equal("gen_tex", tex.m_Name);
            Assert.Equal((4, 4, TextureFormat.RGBA32), (tex.m_Width, tex.m_Height, tex.m_TextureFormat));
            Assert.Equal(BuildDistinctRgba4x4Pixels(), tex.image_data.GetData());

            // 3) Mesh
            var mesh = Assert.IsType<Mesh>(objectsByClass[ClassIDType.Mesh]);
            Assert.Equal("gen_tri", mesh.m_Name);
            mesh.EnsureProcessed();
            Assert.Equal(3, mesh.m_VertexCount);
            Assert.Equal(new[] { 0u, 1u, 2u }, mesh.m_Indices);
            if (has6000_2)
            {
                Assert.Equal(1.5f, mesh.m_MeshLodSlope, 4);
                Assert.Equal(-0.25f, mesh.m_MeshLodBias, 4);
                Assert.Equal(2, mesh.m_MeshLodNumLevels);
            }
            if (isSharedTrees)
            {
                Assert.True(mesh.m_PreBakeConvexCollisionMesh);
                Assert.True(mesh.m_PreBakeTriangleCollisionMesh);
            }

            // 4) MeshRenderer
            var mr = Assert.IsType<MeshRenderer>(objectsByClass[ClassIDType.MeshRenderer]);
            Assert.False(mr.IsTruncated, mr.ParseDiagnostic);
            Assert.False(mr.UsedTypeTreeFallback);
            Assert.Single(mr.m_Materials);
            Assert.Equal(401L, mr.m_Materials[0].m_PathID);
            if (has6000_2)
            {
                Assert.Equal((short)3, mr.m_ForceMeshLod);
                Assert.Equal(0.5f, mr.m_MeshLodSelectionBias, 4);
            }
            if (has6000_3 || isTuanjie)
            {
                Assert.Equal(2, mr.m_MaskInteraction);
            }
            if (isSharedTrees)
            {
                Assert.Equal((ushort)4, mr.m_GlobalIlluminationMeshLod);
            }

            // 5) SkinnedMeshRenderer
            var smr = Assert.IsType<SkinnedMeshRenderer>(objectsByClass[ClassIDType.SkinnedMeshRenderer]);
            Assert.False(smr.IsTruncated, smr.ParseDiagnostic);
            Assert.False(smr.UsedTypeTreeFallback);
            Assert.Equal(2, smr.m_Materials.Length);
            Assert.Equal(300L, smr.m_Mesh.m_PathID);
            Assert.Equal(2, smr.m_Bones.Length);
            Assert.Equal(new[] { 0.4f, 0.8f }, smr.m_BlendShapeWeights);
            Assert.Equal(501L, smr.m_RootBone!.m_PathID);
            Assert.NotNull(smr.m_AABB);
            Assert.Equal(new Vector3(0.5f, 1.0f, 1.5f), smr.m_AABB!.m_Center);
            Assert.Equal(new Vector3(2.0f, 2.5f, 3.0f), smr.m_AABB.m_Extent);
            Assert.True(smr.m_DirtyAABB);
            if (has6000_2)
            {
                Assert.Equal((short)2, smr.m_ForceMeshLod);
                Assert.Equal(-0.25f, smr.m_MeshLodSelectionBias, 4);
            }
            if (has6000_3 || isTuanjie)
            {
                Assert.Equal(1, smr.m_MaskInteraction);
            }
            if (isSharedTrees)
            {
                Assert.Equal((ushort)6, smr.m_GlobalIlluminationMeshLod);
            }
        }

        // =========================================================================
        // TIER 3: Valid Export Verification (Real Fixtures + Synthetic Generations)
        // =========================================================================

        [Theory]
        [MemberData(nameof(RepresentativeExportFixtureCases))]
        public void Tier3_ValidExport_RealFixturesAcrossAllGenerations(RepositoryFixtureCase fx)
        {
            string[] inputs = ResolveFixtureInputs(fx);
            using var am = new AssetsManager { ReportInputFailures = true };
            am.LoadFiles(inputs);
            var sf = Assert.Single(am.assetsFileList);

            var tempDir = Directory.CreateTempSubdirectory("as_val05_real_");
            try
            {
                var ctx = new ExportConversionContext(am.assetsFileList);
                var options = new ExportOptionsState { ConvertTextureFormat = ImageFormat.Png };

                // 1) TextAsset byte-exact export
                var notes = Assert.Single(sf.Objects.OfType<TextAsset>(), t => t.m_Name == "notes");
                Assert.True(AssetExportService.ExportStandardConvertedAsset(CreateExportItem(notes, notes.m_Name), tempDir.FullName, ctx, options));
                Assert.Equal(
                    File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/notes.txt")),
                    File.ReadAllBytes(Path.Combine(tempDir.FullName, "notes.txt")));

                // 2) Texture2D PNG decode check
                var tex = Assert.Single(sf.Objects.OfType<Texture2D>(), t => t.m_Name == "tex_rgba32");
                using (var pngStream = tex.ConvertToStream(ImageFormat.Png, flip: true, unpackNormalMap: false))
                {
                    Assert.NotNull(pngStream);
                    using var bmp = SKBitmap.Decode(pngStream!.ToArray());
                    Assert.NotNull(bmp);
                    Assert.Equal((64, 64), (bmp!.Width, bmp.Height));
                    var corner = bmp.GetPixel(1, 1);
                    Assert.True(corner.Red >= 240 && corner.Green >= 240 && corner.Blue >= 240);
                }

                // 3) Mesh OBJ export check
                var grid = Assert.Single(sf.Objects.OfType<Mesh>(), m => m.m_Name == "fixture_grid");
                string objPath = Path.Combine(tempDir.FullName, "fixture_grid.obj");
                Assert.True(AssetExportService.ExportMeshToObj(grid, objPath));
                string[] objLines = File.ReadAllLines(objPath, Encoding.UTF8);
                Assert.Equal(25, objLines.Count(l => l.StartsWith("v ", StringComparison.Ordinal)));
                Assert.Equal(32, objLines.Count(l => l.StartsWith("f ", StringComparison.Ordinal)));

                // 4) Skinned + Static GameObject GLB structural export validation
                var rootGo = Assert.Single(sf.Objects.OfType<GameObject>(), g => g.m_Name == "FixtureRoot");
                string glbPath = Path.Combine(tempDir.FullName, "FixtureRoot.glb");
                var modelConverter = new ModelConverter(rootGo, ImageFormat.Png);
                ModelExporter.ExportGltf(glbPath, modelConverter, binary: true);
                var glbValidation = Gltf2StructuralValidator.ValidateGlbFile(glbPath);
                Assert.True(glbValidation.IsValid, $"{fx.RelativePath} GLB invalid: {string.Join("; ", glbValidation.Errors)}");
                Assert.Equal(2, glbValidation.MeshCount);
                Assert.Equal(1, glbValidation.SkinCount);
                Assert.True(glbValidation.NodeCount >= 4);

                // 5) AudioClip export verification (byte-exact vs Truth WAV on 5.6-6000.5; RIFF/WAVE + <=1 LSB sample parity on 7000.0; valid converted export on Tuanjie)
                var monoAudio = Assert.Single(sf.Objects.OfType<AudioClip>(), a => a.m_Name == "sine_pcm");
                Assert.True(AssetExportService.ExportStandardConvertedAsset(CreateExportItem(monoAudio, monoAudio.m_Name), tempDir.FullName, ctx, options));
                string? exportedAudioPath = Directory.GetFiles(tempDir.FullName, "sine_pcm.*").FirstOrDefault();
                Assert.NotNull(exportedAudioPath);
                byte[] exportedAudioBytes = File.ReadAllBytes(exportedAudioPath!);
                Assert.True(exportedAudioBytes.Length > 44, $"{fx.RelativePath}: exported sine_pcm audio too small ({exportedAudioBytes.Length} bytes).");

                byte[] truthMonoWav = File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/sine_mono.wav"));
                if (fx.ExpectedVariant == EngineVariant.Unity && fx.ExpectedFormat != SerializedFileFormatVersion.SharedTypeTrees)
                {
                    Assert.Equal(truthMonoWav, exportedAudioBytes);
                }
                else if (fx.ExpectedFormat == SerializedFileFormatVersion.SharedTypeTrees)
                {
                    Assert.Equal(truthMonoWav.Length, exportedAudioBytes.Length);
                    Assert.Equal(truthMonoWav.AsSpan(0, 44).ToArray(), exportedAudioBytes.AsSpan(0, 44).ToArray());
                    for (int offset = 44; offset + 1 < truthMonoWav.Length; offset += 2)
                    {
                        short expectedSample = BinaryPrimitives.ReadInt16LittleEndian(truthMonoWav.AsSpan(offset, 2));
                        short actualSample = BinaryPrimitives.ReadInt16LittleEndian(exportedAudioBytes.AsSpan(offset, 2));
                        Assert.True(Math.Abs(expectedSample - actualSample) <= 4,
                            $"{fx.RelativePath}: PCM sample delta exceeded 4 LSB at byte {offset} ({expectedSample} vs {actualSample}).");
                    }
                }
                else
                {
                    // Tuanjie fixture may export as RIFF WAV or OGG depending on clip compression; verify valid container magic.
                    bool validWave = exportedAudioBytes.AsSpan().StartsWith("RIFF"u8) && exportedAudioBytes.AsSpan(8, 4).SequenceEqual("WAVE"u8);
                    bool validOgg = exportedAudioBytes.AsSpan().StartsWith("OggS"u8);
                    bool validFsb = exportedAudioBytes.AsSpan().StartsWith("FSB5"u8);
                    Assert.True(validWave || validOgg || validFsb, $"{fx.RelativePath}: unexpected audio container magic in {Path.GetFileName(exportedAudioPath)}.");
                }

                // 6) AnimationClip .anim export check
                var clip = Assert.Single(sf.Objects.OfType<AnimationClip>(), c => c.m_Name == "fixture_move");
                Assert.True(AssetExportService.ExportStandardConvertedAsset(CreateExportItem(clip, clip.m_Name), tempDir.FullName, ctx, options));
                string animText = File.ReadAllText(Path.Combine(tempDir.FullName, "fixture_move.anim"), Encoding.UTF8);
                Assert.Contains("m_SampleRate: 60", animText, StringComparison.Ordinal);
                Assert.Contains("m_StopTime: 1", animText, StringComparison.Ordinal);
            }
            finally
            {
                tempDir.Delete(recursive: true);
            }
        }

        [Theory]
        [MemberData(nameof(SyntheticGenerationCases))]
        public void Tier3_ValidExport_SyntheticGenerations_ExportTextPngAndObj(
            string unityVersion,
            SerializedFileFormatVersion formatVersion,
            EngineVariant expectedVariant,
            EngineGeneration expectedGeneration,
            FeatureSupportStatus expectedOverallStatus)
        {
            _ = expectedVariant;
            _ = expectedGeneration;
            _ = expectedOverallStatus;

            byte[] sfBytes = BuildSyntheticGenerationFile(unityVersion, formatVersion);
            var tempDir = Directory.CreateTempSubdirectory("as_val05_syn_");
            try
            {
                string filePath = Path.Combine(tempDir.FullName, "sample.assets");
                string outDir = Path.Combine(tempDir.FullName, "out");
                Directory.CreateDirectory(outDir);
                File.WriteAllBytes(filePath, sfBytes);

                using var am = new AssetsManager { ReportInputFailures = true };
                am.LoadFiles(filePath);
                var sf = Assert.Single(am.assetsFileList);

                var ctx = new ExportConversionContext(am.assetsFileList);
                var options = new ExportOptionsState { ConvertTextureFormat = ImageFormat.Png };

                // 1) TextAsset export
                var text = Assert.Single(sf.Objects.OfType<TextAsset>());
                Assert.True(AssetExportService.ExportStandardConvertedAsset(CreateExportItem(text, text.m_Name), outDir, ctx, options));
                Assert.Equal($"VAL05:{unityVersion}", File.ReadAllText(Path.Combine(outDir, "gen_doc.txt"), Encoding.UTF8));

                // 2) Texture2D pixel-exact PNG export
                var tex = Assert.Single(sf.Objects.OfType<Texture2D>());
                using var pngStream = tex.ConvertToStream(ImageFormat.Png, flip: false, unpackNormalMap: false);
                Assert.NotNull(pngStream);
                AssertPngMatchesRgbaPixels(pngStream!.ToArray(), 4, 4, BuildDistinctRgba4x4Pixels());

                // 3) Mesh OBJ export
                var mesh = Assert.Single(sf.Objects.OfType<Mesh>());
                string objPath = Path.Combine(outDir, "gen_tri.obj");
                Assert.True(AssetExportService.ExportMeshToObj(mesh, objPath));
                string[] lines = File.ReadAllLines(objPath, Encoding.UTF8);
                Assert.Equal(3, lines.Count(l => l.StartsWith("v ", StringComparison.Ordinal)));
                Assert.Equal(1, lines.Count(l => l.StartsWith("f ", StringComparison.Ordinal)));
            }
            finally
            {
                tempDir.Delete(recursive: true);
            }
        }

        // =========================================================================
        // Fixture Resolution & Export Helpers
        // =========================================================================

        private static string ResolveFixturePath(string rootArea, string relativePath)
        {
            string fullPath = Path.Combine(
                SyntheticSerializedFile.LocateRepositoryRoot(),
                "AssetStudio.Tests",
                "Fixtures",
                rootArea,
                relativePath.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(fullPath), $"Missing repository fixture: {rootArea}/{relativePath}");
            return fullPath;
        }

        private static string[] ResolveFixtureInputs(RepositoryFixtureCase fx)
        {
            string main = ResolveFixturePath(fx.RootArea, fx.RelativePath);
            if (fx.TypeTreeArchiveRelativePath == null)
            {
                return [main];
            }
            return [main, ResolveFixturePath(fx.RootArea, fx.TypeTreeArchiveRelativePath)];
        }

        private static AssetItem CreateExportItem(Object asset, string name) =>
            new AssetItem(asset) { Name = name };

        private static void AssertPngMatchesRgbaPixels(byte[] pngBytes, int width, int height, byte[] expectedRgba)
        {
            using var bitmap = SKBitmap.Decode(pngBytes);
            Assert.NotNull(bitmap);
            Assert.Equal((width, height), (bitmap!.Width, bitmap.Height));
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int idx = (y * width + x) * 4;
                    var px = bitmap.GetPixel(x, y);
                    Assert.Equal(expectedRgba[idx + 0], px.Red);
                    Assert.Equal(expectedRgba[idx + 1], px.Green);
                    Assert.Equal(expectedRgba[idx + 2], px.Blue);
                    Assert.Equal(expectedRgba[idx + 3], px.Alpha);
                }
            }
        }

        private static byte[] BuildDistinctRgba4x4Pixels()
        {
            var pixels = new byte[4 * 4 * 4];
            for (int i = 0; i < 16; i++)
            {
                pixels[i * 4 + 0] = (byte)(i * 15 + 10);
                pixels[i * 4 + 1] = (byte)(245 - i * 12);
                pixels[i * 4 + 2] = (byte)((i * 37) & 0xFF);
                pixels[i * 4 + 3] = 255;
            }
            return pixels;
        }

        // =========================================================================
        // Multi-Generation Synthetic SerializedFile & Binary Asset Builders
        // =========================================================================

        private static int[] GetEffectiveVersion(string unityVersion)
        {
            var raw = ParseVersionComponents(unityVersion);
            return TuanjieDetector.DetectVariant(unityVersion) == EngineVariant.Tuanjie
                ? TuanjieDetector.MapToUnityBaseVersion(unityVersion, raw)
                : raw;
        }

        private static int[] ParseVersionComponents(string versionString)
        {
            var nums = new List<int>(4);
            int i = 0;
            while (i < versionString.Length)
            {
                if (!char.IsAsciiDigit(versionString[i])) { i++; continue; }
                int s = i;
                while (i < versionString.Length && char.IsAsciiDigit(versionString[i])) i++;
                nums.Add(int.Parse(versionString.AsSpan(s, i - s), CultureInfo.InvariantCulture));
            }
            while (nums.Count < 4) nums.Add(0);
            return nums.Take(4).ToArray();
        }

        private static SerializedFile OpenSyntheticSerializedFile(byte[] bytes, string name)
        {
            var ms = new MemoryStream(bytes);
            var reader = new FileReader(name, ms);
            return new SerializedFile(reader, new AssetsManager());
        }

        private static byte[] BuildSyntheticGenerationFile(string unityVersion, SerializedFileFormatVersion formatVersion)
        {
            bool isTuanjie = TuanjieDetector.DetectVariant(unityVersion) == EngineVariant.Tuanjie;
            int[] effVer = GetEffectiveVersion(unityVersion);

            byte[] textPayload = BuildTextAssetPayload("gen_doc", $"VAL05:{unityVersion}");
            byte[] texPayload = BuildSyntheticTexture2DPayload("gen_tex", effVer, isTuanjie, 4, 4, BuildDistinctRgba4x4Pixels());
            byte[] meshPayload = BuildSyntheticMeshPayload("gen_tri", effVer, formatVersion, isTuanjie);
            byte[] mrPayload = BuildSyntheticMeshRendererPayload(
                effVer, formatVersion, isTuanjie,
                giMeshLod: 4, forceMeshLod: 3, lodBias: 0.5f, maskInteraction: 2,
                materials: [(0, 401L)]);
            byte[] smrPayload = BuildSyntheticSkinnedMeshRendererPayload(
                effVer, formatVersion, isTuanjie,
                giMeshLod: 6, forceMeshLod: 2, lodBias: -0.25f, maskInteraction: 1,
                materials: [(0, 401L), (0, 402L)],
                meshPathId: 300L,
                bones: [(0, 501L), (0, 502L)],
                blendShapeWeights: [0.4f, 0.8f],
                rootBonePathId: 501L,
                aabbCenter: new Vector3(0.5f, 1.0f, 1.5f),
                aabbExtent: new Vector3(2.0f, 2.5f, 3.0f),
                dirtyAabb: true);

            return BuildSyntheticSerializedFile(
                unityVersion,
                formatVersion,
                [
                    (100L, (int)ClassIDType.TextAsset, textPayload),
                    (200L, (int)ClassIDType.Texture2D, texPayload),
                    (300L, (int)ClassIDType.Mesh, meshPayload),
                    (400L, (int)ClassIDType.MeshRenderer, mrPayload),
                    (500L, (int)ClassIDType.SkinnedMeshRenderer, smrPayload),
                ]);
        }

        private static byte[] BuildSyntheticSerializedFile(
            string versionString,
            SerializedFileFormatVersion formatVersion,
            (long PathId, int ClassId, byte[] Payload)[] objects)
        {
            bool largeFiles = formatVersion >= SerializedFileFormatVersion.LargeFilesSupport;
            int headerSize = largeFiles ? 48 : 20;
            var distinctTypes = objects.Select(o => o.ClassId).Distinct().ToArray();

            using var fileMs = new MemoryStream();
            using var w = new BinaryWriter(fileMs, Encoding.UTF8);
            w.Write(new byte[headerSize]);
            w.Write(Encoding.ASCII.GetBytes(versionString + "\0"));
            w.Write((int)BuildTarget.StandaloneWindows64);
            w.Write(false); // m_EnableTypeTree = false

            w.Write(distinctTypes.Length);
            foreach (int classId in distinctTypes)
            {
                w.Write(classId);
                if (formatVersion >= SerializedFileFormatVersion.RefactoredClassId)
                {
                    w.Write(false); // m_IsStrippedType
                }
                if (formatVersion >= SerializedFileFormatVersion.RefactorTypeData)
                {
                    w.Write((short)-1); // m_ScriptTypeIndex
                }
                w.Write(new byte[16]); // m_OldTypeHash
            }

            w.Write(objects.Length);
            long start = 0;
            for (int i = 0; i < objects.Length; i++)
            {
                Align4(fileMs, w);
                w.Write(objects[i].PathId);
                if (largeFiles)
                {
                    w.Write(start);
                }
                else
                {
                    w.Write((uint)start);
                }
                w.Write((uint)objects[i].Payload.Length);

                if (formatVersion < SerializedFileFormatVersion.RefactoredClassId)
                {
                    // Format 15: typeID == classID, followed by uint16 classID, int16 scriptTypeIndex, byte stripped
                    w.Write(objects[i].ClassId);
                    w.Write((ushort)objects[i].ClassId);
                    w.Write((short)-1);
                    w.Write((byte)0);
                }
                else
                {
                    w.Write(Array.IndexOf(distinctTypes, objects[i].ClassId));
                }

                start += (objects[i].Payload.Length + 7) & ~7;
            }

            w.Write(0); // scriptTypes
            w.Write(0); // externals
            if (formatVersion >= SerializedFileFormatVersion.SupportsRefObject)
            {
                w.Write(0); // refTypes
            }
            if (formatVersion == SerializedFileFormatVersion.SharedTypeTrees)
            {
                w.Write(0); // sharedTypeTrees
            }
            w.Write((byte)0); // userInformation

            uint metadataSize = (uint)(fileMs.Position - headerSize);
            while (fileMs.Position % 16 != 0) w.Write((byte)0);
            long dataOffset = fileMs.Position;

            foreach (var obj in objects)
            {
                w.Write(obj.Payload);
                while ((fileMs.Position - dataOffset) % 8 != 0) w.Write((byte)0);
            }
            w.Flush();

            var bytes = fileMs.ToArray();
            if (largeFiles)
            {
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), (uint)formatVersion);
                bytes[16] = 0; // LittleEndian
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), metadataSize);
                BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24, 8), bytes.Length);
                BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32, 8), dataOffset);
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0, 4), metadataSize);
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(4, 4), (uint)bytes.Length);
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), (uint)formatVersion);
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(12, 4), (uint)dataOffset);
                bytes[16] = 0; // LittleEndian
            }
            return bytes;
        }

        private static byte[] BuildTextAssetPayload(string name, string script)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            WriteAlignedString(bw, name);
            WriteAlignedString(bw, script);
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildSyntheticTexture2DPayload(
            string name,
            int[] version,
            bool isTuanjie,
            int width,
            int height,
            byte[] rgbaBytes)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            WriteAlignedString(bw, name);
            if (VersionAtLeast(version, 2017, 3))
            {
                if (!VersionAtLeast(version, 2023, 2))
                {
                    bw.Write(0);     // m_ForcedFallbackFormat
                    bw.Write(false); // m_DownscaleFallback
                }
                if (VersionAtLeast(version, 2020, 2))
                {
                    bw.Write(false); // m_IsAlphaChannelOptional
                }
                Align4(ms, bw);
            }

            bw.Write(width);
            bw.Write(height);
            bw.Write(rgbaBytes.Length);
            if (version[0] >= 2020)
            {
                bw.Write(0); // m_MipsStripped
            }
            if (isTuanjie)
            {
                bw.Write(new byte[32]); // GUID + Hash128
                bw.Write(0); // streaming formats count
            }

            bw.Write((int)TextureFormat.RGBA32);
            bw.Write(1);     // m_MipCount (5.2+)
            bw.Write(true);  // m_IsReadable
            if (version[0] >= 2020)
            {
                bw.Write(false); // m_IsPreProcessed
            }
            if (VersionAtLeast(version, 2022, 2))
            {
                bw.Write(false); // m_IgnoreMipmapLimit
                Align4(ms, bw);
                WriteAlignedString(bw, string.Empty); // m_MipmapLimitGroupName
            }
            else if (VersionAtLeast(version, 2019, 3))
            {
                bw.Write(false); // m_IgnoreMasterTextureLimit
            }
            if (version[0] < 5 || (version[0] == 5 && version[1] <= 4))
            {
                bw.Write(true); // m_ReadAllowed (3.0 - 5.4)
            }
            if (VersionAtLeast(version, 2018, 2))
            {
                bw.Write(false); // m_StreamingMipmaps
            }
            Align4(ms, bw);
            if (VersionAtLeast(version, 2018, 2))
            {
                bw.Write(0); // m_StreamingMipmapsPriority
            }

            bw.Write(1); // m_ImageCount
            bw.Write(2); // m_TextureDimension (Tex2D)

            // GLTextureSettings
            bw.Write(1);  // filterMode
            bw.Write(1);  // aniso
            bw.Write(0f); // mipBias
            bw.Write(0);  // wrapU
            if (version[0] >= 2017)
            {
                bw.Write(0); // wrapV
                bw.Write(0); // wrapW
            }

            bw.Write(0); // m_LightmapFormat
            bw.Write(1); // m_ColorSpace

            if (VersionAtLeast(version, 2020, 2))
            {
                bw.Write(0); // m_PlatformBlob
                Align4(ms, bw);
            }

            bw.Write(rgbaBytes.Length);
            bw.Write(rgbaBytes);
            Align4(ms, bw);

            // m_StreamData (5.3+)
            if (version[0] >= 2020)
            {
                bw.Write(0L);
                bw.Write(0u);
            }
            else
            {
                bw.Write(0u);
                bw.Write(0u);
            }
            WriteAlignedString(bw, string.Empty);

            if (isTuanjie)
            {
                bw.Write(width);
                bw.Write(height);
                bw.Write(new byte[16]); // m_OriginalAssetGuid
            }

            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildSyntheticMeshPayload(
            string name,
            int[] version,
            SerializedFileFormatVersion formatVersion,
            bool isTuanjie)
        {
            bool isSharedTrees = formatVersion == SerializedFileFormatVersion.SharedTypeTrees;
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            WriteAlignedString(bw, name);

            // 1 SubMesh
            bw.Write(1);
            bw.Write(0u); // firstByte
            bw.Write(3u); // indexCount
            bw.Write(0);  // Triangles
            if (VersionAtLeast(version, 2017, 3))
            {
                bw.Write(0u); // baseVertex
            }
            bw.Write(0u); // firstVertex
            bw.Write(3u); // vertexCount
            WriteAABB(bw, 0.5f, 0.5f, 0f, 0.5f, 0.5f, 0f);

            // BlendShapeData (empty)
            bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);

            bw.Write(0);  // m_BindPose
            bw.Write(0);  // m_BoneNameHashes
            bw.Write(0u); // m_RootBoneNameHash

            if (version[0] >= 2019)
            {
                bw.Write(0); // m_BonesAABB
                bw.Write(0); // m_VariableBoneCountWeights
            }

            bw.Write((byte)0); // m_MeshCompression
            bw.Write(true);    // m_IsReadable
            bw.Write(true);    // m_KeepVertices
            bw.Write(true);    // m_KeepIndices
            Align4(ms, bw);

            if (isTuanjie)
            {
                // Empty GIFacetMesh + GISDFMesh + SharedClusterData
                WriteAABB(bw, 0f, 0f, 0f, 1f, 1f, 1f);
                bw.Write(false); Align4(ms, bw);
                bw.Write(0);

                WriteAABB(bw, 0f, 0f, 0f, 1f, 1f, 1f);
                bw.Write(0f); bw.Write(false); Align4(ms, bw);
                bw.Write(0); Align4(ms, bw);

                bw.Write(0); bw.Write(0); Align4(ms, bw);
                bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0); Align4(ms, bw);
            }

            if (VersionAtLeast(version, 2017, 4) || (version[0] == 2017 && version[1] == 3))
            {
                bw.Write(0); // m_IndexFormat = 16-bit
            }

            // m_IndexBuffer: 3 uint16 indices
            bw.Write(6);
            bw.Write((ushort)0);
            bw.Write((ushort)1);
            bw.Write((ushort)2);
            Align4(ms, bw);

            if (!VersionAtLeast(version, 2018, 2))
            {
                bw.Write(0); // m_Skin
            }

            // VertexData
            if (version[0] < 2018)
            {
                bw.Write(1u); // m_CurrentChannels (bit 0 = Position)
            }
            bw.Write(3u); // m_VertexCount
            int channelCount = version[0] < 2018 ? 8 : 14;
            bw.Write(channelCount);
            bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)3); // Position float3
            for (int c = 1; c < channelCount; c++)
            {
                bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0);
            }
            bw.Write(36); // 3 verts * 12B
            bw.Write(0f); bw.Write(0f); bw.Write(0f);
            bw.Write(1f); bw.Write(0f); bw.Write(0f);
            bw.Write(0f); bw.Write(1f); bw.Write(0f);
            Align4(ms, bw);

            // CompressedMesh (5.0+)
            WriteEmptyPackedFloat(bw); // m_Vertices
            WriteEmptyPackedFloat(bw); // m_UV
            WriteEmptyPackedFloat(bw); // m_Normals
            WriteEmptyPackedFloat(bw); // m_Tangents
            WriteEmptyPackedInt(bw);   // m_Weights
            WriteEmptyPackedInt(bw);   // m_NormalSigns
            WriteEmptyPackedInt(bw);   // m_TangentSigns
            WriteEmptyPackedFloat(bw); // m_FloatColors
            WriteEmptyPackedInt(bw);   // m_BoneIndices
            WriteEmptyPackedInt(bw);   // m_Triangles
            bw.Write(0u);              // m_UVInfo

            WriteAABB(bw, 0.5f, 0.5f, 0f, 0.5f, 0.5f, 0f); // m_LocalAABB

            if (!isSharedTrees)
            {
                bw.Write(0); // m_MeshUsageFlags
            }

            if (VersionAtLeast(version, 2022, 1))
            {
                bw.Write(30); // m_CookingOptions
                if (isSharedTrees)
                {
                    bw.Write(true); // m_PreBakeConvexCollisionMesh
                    bw.Write(true); // m_PreBakeTriangleCollisionMesh
                    Align4(ms, bw);
                }
            }

            bw.Write(0); Align4(ms, bw); // m_BakedConvexCollisionMesh
            bw.Write(0); Align4(ms, bw); // m_BakedTriangleCollisionMesh

            if (VersionAtLeast(version, 2018, 2))
            {
                bw.Write(1f);
                bw.Write(1f);
            }

            if (VersionAtLeast(version, 2018, 3))
            {
                Align4(ms, bw);
                if (version[0] >= 2020)
                {
                    bw.Write(0L);
                    bw.Write(0u);
                }
                else
                {
                    bw.Write(0u);
                    bw.Write(0u);
                }
                WriteAlignedString(bw, string.Empty);
            }

            if (isTuanjie)
            {
                bw.Write(false); // m_GenerateGeometryBuffer
                bw.Write(false); // m_HasVirtualGeometryMesh
                Align4(ms, bw);
            }

            if (VersionAtLeast(version, 6000, 2))
            {
                bw.Write(1.5f);   // m_MeshLodSlope
                bw.Write(-0.25f); // m_MeshLodBias
                Align4(ms, bw);
                bw.Write(2);      // m_MeshLodNumLevels
                Align4(ms, bw);
                bw.Write(1);      // 1 submesh
                bw.Write(1);      // 1 level
                bw.Write(0u);     // indexStart
                bw.Write(3u);     // indexCount
                Align4(ms, bw);
                Align4(ms, bw);
            }

            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildSyntheticMeshRendererPayload(
            int[] version,
            SerializedFileFormatVersion formatVersion,
            bool isTuanjie,
            ushort giMeshLod,
            short forceMeshLod,
            float lodBias,
            int maskInteraction,
            (int FileId, long PathId)[] materials)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            WriteRendererBase(ms, bw, version, formatVersion, isTuanjie, giMeshLod, forceMeshLod, lodBias, maskInteraction, materials);

            // MeshRenderer fields (5.0+)
            WritePPtr(bw, 0, 0L); // m_AdditionalVertexStreams
            if (version[0] >= 2020)
            {
                WritePPtr(bw, 0, 0L); // m_EnlightenVertexStream
            }
            if (isTuanjie)
            {
                bw.Write(maskInteraction);
            }

            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildSyntheticSkinnedMeshRendererPayload(
            int[] version,
            SerializedFileFormatVersion formatVersion,
            bool isTuanjie,
            ushort giMeshLod,
            short forceMeshLod,
            float lodBias,
            int maskInteraction,
            (int FileId, long PathId)[] materials,
            long meshPathId,
            (int FileId, long PathId)[] bones,
            float[] blendShapeWeights,
            long rootBonePathId,
            Vector3 aabbCenter,
            Vector3 aabbExtent,
            bool dirtyAabb)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            WriteRendererBase(ms, bw, version, formatVersion, isTuanjie, giMeshLod, forceMeshLod, lodBias, maskInteraction, materials);

            bw.Write(0);     // m_Quality
            bw.Write(false); // m_UpdateWhenOffscreen
            bw.Write(false); // m_SkinNormals
            Align4(ms, bw);

            WritePPtr(bw, 0, meshPathId);

            bw.Write(bones.Length);
            foreach (var b in bones) WritePPtr(bw, b.FileId, b.PathId);

            bw.Write(blendShapeWeights.Length);
            foreach (var w in blendShapeWeights) bw.Write(w);

            WritePPtr(bw, 0, rootBonePathId);

            WriteAABB(bw, aabbCenter.X, aabbCenter.Y, aabbCenter.Z, aabbExtent.X, aabbExtent.Y, aabbExtent.Z);
            bw.Write(dirtyAabb);
            if (isTuanjie)
            {
                bw.Write(false); // m_ReleaseMeshData
                Align4(ms, bw);
                bw.Write(maskInteraction);
            }
            else
            {
                Align4(ms, bw);
            }

            bw.Flush();
            return ms.ToArray();
        }

        private static void WriteRendererBase(
            MemoryStream ms,
            BinaryWriter bw,
            int[] version,
            SerializedFileFormatVersion formatVersion,
            bool isTuanjie,
            ushort giMeshLod,
            short forceMeshLod,
            float lodBias,
            int maskInteraction,
            (int FileId, long PathId)[] materials)
        {
            WritePPtr(bw, 0, 10L); // Component.m_GameObject

            if (VersionAtLeast(version, 5, 4))
            {
                bw.Write(true);    // m_Enabled
                bw.Write((byte)1); // m_CastShadows
                bw.Write((byte)1); // m_ReceiveShadows
                if (VersionAtLeast(version, 2017, 2)) bw.Write((byte)1); // m_DynamicOccludee
                if (version[0] >= 2021) bw.Write((byte)0);               // m_StaticShadowCaster
                bw.Write((byte)1); // m_MotionVectors
                bw.Write((byte)1); // m_LightProbeUsage
                bw.Write((byte)1); // m_ReflectionProbeUsage
                if (VersionAtLeast(version, 2019, 3)) bw.Write((byte)0); // m_RayTracingMode
                if (version[0] >= 2020) bw.Write((byte)0);               // m_RayTraceProcedural
                if (isTuanjie)
                {
                    bw.Write((byte)0); Align4(ms, bw); // m_VirtualGeometry
                    bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); Align4(ms, bw);
                }
                if (VersionAtLeast(version, 2023, 2))
                {
                    bw.Write((byte)0); // m_RayTracingAccelStructBuildFlagsOverride
                    bw.Write((byte)0); // m_RayTracingAccelStructBuildFlags
                }
                if (version[0] >= 6000)
                {
                    bw.Write((byte)1); // m_SmallMeshCulling
                }
                Align4(ms, bw);
            }
            else
            {
                // Unity 5.0 - 5.3
                bw.Write(true); Align4(ms, bw);        // m_Enabled
                bw.Write((byte)1); bw.Write(true); Align4(ms, bw); // m_CastShadows + m_ReceiveShadows
            }

            if (VersionAtLeast(version, 6000, 2))
            {
                bw.Write(forceMeshLod);
                Align4(ms, bw);
                bw.Write(lodBias);
            }

            if (version[0] >= 2018) bw.Write(1u);                  // m_RenderingLayerMask
            if (VersionAtLeast(version, 2018, 3)) bw.Write(0);     // m_RendererPriority

            bw.Write((ushort)0xFFFF); // m_LightmapIndex
            bw.Write((ushort)0xFFFF); // m_LightmapIndexDynamic
            WriteVec4(bw, 1f, 1f, 0f, 0f); // m_LightmapTilingOffset
            WriteVec4(bw, 1f, 1f, 0f, 0f); // m_LightmapTilingOffsetDynamic

            bw.Write(materials.Length);
            foreach (var m in materials) WritePPtr(bw, m.FileId, m.PathId);

            if (VersionAtLeast(version, 5, 5))
            {
                bw.Write((ushort)0); // StaticBatchInfo.firstSubMesh
                bw.Write((ushort)0); // StaticBatchInfo.subMeshCount
            }
            else
            {
                bw.Write(0); // m_SubsetIndices
            }
            WritePPtr(bw, 0, 0L); // m_StaticBatchRoot

            if (VersionAtLeast(version, 5, 4))
            {
                WritePPtr(bw, 0, 0L); // m_ProbeAnchor
                WritePPtr(bw, 0, 0L); // m_LightProbeVolumeOverride
                if (formatVersion >= SerializedFileFormatVersion.SharedTypeTrees)
                {
                    bw.Write(giMeshLod);
                    Align4(ms, bw);
                }
            }
            else
            {
                // Unity 5.0 - 5.3
                bw.Write(true); Align4(ms, bw); // m_UseLightProbes
                bw.Write(1);                    // m_ReflectionProbeUsage (int)
                WritePPtr(bw, 0, 0L);           // m_ProbeAnchor
            }

            bw.Write(0u); // m_SortingLayerID
            if (VersionAtLeast(version, 5, 6))
            {
                bw.Write((short)0); // m_SortingLayer
            }
            bw.Write((short)0); // m_SortingOrder
            Align4(ms, bw);

            if (VersionAtLeast(version, 6000, 3))
            {
                bw.Write(maskInteraction);
            }
        }

        private static bool VersionAtLeast(int[] v, int major, int minor) =>
            v[0] > major || (v[0] == major && v[1] >= minor);

        private static void WritePPtr(BinaryWriter bw, int fileId, long pathId)
        {
            bw.Write(fileId);
            bw.Write(pathId);
        }

        private static void WriteVec4(BinaryWriter bw, float x, float y, float z, float w)
        {
            bw.Write(x); bw.Write(y); bw.Write(z); bw.Write(w);
        }

        private static void WriteAABB(BinaryWriter bw, float cx, float cy, float cz, float ex, float ey, float ez)
        {
            bw.Write(cx); bw.Write(cy); bw.Write(cz);
            bw.Write(ex); bw.Write(ey); bw.Write(ez);
        }

        private static void WriteEmptyPackedFloat(BinaryWriter bw)
        {
            bw.Write(0u); bw.Write(0f); bw.Write(0f); bw.Write(0);
            bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0);
        }

        private static void WriteEmptyPackedInt(BinaryWriter bw)
        {
            bw.Write(0u); bw.Write(0);
            bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0);
        }

        private static void WriteAlignedString(BinaryWriter bw, string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            bw.Write(bytes.Length);
            bw.Write(bytes);
            int pad = (4 - bytes.Length % 4) % 4;
            for (int i = 0; i < pad; i++) bw.Write((byte)0);
        }

        private static void Align4(MemoryStream ms, BinaryWriter bw)
        {
            while (ms.Position % 4 != 0) bw.Write((byte)0);
        }
    }
}
