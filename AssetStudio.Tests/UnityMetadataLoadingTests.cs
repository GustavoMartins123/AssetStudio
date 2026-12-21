using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AssetStudio.Tests;

public sealed class UnityMetadataLoadingTests : IDisposable
{
    private const string UnityVersion = "2022.3.10f1";
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("assetstudio-metadata-");

    public void Dispose() => root.Delete(recursive: true);

    [Theory]
    [InlineData("assets/MAINdata", true)]
    [InlineData("base.apk!assets/bin/Data/level17", true)]
    [InlineData("data.obb!nested.zip!Data/foo.SharedAssets", true)]
    [InlineData("Data/globalgamemanagers.assets", true)]
    [InlineData("base.aab!base/assets/bin/Data/level", false)]
    [InlineData("levelZero", false)]
    [InlineData("main.xapk!base.apk!assets/scene.bundle", false)]
    [InlineData("entry.assets.resS", false)]
    [InlineData(null, false)]
    public void StandaloneDetectionUsesTheFinalArchiveEntryName(string? path, bool expected)
    {
        Assert.Equal(expected, ExternalTypeTreeLoader.IsStandaloneSerializedFilePath(path));
        Assert.Equal(expected, AssetsManager.IsStandaloneSerializedFilePath(path));
    }

    [Theory]
    [InlineData("2020.3.29P2_abc", "2021.3.0f1", "2020.3.29p2")]
    [InlineData("5.x.x", "5.6.1.124", "5.6.1f1")]
    [InlineData("6000.0.20F1 (build)", null, "6000.0.20f1")]
    [InlineData("7000.0.0a4", null, "7000.0.0a4")]
    [InlineData("1.0.0", "0.0.0", "")]
    public void BinaryVersionPriorityIsSharedWithTheFacade(string product, string? file, string expected)
    {
        Assert.Equal(expected, UnityBinaryVersionReader.TryNormalizeUnityVersionFromFileVersionInfo(product, file, -1, -1, -1));
        Assert.Equal(expected, AssetsManager.TryNormalizeUnityVersionFromFileVersionInfo(product, file, -1, -1, -1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(63)]
    [InlineData(128)]
    [InlineData(4096)]
    public void InvalidVersionResourceCannotMakeTheReaderSeekPastTheFile(int length)
    {
        var bytes = new byte[length];
        if (length >= 64)
        {
            "MZ"u8.CopyTo(bytes);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x3C), uint.MaxValue);
        }
        using var stream = new MemoryStream(bytes);
        Assert.Equal("", PeVersionResource.ReadUnityVersion(stream));
        Assert.InRange(stream.Position, 0, stream.Length);
        Assert.True(stream.CanRead);
    }

    [Fact]
    public void SpecifiedVersionOverridesAnEmbeddedVersionWithoutReadingProjectMetadata()
    {
        using var manager = new AssetsManager { SpecifyUnityVersion = "  6000.3.2f1  " };
        using var reader = VersionReader(UnityVersion);
        var file = new SerializedFile(reader, manager);
        var resolver = new UnityVersionResolver(manager, Assert.Fail, Assert.Fail);
        resolver.CheckStrippedVersion(file);
        Assert.Equal("6000.3.2f1", file.unityVersion);
    }

    [Fact]
    public void ProjectMetadataWinsOverBundleHeaderAndClearInvalidatesTheInferredVersion()
    {
        string data = root.CreateSubdirectory("Build_Data").FullName;
        var managers = Path.Combine(data, "globalgamemanagers");
        File.WriteAllBytes(managers, FormatsAndCliTests.BuildSerializedFileWithObjects(UnityVersion, []));
        File.WriteAllBytes(Path.Combine(data, "data.unity3d"), Encoding.ASCII.GetBytes("UnityFS\0\0\0\0\x06" + "5.x.x\0" + "6000.3.2f1\0"));
        using var manager = new AssetsManager { ProjectRoot = root.FullName };
        Assert.Equal(UnityVersion, Infer(manager));
        File.Delete(managers);
        Assert.Equal(UnityVersion, Infer(manager));
        manager.Clear(resetSharedState: false);
        manager.ProjectRoot = root.FullName;
        Assert.Equal("6000.3.2f1", Infer(manager));
        Assert.Empty(manager.SnapshotAssetsFiles());
    }

