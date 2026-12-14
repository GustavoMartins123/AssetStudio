#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using AssetStudio.Modding;
using Xunit;

namespace AssetStudio.Tests;

public sealed class CoreMemoryAndEvictionTests
{
    private sealed class RecordingHandleTag : IAssetHandleTag
    {
        public int ClearCount { get; private set; }
        public void ClearAsset() => ClearCount++;
    }

    private static SerializedFile CreateSyntheticSerializedFile(
        string fileName,
        string originalPath,
        string unityVersion = "2022.3.62f3",
        FileReader? reader = null)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.fileName = fileName;
        sf.originalPath = originalPath;
        sf.fullName = originalPath;
        sf.Objects = new List<Object>();
        sf.ObjectsDic = new Dictionary<long, Object>();
        sf.m_Types = new List<SerializedType>();
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.header = new SerializedFileHeader
        {
            m_Version = SerializedFileFormatVersion.LargeFilesSupport
        };
        sf.SetVersion(unityVersion);

        var lockField = typeof(SerializedFile).GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(lockField);
        lockField!.SetValue(sf, new object());

        var store = new CompactObjectInfoStore(0, sf.m_Types);
        sf.m_Objects = new CompactObjectInfoList(store);
        sf.ObjectInfoDic = new CompactObjectInfoDictionary(store);
        sf.reader = reader!;
        return sf;
    }

    private static SerializedFile CreateSyntheticSerializedFileWithObjectTable(
        string fileName,
        string originalPath,
        IReadOnlyList<(long PathId, ClassIDType Type)> entries)
    {
        var sf = CreateSyntheticSerializedFile(fileName, originalPath);
        var types = new List<SerializedType>();
        var typeIndexByClassId = new Dictionary<int, int>();
        var store = new CompactObjectInfoStore(entries.Count, types);

        foreach (var entry in entries)
        {
            int cid = (int)entry.Type;
            if (!typeIndexByClassId.TryGetValue(cid, out int typeIdx))
            {
                typeIdx = types.Count;
                typeIndexByClassId[cid] = typeIdx;
                types.Add(new SerializedType { classID = cid });
            }

            int packed = CompactObjectInfo.PackInline(typeIdx, 0);
            store.AddDuringLoad(new CompactObjectInfo(entry.PathId, 0, 16, packed));
        }

        sf.m_Types = types;
        sf.m_Objects = new CompactObjectInfoList(store);
        sf.ObjectInfoDic = new CompactObjectInfoDictionary(store);
        return sf;
    }

    private static Object CreateSyntheticObject(SerializedFile sf, long pathId, ClassIDType type = ClassIDType.GameObject)
    {
        var obj = (Object)RuntimeHelpers.GetUninitializedObject(typeof(Object));
        obj.assetsFile = sf;
        obj.m_PathID = pathId;
        obj.type = type;
        obj.version = sf.version;
        obj.byteSize = 32;
        return obj;
    }

    private static byte[] BuildTexture2DArrayPayload2022(
        string name,
        int graphicsFormat,
        int width,
        int height,
        int depth,
        int mipCount,
        byte[] imageData)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        bw.Write(nameBytes.Length);
        bw.Write(nameBytes);
        while ((ms.Position & 3) != 0)
        {
            bw.Write((byte)0);
        }

        // Texture base fields (2017.3+: m_ForcedFallbackFormat, m_DownscaleFallback, 2020.2+: m_IsAlphaChannelOptional)
        bw.Write(4); // m_ForcedFallbackFormat
        bw.Write(false); // m_DownscaleFallback
        bw.Write(false); // m_IsAlphaChannelOptional
        while ((ms.Position & 3) != 0)
        {
            bw.Write((byte)0);
        }

        // Texture2DArray header (2019..2023.1 layout)
        bw.Write(1); // m_ColorSpace = sRGB
        bw.Write(graphicsFormat); // m_Format
        bw.Write(width);
        bw.Write(height);
        bw.Write(depth);
        bw.Write(mipCount);
        bw.Write((uint)imageData.Length); // m_DataSize

        // GLTextureSettings (2017+: FilterMode, Aniso, MipBias, WrapU, WrapV, WrapW = 24 bytes)
        bw.Write(1); // m_FilterMode
        bw.Write(1); // m_Aniso
        bw.Write(0f); // m_MipBias
        bw.Write(0); // m_WrapU
        bw.Write(0); // m_WrapV
        bw.Write(0); // m_WrapW

        // 2020.2+: m_UsageMode
        bw.Write(0);

        // m_IsReadable + align
        bw.Write(true);
        while ((ms.Position & 3) != 0)
        {
            bw.Write((byte)0);
        }

        // image data byte vector
        bw.Write(imageData.Length);
        bw.Write(imageData);
        while ((ms.Position & 3) != 0)
        {
            bw.Write((byte)0);
        }

        // empty StreamingInfo (offset: Int64, size: UInt32, path: string)
        bw.Write(0L);
        bw.Write(0u);
        bw.Write(0);

        bw.Flush();
        return ms.ToArray();
    }

    [Fact]
    public void DetachTemporaryReader_DetachesObjectAndCubemapImageWhilePreservingMetadata()
    {
        byte[] backing = new byte[256];
        using var mainStream = new MemoryStream(backing);
        using var mainReader = new FileReader("synthetic.assets", mainStream);
        var sf = CreateSyntheticSerializedFile("synthetic.assets", "synthetic.assets", "2022.3.62f3", mainReader);

        var info = new ObjectInfo
        {
            m_PathID = 101,
            byteStart = 16,
            byteSize = 64,
            classID = (int)ClassIDType.GameObject
        };

        using (var cloned = mainReader.Clone())
        {
            var objReader = new ObjectReader(cloned, sf, info);
            var obj = new Object(objReader);
            Assert.Same(cloned.BaseStream, obj.reader.BaseStream);

            obj.DetachTemporaryReader();

            Assert.Same(Stream.Null, obj.reader.BaseStream);
            Assert.Equal(16, obj.reader.byteStart);
            Assert.Equal(64u, obj.reader.byteSize);
            Assert.Equal(101, obj.reader.m_PathID);
            Assert.Equal(ClassIDType.GameObject, obj.reader.type);
        }

        // Cubemap must detach BOTH Cubemap.reader and Cubemap.Image.reader.
        var cubeInfo = new ObjectInfo
        {
            m_PathID = 202,
            byteStart = 0,
            byteSize = 4, // intentionally short so Cubemap creates its fallback Texture2D image using sourceReader
            classID = (int)ClassIDType.Cubemap
        };

        using (var cloned = mainReader.Clone())
        {
            var cubeReader = new ObjectReader(cloned, sf, cubeInfo);
            var cubemap = new Cubemap(cubeReader);
            Assert.NotNull(cubemap.Image);
            Assert.Same(cloned.BaseStream, cubemap.reader.BaseStream);
            Assert.Same(cloned.BaseStream, cubemap.Image.reader.BaseStream);

            Object asBase = cubemap;
            asBase.DetachTemporaryReader();

            Assert.Same(Stream.Null, cubemap.reader.BaseStream);
            Assert.Same(Stream.Null, cubemap.Image.reader.BaseStream);
            Assert.Equal(202, cubemap.Image.reader.m_PathID);
        }

        // Objects whose SerializedFile has no reader must remain untouched by DetachTemporaryReader.
        var readerlessSf = CreateSyntheticSerializedFile("readerless.assets", "readerless.assets", "2022.3.62f3", reader: null);
        using var localStream = new MemoryStream(backing);
        using var localFileReader = new FileReader("readerless.assets", localStream);
        var syntheticReader = new ObjectReader(localFileReader, readerlessSf, info);
        var syntheticObj = new Object(syntheticReader);
        syntheticObj.DetachTemporaryReader();
        Assert.Same(localStream, syntheticObj.reader.BaseStream);
    }

    [Fact]
    public void SerializedFile_RemoveObject_IsO1SwapRemoveAndGuardsAgainstStaleInstances()
    {
        var sf = CreateSyntheticSerializedFile("level0", "level0");
        var objects = new List<Object>(2000);
        for (int i = 1; i <= 2000; i++)
        {
            var obj = CreateSyntheticObject(sf, pathId: i);
            objects.Add(obj);
            sf.AddObject(obj);
        }

        Assert.Equal(2000, sf.Objects.Count);
        Assert.Equal(2000, sf.ObjectsDic.Count);

        // Remove PathID 42, then materialize a fresh replacement instance for PathID 42.
        var stale42 = objects[41];
        sf.RemoveObject(stale42);
        Assert.False(sf.TryGetObject(42, out _));

        var active42 = CreateSyntheticObject(sf, pathId: 42);
        sf.AddObject(active42);
        Assert.True(sf.TryGetObject(42, out var resolved42));
        Assert.Same(active42, resolved42);

        // Removing the stale instance MUST NOT evict or corrupt active42 in Objects, ObjectsDic, or _objectListIndexByPathId.
        sf.RemoveObject(stale42);
        Assert.True(sf.TryGetObject(42, out var stillActive42));
        Assert.Same(active42, stillActive42);
        Assert.Contains(active42, sf.SnapshotObjects());

        // Removing active42 afterwards succeeds cleanly.
        sf.RemoveObject(active42);
        Assert.False(sf.TryGetObject(42, out _));
        Assert.DoesNotContain(active42, sf.SnapshotObjects());

        // Remove half the remaining objects in interleaved order and verify remaining lookups stay exact.
        for (int i = 0; i < objects.Count; i += 2)
        {
            sf.RemoveObject(objects[i]);
        }

        for (int i = 0; i < objects.Count; i++)
        {
            long pid = i + 1;
            if (pid == 42 || (i % 2 == 0))
            {
                Assert.False(sf.TryGetObject(pid, out _));
            }
            else
            {
                Assert.True(sf.TryGetObject(pid, out var found));
                Assert.Same(objects[i], found);
            }
        }

        // ClearMaterializedObjects clears Objects, ObjectsDic, and _objectListIndexByPathId completely.
        int cleared = sf.ClearMaterializedObjects();
        Assert.True(cleared > 0);
        Assert.Empty(sf.Objects);
        Assert.Empty(sf.ObjectsDic);
        var idxMapField = typeof(SerializedFile).GetField("_objectListIndexByPathId", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(idxMapField);
        Assert.Null(idxMapField!.GetValue(sf));
    }

    [Fact]
    public void AssetLruCache_AccountsAnimationClipAndShaderBytesAndRespectsSuspension()
    {
        var sf = CreateSyntheticSerializedFile("sharedassets0.assets", "sharedassets0.assets");
        var cache = new AssetsManager.AssetLruCache(capacity: 16, maxByteBudget: 1024 * 1024);

        var streamedClip = (StreamedClip)RuntimeHelpers.GetUninitializedObject(typeof(StreamedClip));
        streamedClip.data = new uint[100_000]; // 400,000 bytes
        var denseClip = (DenseClip)RuntimeHelpers.GetUninitializedObject(typeof(DenseClip));
        denseClip.m_SampleArray = new float[50_000]; // 200,000 bytes
        var constantClip = (ConstantClip)RuntimeHelpers.GetUninitializedObject(typeof(ConstantClip));
        constantClip.data = new float[25_000]; // 100,000 bytes
        var innerClip = (Clip)RuntimeHelpers.GetUninitializedObject(typeof(Clip));
        innerClip.m_StreamedClip = streamedClip;
        innerClip.m_DenseClip = denseClip;
        innerClip.m_ConstantClip = constantClip;
        var muscleClip = (ClipMuscleConstant)RuntimeHelpers.GetUninitializedObject(typeof(ClipMuscleConstant));
        muscleClip.m_Clip = innerClip;

        var clip = (AnimationClip)RuntimeHelpers.GetUninitializedObject(typeof(AnimationClip));
        clip.assetsFile = sf;
        clip.m_PathID = 1001;
        clip.type = ClassIDType.AnimationClip;
        clip.m_MuscleClip = muscleClip;
        sf.AddObject(clip);

        var shader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        shader.assetsFile = sf;
        shader.m_PathID = 1002;
        shader.type = ClassIDType.Shader;
        shader.compressedBlob = new byte[600_000];
        sf.AddObject(shader);

        var clipHandle = new AssetHandle
        {
            SerializedFileName = sf.fileName,
            OriginalPath = sf.originalPath,
            PathID = clip.m_PathID,
            ByteSize = 1024,
            Type = ClassIDType.AnimationClip,
            SourceFile = sf,
            RealObject = clip
        };
        clipHandle.UniqueID = AssetHandle.BuildUniqueID(sf, clip.m_PathID);

        var shaderHandle = new AssetHandle
        {
            SerializedFileName = sf.fileName,
            OriginalPath = sf.originalPath,
            PathID = shader.m_PathID,
            ByteSize = 2048,
            Type = ClassIDType.Shader,
            SourceFile = sf,
            RealObject = shader
        };
        shaderHandle.UniqueID = AssetHandle.BuildUniqueID(sf, shader.m_PathID);

        Assert.Equal(700_000L, AssetsManager.AssetLruCache.EstimateHandleBytes(clipHandle));
        Assert.Equal(600_000L, AssetsManager.AssetLruCache.EstimateHandleBytes(shaderHandle));

        // While suspended, RecordAccess, EvictToBudget, and EvictCount must NOT evict anything.
        using (cache.SuspendEviction())
        {
            cache.RecordAccess(clipHandle);
            cache.RecordAccess(shaderHandle);
            Assert.Equal(2, cache.Count);
            Assert.Equal(1_300_000L, cache.EstimatedBytes);

            cache.EvictToBudget(keepAtLeastOne: false);
            cache.EvictCount(10);

            Assert.Equal(2, cache.Count);
            Assert.Same(clip, clipHandle.RealObject);
            Assert.Same(shader, shaderHandle.RealObject);
        }

        // Disposing SuspendEviction enforces budget (1,048,576 B) -> evicts LRU (clipHandle), keeps shaderHandle (600,000 B).
        Assert.Equal(1, cache.Count);
        Assert.Null(clipHandle.RealObject);
        Assert.False(sf.TryGetObject(clip.m_PathID, out _));
        Assert.Same(shader, shaderHandle.RealObject);
        Assert.Equal(600_000L, cache.EstimatedBytes);

        // Outside suspension, EvictCount evicts remaining handle cleanly.
        cache.EvictCount(5);
        Assert.Equal(0, cache.Count);
        Assert.Null(shaderHandle.RealObject);
        Assert.False(sf.TryGetObject(shader.m_PathID, out _));
    }

    [Fact]
    public void AssetIndexArena_OriginMigrationBindDetachAndNullOverridesPreserveSourceFiles()
    {
        var arena = new AssetIndexArena();
        var sfA = CreateSyntheticSerializedFile("bundle_a", "path_a");
        var sfB = CreateSyntheticSerializedFile("bundle_a", "path_b");
        var sfC = CreateSyntheticSerializedFile("bundle_c", "path_c");

        // 1. MoveIndexOriginUnlocked via SetOriginalPath must preserve inherited SourceFile and prune old empty origin.
        int idx1 = arena.AddRecord("bundle_a", "", pathId: 1, name: "Obj1", ClassIDType.GameObject, sourceFile: sfA);
        Assert.Same(sfA, arena.GetSourceFile(idx1));

        arena.SetOriginalPath(idx1, "path_a");
        Assert.Same(sfA, arena.GetSourceFile(idx1));

        // Old empty origin should have been pruned from _sourceFileByOriginId.
        var originMapField = typeof(AssetIndexArena).GetField("_sourceFileByOriginId", BindingFlags.Instance | BindingFlags.NonPublic);
        var indexMapField = typeof(AssetIndexArena).GetField("_sourceFilesByIndex", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(originMapField);
        Assert.NotNull(indexMapField);
        var originMap = Assert.IsType<Dictionary<int, SerializedFile>>(originMapField!.GetValue(arena));
        Assert.Single(originMap);
        Assert.Null(indexMapField!.GetValue(arena));

        // 2. Moving an index with null SourceFile into an origin that holds sfA must NOT inherit sfA.
        int idxNull = arena.AddRecord("bundle_a", "path_tmp", pathId: 2, name: "ObjNull", ClassIDType.GameObject, sourceFile: null);
        Assert.Null(arena.GetSourceFile(idxNull));
        arena.SetOriginalPath(idxNull, "path_a");
        Assert.Null(arena.GetSourceFile(idxNull));
        Assert.Same(sfA, arena.GetSourceFile(idx1));

        // 3. Moving an index with sfB into an origin holding sfA must preserve sfB without clobbering sfA.
        int idxB = arena.AddRecord("bundle_a", "path_b", pathId: 3, name: "ObjB", ClassIDType.GameObject, sourceFile: sfB);
        Assert.Same(sfB, arena.GetSourceFile(idxB));
        arena.SetOriginalPath(idxB, "path_a");
        Assert.Same(sfB, arena.GetSourceFile(idxB));
        Assert.Same(sfA, arena.GetSourceFile(idx1));
        Assert.Null(arena.GetSourceFile(idxNull));

        // 4. TryBindCachedSourceFile(..., attachSourceFile: false) with empty OriginalPath must NOT wipe SourceFile.
        int idxEmptyOrig = arena.AddRecord("bundle_a", "", pathId: 4, name: "ObjEmpty", ClassIDType.GameObject, sourceFile: sfB);
        Assert.Same(sfB, arena.GetSourceFile(idxEmptyOrig));
        bool bound = arena.TryBindCachedSourceFile(sfA, attachSourceFile: false, (a, b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase));
        Assert.True(bound);
        Assert.Same(sfB, arena.GetSourceFile(idxEmptyOrig));
        Assert.Same(sfA, arena.GetSourceFile(idx1));
        Assert.Null(arena.GetSourceFile(idxNull));

        // 5. DetachSourceFile migration must NOT clobber distinct SourceFile or null on destination origin,
        //    and explicit null override must NOT evict RealObject owned by a different SerializedFile or clear its tag!
        var arena2 = new AssetIndexArena();
        int preExisting = arena2.AddRecord("shared", "disk_1", pathId: 10, name: "PreExisting", ClassIDType.GameObject, sourceFile: sfB);
        int preExistingNull = arena2.AddRecord("shared", "disk_1", pathId: 11, name: "PreExistingNull", ClassIDType.GameObject, sourceFile: null);
        int emptyOrigIdx = arena2.AddRecord("shared", "", pathId: 12, name: "EmptyOrig", ClassIDType.GameObject, sourceFile: sfA);
        var sfDetach = CreateSyntheticSerializedFile("shared", "disk_1");
        int detachOwned = arena2.AddRecord("shared", "disk_2", pathId: 13, name: "DetachOwned", ClassIDType.GameObject, sourceFile: sfDetach);
        int detachNullOverride = arena2.AddRecord("shared", "disk_2", pathId: 14, name: "DetachNullOverride", ClassIDType.GameObject, sourceFile: sfDetach);

        var otherRealObj = CreateSyntheticObject(sfC, pathId: 14);
        var tagOnNullOverride = new RecordingHandleTag();
        arena2.SetSourceFile(detachNullOverride, null);
        arena2.SetRealObject(detachNullOverride, otherRealObj);
        arena2.SetTag(detachNullOverride, tagOnNullOverride);

        var tagOnOwned = new RecordingHandleTag();
        arena2.SetRealObject(detachOwned, CreateSyntheticObject(sfDetach, pathId: 13));
        arena2.SetTag(detachOwned, tagOnOwned);

        arena2.DetachSourceFile(sfDetach);

        // Pre-existing indices in "disk_1" must NOT have been clobbered during empty->disk_1 migration.
        Assert.Same(sfB, arena2.GetSourceFile(preExisting));
        Assert.Null(arena2.GetSourceFile(preExistingNull));
        Assert.Same(sfA, arena2.GetSourceFile(emptyOrigIdx));

        // Detach-owned index was detached and its RealObject + tag cleared.
        Assert.Null(arena2.GetSourceFile(detachOwned));
        Assert.Null(arena2.GetRealObject(detachOwned));
        Assert.Equal(1, tagOnOwned.ClearCount);

        // Explicit-null-override index did NOT belong to sfDetach -> its RealObject (owned by sfC) and tag MUST survive!
        Assert.Null(arena2.GetSourceFile(detachNullOverride));
        Assert.Same(otherRealObj, arena2.GetRealObject(detachNullOverride));
        Assert.Equal(0, tagOnNullOverride.ClearCount);

        // 6. UpsertRecordUnlocked: origin starting with null on index 0 then non-null promotes cleanly and nulls emptied override map.
        var arena3 = new AssetIndexArena();
        int u0 = arena3.AddRecord("promo", "p1", pathId: 1, name: "N0", ClassIDType.GameObject, sourceFile: null);
        int u1 = arena3.AddRecord("promo", "p1", pathId: 2, name: "N1", ClassIDType.GameObject, sourceFile: sfA);
        int u2 = arena3.AddRecord("promo", "p1", pathId: 3, name: "N2", ClassIDType.GameObject, sourceFile: sfA);
        Assert.Null(arena3.GetSourceFile(u0));
        Assert.Same(sfA, arena3.GetSourceFile(u1));
        Assert.Same(sfA, arena3.GetSourceFile(u2));

        // Updating u0 to sfA should remove the last per-index override and null _sourceFilesByIndex.
        arena3.AddRecord("promo", "p1", pathId: 1, name: "N0", ClassIDType.GameObject, sourceFile: sfA);
        Assert.Same(sfA, arena3.GetSourceFile(u0));
        Assert.Null(indexMapField.GetValue(arena3));
    }

    [Fact]
    public void DiscoverScenesAndExternals_DoesNotDoubleCountLoadedFilesAndScansArenaWithoutHandles()
    {
        using var am = new AssetsManager();
        var loadedSf = CreateSyntheticSerializedFileWithObjectTable(
            fileName: "level0",
            originalPath: "level0",
            entries: new[]
            {
                (1L, ClassIDType.GameObject),
                (2L, ClassIDType.GameObject),
                (3L, ClassIDType.GameObject),
                (4L, ClassIDType.GameObject),
                (5L, ClassIDType.MeshRenderer),
                (6L, ClassIDType.SkinnedMeshRenderer),
                (7L, ClassIDType.RenderSettings)
            });
        am.assetsFileList.Add(loadedSf);

        // Index the exact same objects in ProjectIndex.Arena (mirrors normal lazy/eager load state).
        am.ProjectIndex.AddRecord("level0", "level0", 1, "MainStage_Scene", ClassIDType.GameObject, sourceFile: loadedSf);
        am.ProjectIndex.AddRecord("level0", "level0", 2, "CameraRig", ClassIDType.GameObject, sourceFile: loadedSf);
        am.ProjectIndex.AddRecord("level0", "level0", 3, "HeroMesh", ClassIDType.GameObject, sourceFile: loadedSf);
        am.ProjectIndex.AddRecord("level0", "level0", 4, "LightRoot", ClassIDType.GameObject, sourceFile: loadedSf);
        am.ProjectIndex.AddRecord("level0", "level0", 5, "", ClassIDType.MeshRenderer, sourceFile: loadedSf);
        am.ProjectIndex.AddRecord("level0", "level0", 6, "", ClassIDType.SkinnedMeshRenderer, sourceFile: loadedSf);
        am.ProjectIndex.AddRecord("level0", "level0", 7, "", ClassIDType.RenderSettings, sourceFile: loadedSf);

        // Also index an unloaded scene bundle solely in ProjectIndex.Arena with a .unity container.
        am.ProjectIndex.AddRecord("cab-scene1", "scene1.bundle", 10, "ArenaBoss_Stage", ClassIDType.GameObject, container: "assets/scenes/arenaboss.unity");
        am.ProjectIndex.AddRecord("cab-scene1", "scene1.bundle", 11, "Floor", ClassIDType.GameObject);
        am.ProjectIndex.AddRecord("cab-scene1", "scene1.bundle", 12, "Prop", ClassIDType.GameObject);
        am.ProjectIndex.AddRecord("cab-scene1", "scene1.bundle", 13, "", ClassIDType.Terrain);

        var discovery = ProjectLoadingService.DiscoverScenesAndExternals(am, folderPath: null, handles: null);

        Assert.True(discovery.SceneFileStats.TryGetValue("level0", out var loadedStats));
        Assert.Equal(4, loadedStats.GameObjectCount);
        Assert.Equal(2, loadedStats.RendererCount);

        Assert.True(discovery.SceneFileStats.TryGetValue("cab-scene1", out var arenaStats));
        Assert.Equal(3, arenaStats.GameObjectCount);
        Assert.Equal(1, arenaStats.RendererCount);

        Assert.Contains(discovery.Scenes, s => string.Equals(s.ScenePath, "assets/scenes/arenaboss.unity", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(54, TextureFormat.Alpha8)]
    [InlineData(56, TextureFormat.BGR24)]
    [InlineData(57, TextureFormat.BGRA32)]
    [InlineData(58, TextureFormat.BGR24)]
    [InlineData(59, TextureFormat.BGRA32)]
    [InlineData(60, TextureFormat.BGR24)]
    [InlineData(61, TextureFormat.BGRA32)]
    [InlineData(66, TextureFormat.RGBA4444)]
    [InlineData(67, TextureFormat.ARGB4444)]
    [InlineData(68, TextureFormat.RGB565)]
    [InlineData(69, TextureFormat.RGB565)]
    [InlineData(73, TextureFormat.RGB9e5Float)]
    [InlineData(87, TextureFormat.ARGB32)]
    [InlineData(88, TextureFormat.ARGB32)]
    [InlineData(89, TextureFormat.ARGBFloat)]
    [InlineData(141, TextureFormat.YUY2)]
    public void Texture2DArray_TryMapGraphicsFormatToTextureFormat_MapsInternalAndPackedUnityFormats(
        int graphicsFormat,
        TextureFormat expected)
    {
        Assert.True(Texture2DArray.TryMapGraphicsFormatToTextureFormat(graphicsFormat, out var mapped));
        Assert.Equal(expected, mapped);
    }

    [Fact]
    public void Texture2DArray_Format87_Decodes4x4x10Argb32SlicesCleanly()
    {
        const int width = 4;
        const int height = 4;
        const int depth = 10;
        byte[] rawPixels = new byte[width * height * depth * 4]; // 640 bytes (4 B/px ARGB32)
        for (int slice = 0; slice < depth; slice++)
        {
            int sliceOffset = slice * width * height * 4;
            for (int p = 0; p < width * height; p++)
            {
                int off = sliceOffset + p * 4;
                rawPixels[off + 0] = 255; // A
                rawPixels[off + 1] = (byte)(20 + slice * 10); // R
                rawPixels[off + 2] = (byte)(40 + p * 5); // G
                rawPixels[off + 3] = 200; // B
            }
        }

        byte[] payload = BuildTexture2DArrayPayload2022(
            name: "SyntheticArray87",
            graphicsFormat: 87,
            width: width,
            height: height,
            depth: depth,
            mipCount: 1,
            imageData: rawPixels);

        using var ms = new MemoryStream(payload);
        using var fileReader = new FileReader("synthetic.assets", ms) { Endian = EndianType.LittleEndian };
        var sf = CreateSyntheticSerializedFile("synthetic.assets", "synthetic.assets", "2022.3.7f1", fileReader);
        var info = new ObjectInfo
        {
            m_PathID = 500,
            byteStart = 0,
            byteSize = (uint)payload.Length,
            classID = (int)ClassIDType.Texture2DArray
        };

        var objReader = new ObjectReader(fileReader, sf, info);
        var texArray = new Texture2DArray(objReader);

        Assert.False(texArray.IsTruncated);
        Assert.True(texArray.IsFormatSupported);
        Assert.Equal(TextureFormat.ARGB32, texArray.m_TextureFormat);
        Assert.Equal(width, texArray.m_Width);
        Assert.Equal(height, texArray.m_Height);
        Assert.Equal(depth, texArray.m_Depth);

        var converter = new Texture2DArrayConverter(texArray);
        using var slice0 = converter.ConvertSliceToImage(0, flip: false);
        Assert.NotNull(slice0);
        Assert.Equal(width, slice0!.Width);
        Assert.Equal(height, slice0.Height);

        var px0 = slice0.GetPixel(0, 0);
        Assert.Equal(20, px0.Red);
        Assert.Equal(40, px0.Green);
        Assert.Equal(200, px0.Blue);
        Assert.Equal(255, px0.Alpha);
    }

    [Fact]
    public void AssetsManager_Clear_DoesNotThrowOnUninitializedSerializedFile()
    {
        var uninitializedEmpty = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        Assert.Equal(0, uninitializedEmpty.ClearMaterializedObjects());

        var uninitializedPopulated = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        uninitializedPopulated.fileName = "synthetic_uninit.assets";
        uninitializedPopulated.Objects = new List<Object>();
        uninitializedPopulated.ObjectsDic = new Dictionary<long, Object>();
        var obj = CreateSyntheticObject(uninitializedPopulated, pathId: 42);
        uninitializedPopulated.Objects.Add(obj);
        uninitializedPopulated.ObjectsDic[obj.m_PathID] = obj;

        var manager = new AssetsManager();
        manager.assetsFileList.Add(uninitializedEmpty);
        manager.assetsFileList.Add(uninitializedPopulated);

        var ex = Record.Exception(() => manager.Clear());
        Assert.Null(ex);
        Assert.Empty(manager.assetsFileList);
        Assert.Empty(uninitializedPopulated.Objects);
        Assert.Empty(uninitializedPopulated.ObjectsDic);
    }
}