    [Fact]
    public void DiscoveryDoesNotDropLaterBuildsAndOnlyCachesTheResolvedVersionOnce()
    {
        for (int i = 0; i < 80; i++)
            root.CreateSubdirectory($"platform{i:D3}");
        string last = Directory.EnumerateDirectories(root.FullName).Last();
        var data = Directory.CreateDirectory(Path.Combine(last, "Build_Data"));
        File.WriteAllBytes(Path.Combine(data.FullName, "globalgamemanagers"),
            FormatsAndCliTests.BuildSerializedFileWithObjects(UnityVersion, []));

        using var manager = new AssetsManager { ProjectRoot = root.FullName };
        int inferences = 0;
        var resolver = new UnityVersionResolver(manager, _ => Interlocked.Increment(ref inferences), Assert.Fail);
        Parallel.For(0, 12, _ =>
        {
            using var reader = VersionReader("0.0.0");
            var file = new SerializedFile(reader, manager);
            resolver.CheckStrippedVersion(file);
            Assert.Equal(UnityVersion, file.unityVersion);
        });
        Assert.Equal(1, inferences);
    }

    [Fact]
    public void CanceledDiscoveryLeavesMetadataUnchangedAndDoesNotPoisonTheNextAttempt()
    {
        using var manager = new AssetsManager { ProjectRoot = root.FullName };
        using var reader = VersionReader("0.0.0");
        var file = new SerializedFile(reader, manager);
        var resolver = new UnityVersionResolver(manager, _ => { }, Assert.Fail);
        using var source = new CancellationTokenSource();
        source.Cancel();
        var exception = Assert.Throws<OperationCanceledException>(() => resolver.CheckStrippedVersion(file, source.Token));
        Assert.Equal(source.Token, exception.CancellationToken);
        Assert.True(file.IsVersionStripped);
        File.WriteAllBytes(Path.Combine(root.FullName, "globalgamemanagers"),
            FormatsAndCliTests.BuildSerializedFileWithObjects(UnityVersion, []));
        resolver.CheckStrippedVersion(file);
        Assert.Equal(UnityVersion, file.unityVersion);
    }

    [Fact]
    public void MetadataLoaderUsesCurrentSchemaStoreAndReportsOnlyMissingExtractedTypes()
    {
        using var manager = new AssetsManager();
        var warnings = new List<string>();
        var service = new ExternalTypeTreeLoader(manager, warnings.Add);
        var diagnostics = new List<AssetDiagnostic>();
        using var reader = VersionReader(UnityVersion);
        var file = new SerializedFile(reader, manager) { ExternalTypeTreeCount = 2 };
        service.ResolveExternalTypeTrees([file], diagnostics.Add);
        var warning = Assert.Single(diagnostics);
        Assert.Equal(AssetDiagnosticCode.TypeTreeMissing, warning.Code);
        Assert.Equal(AssetOperationStage.Read, warning.Stage);
        Assert.Equal(AssetDiagnosticSeverity.Warning, warning.Severity);
        Assert.Equal(Assert.Single(warnings), warning.Message);
        Assert.Equal(file.originalPath, warning.FilePath);
        Assert.Equal(UnityVersion, warning.EngineVersion);
        Assert.Empty(manager.Diagnostics);

        Assert.Throws<ArgumentException>(() => service.LoadExternalTypeTreeSchema(" "));
        string missing = Path.Combine(root.FullName, "missing.tpk");
        Assert.Equal(missing, Assert.Throws<FileNotFoundException>(() => manager.LoadExternalTypeTreeSchema(missing)).FileName);
        Assert.Equal(0, service.LoadExternalTypeTreeSchema(root.FullName));
        Assert.False(manager.TypeTreeStore.HasAnySchemas);
    }

    [Fact]
    public void DeepStreamingAssetsLayoutRetainsItsOwningGameMetadata()
    {
        var data = root.CreateSubdirectory("Game_Data");
        File.WriteAllBytes(Path.Combine(data.FullName, "globalgamemanagers"),
            FormatsAndCliTests.BuildSerializedFileWithObjects(UnityVersion, []));
        string directory = data.CreateSubdirectory(Path.Combine("StreamingAssets", "aa", "a", "b", "c", "d", "e", "f", "g", "h")).FullName;
        using var manager = new AssetsManager { ProjectRoot = directory };
        using var reader = VersionReader("0.0.0");
        var file = new SerializedFile(reader, manager) { originalPath = Path.Combine(directory, "source.bundle") };
        manager.CheckStrippedVersion(file);
        Assert.Equal(UnityVersion, file.unityVersion);
    }

    [Fact]
    public void MetadataFromRetiredLoadCannotBackfillTheReplacementProject()
    {
        using var manager = new AssetsManager();
        var oldStore = manager.TypeTreeStore;
        manager.Clear(resetSharedState: false);
        var hash = Enumerable.Repeat((byte)17, 16).ToArray();
        using var current = StrippedTextAsset(hash);
        var waiting = new SerializedFile(current, manager);
        using var reader = new FileReader("old.bundle", new MemoryStream(EmbeddedTextAsset(hash)));
        _ = new SerializedFile(reader, manager, requireKnownFormat: false, typeTreeStore: oldStore);

        Assert.True(oldStore.TryGetLearnedTypeTree((int)ClassIDType.TextAsset, hash, out var tree));
        Assert.False(manager.TypeTreeStore.HasAnySchemas);
        Assert.Null(Assert.Single(waiting.m_Types).m_Type);
        using var stripped = StrippedTextAsset(hash);
        var retained = new SerializedFile(stripped, manager, requireKnownFormat: false, typeTreeStore: oldStore);
        Assert.Same(tree, Assert.Single(retained.m_Types).m_Type);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ExactTreeIsFoundAfterSeveralDifferentOrUnreadableSourcesAndTheReaderIsReleased(bool archived, bool compressed)
    {
        using var manager = new AssetsManager();
        var hash = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        using var reader = StrippedTextAsset(hash);
        var file = new SerializedFile(reader, manager);
        var type = Assert.Single(file.m_Types);
        Assert.Null(type.m_Type);

        for (int i = 0; i < 17; i++)
        {
            var path = Path.Combine(root.FullName, $"candidate-{i}.bundle");
            File.WriteAllBytes(path, i == 0 ? EmbeddedTextAsset(hash.Reverse().ToArray()) : [0xFF, 0xFE]);
            manager.ProjectIndex.AddRecord($"CAB-miss-{i}", path, i + 1, "other", ClassIDType.TextAsset);
        }

        var physical = Path.Combine(root.FullName, archived ? "data.apk" : "source.bundle");
        var source = physical;
        if (archived)
        {
            using var archive = ZipFile.Open(physical, ZipArchiveMode.Create);
            var entry = archive.CreateEntry("assets/chunk.bundle", compressed ? CompressionLevel.Optimal : CompressionLevel.NoCompression);
            using var output = entry.Open();
            output.Write(EmbeddedTextAsset(hash));
            source = ArchiveContainerReader.FormatVirtualPath(physical, entry.FullName);
        }
        else
        {
            File.WriteAllBytes(physical, EmbeddedTextAsset(hash));
        }
        manager.ProjectIndex.AddRecord("CAB-source", source, 20, "exact", ClassIDType.TextAsset);
        manager.ProjectIndex.AddRecord("CAB-later", "", 21, "never requested", ClassIDType.TextAsset);

        Assert.Equal(0, manager.EnsureLearnedTypeTreesForStrippedFiles([file], [ClassIDType.Texture2D]));
        Assert.Null(type.m_Type);
        int learned = manager.EnsureLearnedTypeTreesForStrippedFiles([file], [ClassIDType.TextAsset],
            _ => throw new InvalidOperationException("Search continued after the exact match."));
        Assert.Equal(2, learned);
        Assert.True(manager.TypeTreeStore.TryGetLearnedTypeTree((int)ClassIDType.TextAsset, hash, out var tree));
        Assert.Same(tree, type.m_Type);
        Assert.Equal("TextAsset", tree!.m_Nodes[0].m_Type);
        Assert.Equal(0, manager.EnsureLearnedTypeTreesForStrippedFiles([file]));
        Assert.Empty(manager.SnapshotAssetsFiles());
        using var exclusive = File.Open(physical, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(exclusive.CanRead);
    }

    [Fact]
    public void AFailedProbeIsRememberedPerHashAndDoesNotSurviveProjectClear()
    {
        using var manager = new AssetsManager();
        var hash = Enumerable.Repeat((byte)12, 16).ToArray();
        int attempts = 0;
        string? Resolve(AssetHandle handle)
        {
            attempts++;
            return null;
        }

        for (int project = 1; project <= 2; project++)
        {
            using var reader = StrippedTextAsset(hash);
            var file = new SerializedFile(reader, manager);
            manager.ProjectIndex.AddRecord("CAB-null", "", 1, "unknown", ClassIDType.TextAsset);
            manager.ProjectIndex.AddRecord("CAB-null", "", 2, "same origin", ClassIDType.TextAsset);
            Assert.Equal(0, manager.EnsureLearnedTypeTreesForStrippedFiles([file], resolveSourcePath: Resolve));
            Assert.Equal(0, manager.EnsureLearnedTypeTreesForStrippedFiles([file], resolveSourcePath: Resolve));
            Assert.Equal(project, attempts);
            Assert.True(manager.TypeTreeStore.IsUnlearnedProbeAttempted((int)ClassIDType.TextAsset, hash));
            Assert.Null(Assert.Single(file.m_Types).m_Type);
            manager.Clear(resetSharedState: false);
            Assert.False(manager.TypeTreeStore.IsUnlearnedProbeAttempted((int)ClassIDType.TextAsset, hash));
        }
    }

    [Fact]
    public void ProjectClearInsideOriginResolutionCannotFeedOldMetadataIntoTheNewProject()
    {
        using var manager = new AssetsManager();
        var hash = Enumerable.Repeat((byte)13, 16).ToArray();
        using var reader = StrippedTextAsset(hash);
        var file = new SerializedFile(reader, manager);
        string path = Path.Combine(root.FullName, "previous.bundle");
        File.WriteAllBytes(path, EmbeddedTextAsset(hash));
        manager.ProjectIndex.AddRecord("CAB-old", "", 1, "old", ClassIDType.TextAsset);
        int learned = manager.EnsureLearnedTypeTreesForStrippedFiles([file], resolveSourcePath: _ =>
        {
            manager.Clear(resetSharedState: false);
            return path;
        });
        Assert.Equal(0, learned);
        Assert.Empty(manager.SnapshotAssetsFiles());
        Assert.Equal(0, manager.ProjectIndex.Count);
        Assert.False(manager.TypeTreeStore.HasAnySchemas);
        Assert.False(manager.TypeTreeStore.IsUnlearnedProbeAttempted((int)ClassIDType.TextAsset, hash));
    }

    private string Infer(AssetsManager manager)
    {
        using var reader = VersionReader("0.0.0");
        var file = new SerializedFile(reader, manager);
        manager.CheckStrippedVersion(file);
        return file.unityVersion;
    }

    private FileReader VersionReader(string version) =>
        new(Path.Combine(root.FullName, "build.apk!assets/content.bundle"),
            new MemoryStream(FormatsAndCliTests.BuildSerializedFileWithObjects(version, [])));

    private static byte[] EmbeddedTextAsset(byte[] hash)
    {
        var bytes = FormatsAndCliTests.BuildSerializedFileWithObjects(
            UnityVersion, [(1L, (int)ClassIDType.TextAsset, new byte[8], true)]);
        // Skip the v22 header, version string, platform, TypeTree flag, type count, class, stripped flag and script index.
        int hashPosition = 48 + UnityVersion.Length + 1 + 4 + 1 + 4 + 4 + 1 + 2;
        hash.CopyTo(bytes, hashPosition);
        return bytes;
    }

    private FileReader StrippedTextAsset(byte[] hash)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write(new byte[48]);
        writer.Write(Encoding.ASCII.GetBytes(UnityVersion + "\0"));
        writer.Write((int)BuildTarget.StandaloneWindows64);
        writer.Write(false);
        writer.Write(1);
        writer.Write((int)ClassIDType.TextAsset);
        writer.Write(false);
        writer.Write((short)-1);
        writer.Write(hash);
        writer.Write(1);
        while (stream.Position % 4 != 0)
            writer.Write((byte)0);
        writer.Write(1L);
        writer.Write(0L);
        writer.Write(8u);
        writer.Write(0);
        writer.Write(new byte[13]); // No scripts, externals, reference types or user data.
        int metadataLength = (int)stream.Length - 48;
        while (stream.Position % 16 != 0)
            writer.Write((byte)0);
        long dataOffset = stream.Position;
        writer.Write(new byte[8]);
        var bytes = stream.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), 22);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20), metadataLength);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24), bytes.Length);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), dataOffset);
        return new FileReader(Path.Combine(root.FullName, "stripped.assets"), new MemoryStream(bytes));
    }
}
