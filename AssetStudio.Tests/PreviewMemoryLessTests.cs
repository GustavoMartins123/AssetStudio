using System;
using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Models;
using Avalonia;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

public sealed class PreviewMemoryLessTests
{
    private readonly ITestOutputHelper _output;

    public PreviewMemoryLessTests(ITestOutputHelper output)
    {
        _output = output;
    }

    // -------------------------------------------------------------------------
    // 1. 16-bit Index Buffers: Boundary Checks, 2x VRAM Reduction & 0px Parity
    // -------------------------------------------------------------------------

    [Fact]
    public void CanPackIndices16_RespectsUInt16BoundaryAndAvoidsPrimitiveRestartSentinel()
    {
        uint[] maxValid16 = [0u, 1u, 65534u];
        Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.CanPackIndices16(maxValid16, vertexCount: 65535));
        Assert.False(D3D11ShaderPreviewRenderer.SceneRenderer.CanPackIndices16(maxValid16, vertexCount: 65536));
        Assert.False(D3D11ShaderPreviewRenderer.SceneRenderer.CanPackIndices16([0u, 1u, 65535u], vertexCount: 65535));
        Assert.False(D3D11ShaderPreviewRenderer.SceneRenderer.CanPackIndices16(maxValid16, vertexCount: 0));

        if (!IsD3D11Available())
        {
            return;
        }

        const int quads = 512;
        BuildQuadGridSplitMesh(quads, out var s0, out var s1, out var indices, out var min, out var max);

        using var dev16 = new D3D11PreviewDevice();
        using var r16 = new D3D11ShaderPreviewRenderer.SceneRenderer(dev16);
        long base16 = dev16.TrackedGpuMemoryBytes;
        r16.AddPrepackedMesh(1, s0, s1, null, indices, min, max);
        long delta16 = dev16.TrackedGpuMemoryBytes - base16;

        using var dev32 = new D3D11PreviewDevice();
        using var r32 = new D3D11ShaderPreviewRenderer.SceneRenderer(dev32) { ForceDisableIndex16 = true };
        long base32 = dev32.TrackedGpuMemoryBytes;
        r32.AddPrepackedMesh(1, s0, s1, null, indices, min, max);
        long delta32 = dev32.TrackedGpuMemoryBytes - base32;

        Assert.Equal(1, r16.Index16MeshCount);
        Assert.Equal(0, r32.Index16MeshCount);
        long expectedSavedIndexBytes = indices.Length * 2L;
        Assert.Equal(expectedSavedIndexBytes, delta32 - delta16);
        _output.WriteLine($"Index16 VRAM delta={delta16} B vs Index32={delta32} B (saved {delta32 - delta16} B for {indices.Length} indices).");
    }

    [Fact]
    public void Index16Buffer_MatchesIndex32BitExactAcrossBuiltInUrpHdrpFallbackPbrInstancedAndIndirect()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int width = 128;
        const int height = 128;
        BuildQuadGridSplitMesh(16, out var s0, out var s1, out var indices, out var min, out var max);
        var (view, proj, eye, near, far) = CreatePerspectiveCamera(new Vector3(0f, 0f, 6.5f), (float)width / height);

        byte[] RenderScenario(bool disableIndex16, bool enableGpuCulling, bool disableInstancing, out int idx16Count, out int indirectCount)
        {
            using var device = new D3D11PreviewDevice();
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device)
            {
                ForceDisableIndex16 = disableIndex16,
                ForceDisableInstancing = disableInstancing
            };

            renderer.AddPrepackedMesh(1, s0, s1, null, indices, min, max);
            idx16Count = renderer.Index16MeshCount;

            // Built-in, URP, HDRP real shaders + Fallback PBR material
            renderer.AddMaterial(1, PrepareSimpleInstancedPipelineMaterial("Synthetic/BuiltInIndexParity", renderPipelineTag: ""));
            renderer.AddMaterial(2, PrepareSimpleInstancedPipelineMaterial("Synthetic/UrpIndexParity", renderPipelineTag: "UniversalPipeline"));
            renderer.AddMaterial(3, PrepareHdrpInstancedGBufferMaterial());
            renderer.SetFallbackMaterial(4, new FallbackPbrMaterialData(
                BaseColorLinear: new Vector4(0.25f, 0.72f, 0.88f, 1f),
                EmissionColorLinear: Vector4.Zero,
                UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
                Metallic: 0.2f,
                Smoothness: 0.55f,
                NormalScale: 1f,
                AlphaCutoff: 0.5f,
                AlphaMode: 0,
                IsDoubleSided: true,
                IsUnlit: false,
                IsToon: false,
                AutoAlphaClip: false));

            var draws = new List<Scene3DShaderDraw>();
            int itemIdx = 0;
            // 3 instances per pipeline so instancing and indirect compaction paths both execute.
            for (int k = 0; k < 3; k++)
            {
                float y = -1.2f + k * 1.2f;
                draws.Add(MakeDraw(itemIdx++, matKey: 1, meshKey: 1, posUnity: new Vector3(-2.4f, y, 0f), isFallback: false));
                draws.Add(MakeDraw(itemIdx++, matKey: 2, meshKey: 1, posUnity: new Vector3(-0.8f, y, 0f), isFallback: false));
                draws.Add(MakeDraw(itemIdx++, matKey: 3, meshKey: 1, posUnity: new Vector3(0.8f, y, 0f), isFallback: false));
                draws.Add(MakeDraw(itemIdx++, matKey: 4, meshKey: 1, posUnity: new Vector3(2.4f, y, 0f), isFallback: true));
            }

            var opts = Scene3DShaderRenderOptions.UnifiedDefault with
            {
                EnableShadows = false,
                EnableSkybox = false,
                EnableGpuOcclusionCulling = enableGpuCulling
            };

            // Render 2 frames so Hi-Z previous-frame + rescue passes run when GPU culling is enabled.
            _ = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, null, near, far);
            var frame = renderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, null, near, far);
            indirectCount = renderer.LastIndirectDrawCount;
            return frame.RgbaPixels;
        }

        // Direct non-instanced parity
        byte[] direct16 = RenderScenario(disableIndex16: false, enableGpuCulling: false, disableInstancing: true, out int directIdx16, out _);
        byte[] direct32 = RenderScenario(disableIndex16: true, enableGpuCulling: false, disableInstancing: true, out int directIdx32, out _);
        Assert.Equal(1, directIdx16);
        Assert.Equal(0, directIdx32);
        Assert.True(CountLitPixels(direct16) > 500, "Expected visible rendered pixels in direct parity test.");
        Assert.Equal(0, CountDifferentPixels(direct16, direct32, out int directDelta));
        Assert.Equal(0, directDelta);

        // Instanced parity
        byte[] inst16 = RenderScenario(disableIndex16: false, enableGpuCulling: false, disableInstancing: false, out int instIdx16, out _);
        byte[] inst32 = RenderScenario(disableIndex16: true, enableGpuCulling: false, disableInstancing: false, out _, out _);
        Assert.Equal(1, instIdx16);
        Assert.Equal(0, CountDifferentPixels(inst16, inst32, out int instDelta));
        Assert.Equal(0, instDelta);

        // GPU Hi-Z Indirect parity
        byte[] ind16 = RenderScenario(disableIndex16: false, enableGpuCulling: true, disableInstancing: false, out int indIdx16, out int indDraws16);
        byte[] ind32 = RenderScenario(disableIndex16: true, enableGpuCulling: true, disableInstancing: false, out _, out int indDraws32);
        Assert.Equal(1, indIdx16);
        Assert.True(indDraws16 > 0 && indDraws32 > 0, "Expected GPU Hi-Z indirect draws to execute.");
        Assert.Equal(0, CountDifferentPixels(ind16, ind32, out int indDelta));
        Assert.Equal(0, indDelta);
    }

    // -------------------------------------------------------------------------
    // 2. Shared Static-Batch Source VB/IB Slices: 0px Parity + Ref-Count Cleanup
    // -------------------------------------------------------------------------

    [Fact]
    public void SharedStaticBatchMeshSlices_MatchPerSliceMeshesBitExactAndReleaseRefCountedGpuBuffers()
    {
        if (!IsD3D11Available())
        {
            return;
        }

        const int width = 128;
        const int height = 128;
        var sliceCenters = new[]
        {
            new Vector3(-1.8f, 0.8f, 0f),
            new Vector3(0.0f, 0.8f, 0f),
            new Vector3(1.8f, -0.8f, 0f),
            new Vector3(50.0f, 50.0f, 0f) // Outside camera frustum to test per-slice LocalMin/LocalMax
        };

        var sharedS0 = new List<ShaderPreviewRenderer.PositionUv0Vertex>();
        var sharedS1 = new List<ShaderPreviewRenderer.ShadingVertex>();
        var sharedIdx = new List<uint>();
        var sliceDescs = new List<D3D11ShaderPreviewRenderer.SceneRenderer.SharedMeshSliceDesc>();
        var perSliceData = new List<(ShaderPreviewRenderer.PositionUv0Vertex[] S0, ShaderPreviewRenderer.ShadingVertex[] S1, uint[] Idx, Vector3 Min, Vector3 Max)>();

        for (int s = 0; s < sliceCenters.Length; s++)
        {
            var c = sliceCenters[s];
            uint baseV = (uint)sharedS0.Count;
            int startIdx = sharedIdx.Count;
            var localS0 = new ShaderPreviewRenderer.PositionUv0Vertex[4];
            var localS1 = new ShaderPreviewRenderer.ShadingVertex[4];
            uint[] localIdx = [0u, 1u, 2u, 0u, 2u, 3u];

            Vector3[] offsets =
            [
                new(-0.45f, -0.45f, 0f),
                new(0.45f, -0.45f, 0f),
                new(0.45f, 0.45f, 0f),
                new(-0.45f, 0.45f, 0f)
            ];
            Vector2[] uvs = [new(0f, 0f), new(1f, 0f), new(1f, 1f), new(0f, 1f)];
            uint color = ShaderPreviewRenderer.PackColorRgba8(new Vector4(0.2f + s * 0.2f, 0.8f - s * 0.15f, 0.35f + s * 0.1f, 1f));
            var lMin = new Vector3(float.PositiveInfinity);
            var lMax = new Vector3(float.NegativeInfinity);

            for (int v = 0; v < 4; v++)
            {
                var p = c + offsets[v];
                lMin = Vector3.Min(lMin, p);
                lMax = Vector3.Max(lMax, p);
                localS0[v] = new ShaderPreviewRenderer.PositionUv0Vertex(p, uvs[v]);
                localS1[v] = new ShaderPreviewRenderer.ShadingVertex(new Vector3(0f, 0f, 1f), new Vector4(1f, 0f, 0f, 1f), color, uvs[v]);
                sharedS0.Add(localS0[v]);
                sharedS1.Add(localS1[v]);
            }

            for (int i = 0; i < localIdx.Length; i++)
            {
                sharedIdx.Add(baseV + localIdx[i]);
            }

            sliceDescs.Add(new D3D11ShaderPreviewRenderer.SceneRenderer.SharedMeshSliceDesc(
                MeshKey: 100 + s,
                StartIndex: startIdx,
                IndexCount: localIdx.Length,
                LocalMin: lMin,
                LocalMax: lMax));
            perSliceData.Add((localS0, localS1, localIdx, lMin, lMax));
        }

        var (view, proj, eye, near, far) = CreatePerspectiveCamera(new Vector3(0f, 0f, 5.5f), (float)width / height);
        var draws = new List<Scene3DShaderDraw>();
        for (int s = 0; s < sliceCenters.Length; s++)
        {
            var c = sliceCenters[s];
            draws.Add(new Scene3DShaderDraw(
                ItemIndex: s,
                MaterialKey: 1,
                MeshKey: 100 + s,
                WorldUnity: Matrix4x4.Identity,
                ViewDepth: Vector3.Distance(eye, new Vector3(-c.X, c.Y, c.Z)),
                IsFallbackPbr: false,
                CastShadows: 0,
                ReceiveShadows: 0,
                WorldCenterUnity: c,
                WorldBoundsExtentUnity: new Vector3(0.45f, 0.45f, 0.05f)));
        }

        using var devShared = new D3D11PreviewDevice();
        using var rShared = new D3D11ShaderPreviewRenderer.SceneRenderer(devShared);
        rShared.AddMaterial(1, PrepareSimpleInstancedPipelineMaterial("Synthetic/SharedSliceParity", renderPipelineTag: "UniversalPipeline"));
        long memBeforeMesh = devShared.TrackedGpuMemoryBytes;
        rShared.AddSharedVertexMeshSlices(sharedS0.ToArray(), sharedS1.ToArray(), null, sharedIdx.ToArray(), sliceDescs);
        long memAfterShared = devShared.TrackedGpuMemoryBytes;

        Assert.Equal(4, rShared.SharedBufferMeshCount);
        Assert.Equal(1, rShared.DistinctSharedBufferGroupCount);
        Assert.Equal(4, rShared.Index16MeshCount);
        Assert.True(memAfterShared > memBeforeMesh);

        using var devStandalone = new D3D11PreviewDevice();
        using var rStandalone = new D3D11ShaderPreviewRenderer.SceneRenderer(devStandalone);
        rStandalone.AddMaterial(1, PrepareSimpleInstancedPipelineMaterial("Synthetic/SharedSliceParity", renderPipelineTag: "UniversalPipeline"));
        for (int s = 0; s < perSliceData.Count; s++)
        {
            var d = perSliceData[s];
            rStandalone.AddPrepackedMesh(100 + s, d.S0, d.S1, null, d.Idx, d.Min, d.Max);
        }

        foreach (bool useGpuCull in new[] { false, true })
        {
            var opts = Scene3DShaderRenderOptions.UnifiedDefault with
            {
                EnableShadows = false,
                EnableSkybox = false,
                EnableGpuOcclusionCulling = useGpuCull
            };
            _ = rShared.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, null, near, far);
            var fShared = rShared.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, null, near, far);
            _ = rStandalone.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, null, near, far);
            var fStandalone = rStandalone.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, null, near, far);

            Assert.True(CountLitPixels(fShared.RgbaPixels) > 200, "Expected visible shared slice geometry.");
            Assert.Equal(0, CountDifferentPixels(fShared.RgbaPixels, fStandalone.RgbaPixels, out int delta));
            Assert.Equal(0, delta);
        }

        // Verify ref-counted cleanup: removing slices 0..2 keeps shared buffers alive; removing slice 3 releases all GPU bytes.
        long memAfterRender = devShared.TrackedGpuMemoryBytes;
        long expectedMeshBytes = memAfterShared - memBeforeMesh;
        rShared.RemoveMesh(100);
        rShared.RemoveMesh(101);
        rShared.RemoveMesh(102);
        Assert.Equal(1, rShared.SharedBufferMeshCount);
        Assert.Equal(1, rShared.DistinctSharedBufferGroupCount);
        Assert.Equal(memAfterRender, devShared.TrackedGpuMemoryBytes);

        rShared.RemoveMesh(103);
        Assert.Equal(0, rShared.SharedBufferMeshCount);
        Assert.Equal(0, rShared.DistinctSharedBufferGroupCount);
        Assert.Equal(memAfterRender - expectedMeshBytes, devShared.TrackedGpuMemoryBytes);
    }

    // -------------------------------------------------------------------------
    // 3. Grouped Source-Mesh Wave Prep: 1 Decode Per Unique Mesh + 1 Shared Header
    // -------------------------------------------------------------------------

    [Fact]
    public void GroupedSourceMeshWavePrep_DecodesEachMultiSubmeshSourceExactlyOnceAndSharesSingleHeaderAcrossThreads()
    {
        string tempRoot = CreateTempDirectory("grouped_wave_prep");
        try
        {
            const int sourceMeshCount = 4;
            const int subMeshesPerSource = 8;
            var serializedObjects = new List<(long PathId, int TypeIndex, byte[] Payload)>();
            for (int m = 0; m < sourceMeshCount; m++)
            {
                var subSpecs = new (Vector3 Center, Vector3 Extent, int TriOffset, int VertexOffset)[subMeshesPerSource];
                for (int s = 0; s < subMeshesPerSource; s++)
                {
                    subSpecs[s] = (
                        Center: new Vector3(m * 10f + s * 1.5f, 0.5f, s * 0.25f),
                        Extent: new Vector3(0.5f, 0.5f, 0.5f),
                        TriOffset: s * 3,
                        VertexOffset: s * 3);
                }
                serializedObjects.Add((5000L + m, 0, BuildSerializedUnityMeshPayload($"CombinedBatch_{m}", subSpecs)));
            }

            byte[] sfBytes = BuildSerializedFileWithObjects(
                "2022.3.40f1",
                [(ClassId: (int)ClassIDType.Mesh, TypeIndex: 0)],
                serializedObjects.ToArray());

            string assetsPath = Path.Combine(tempRoot, "level_combined.assets");
            File.WriteAllBytes(assetsPath, sfBytes);

            var uniqueMeshes = new List<Scene3DUniqueMesh>(sourceMeshCount * subMeshesPerSource);
            var items = new List<Scene3DRenderItem>(sourceMeshCount * subMeshesPerSource);

            // Interleave slices across all 4 source meshes in orderedItems so a naive per-slice wave picker
            // would split every source mesh across multiple waves and re-decode them repeatedly.
            int meshIndex = 0;
            for (int s = 0; s < subMeshesPerSource; s++)
            {
                for (int m = 0; m < sourceMeshCount; m++)
                {
                    uniqueMeshes.Add(new Scene3DUniqueMesh
                    {
                        MeshIndex = meshIndex,
                        Name = $"CombinedBatch_{m}_sub{s}",
                        MeshSourceFileName = "level_combined.assets",
                        MeshOriginalPath = assetsPath,
                        MeshPathId = 5000L + m,
                        FirstSubMesh = s,
                        SubMeshCount = 1
                    });
                    items.Add(new Scene3DRenderItem
                    {
                        Index = meshIndex,
                        MeshIndex = meshIndex,
                        Name = $"Obj_{m}_{s}",
                        SourceFileName = "level_combined.assets",
                        IsActive = true
                    });
                    meshIndex++;
                }
            }

            var snapshot = new Scene3DPreviewSnapshot
            {
                SceneTitle = "GroupedWaveScene",
                UniqueMeshes = uniqueMeshes,
                Items = items
            };

            using var mainManager = new AssetsManager { LazyLoading = true };
            using var session = new Scene3DShaderAssetSession(
                mainManager,
                name => string.Equals(Path.GetFileName(name), "level_combined.assets", StringComparison.OrdinalIgnoreCase) ? assetsPath : null);

            var matMeshIndex = Scene3DShaderWavePlanner.BuildMaterialMeshIndex(
                items,
                uniqueMeshes.Count,
                _ => (false, 0),
                snapshot);

            var knownMats = new HashSet<int> { 1 }; // Skip firstPair 1-slice warmup so every wave uses full atomic grouping.
            var readyMats = new HashSet<int>();
            var reqFullMats = new HashSet<int>();
            var meshTiers = new Dictionary<int, Scene3DShaderMeshTier>();
            var urgent = new HashSet<int>();

            int startIndex = 0;
            int totalMeshDecodes = 0;
            int totalSharedGroups = 0;
            int totalSharedSlices = 0;
            int waves = 0;

            while (true)
            {
                var sel = Scene3DShaderWavePlanner.SelectPrepWave(
                    snapshot,
                    items,
                    startIndex,
                    includeInactive: false,
                    meshStreamingActive: false,
                    knownMats,
                    readyMats,
                    reqFullMats,
                    meshTiers,
                    urgent,
                    _ => (false, 0, false, false, false),
                    _ => null,
                    effectiveFogMode: 0,
                    uses2DRenderer: false,
                    materialWaveLimit: 8,
                    meshWaveLimit: 4,
                    materialMeshIndex: matMeshIndex);

                startIndex = sel.NextIndex;
                if (sel.WaveMeshes.Count == 0)
                {
                    if (!sel.HasMore) break;
                    Assert.True(waves < 20, "Wave loop exceeded expected bound.");
                    continue;
                }

                waves++;
                var reqs = sel.WaveMeshes.Select(w => (w.MeshIndex, w.FallbackPayload)).ToList();
                var sharedGroups = new List<PreparedSharedScene3DShaderMeshGroup>();
                var lockObj = new object();
                var resultMap = session.PrepareSplitMeshesBatch(
                    snapshot,
                    reqs,
                    CancellationToken.None,
                    maxDegreeOfParallelism: 8,
                    onMeshPrepared: (idx, _) => { lock (lockObj) { meshTiers[idx] = Scene3DShaderMeshTier.FullReady; } },
                    onSharedGroupPrepared: grp =>
                    {
                        lock (lockObj)
                        {
                            sharedGroups.Add(grp);
                            foreach (var sl in grp.Slices)
                            {
                                meshTiers[sl.MeshKey] = Scene3DShaderMeshTier.FullReady;
                            }
                        }
                    },
                    retainResultMap: false);

                Assert.Empty(resultMap);
                totalMeshDecodes += session.LastBatchUniqueMeshDecodeCount;
                totalSharedGroups += session.LastBatchSharedGroupCount;
                totalSharedSlices += session.LastBatchSharedSliceCount;

                // Verify bit-exact parity of shared split buffers against standalone TryPrepareMesh for every slice.
                foreach (var grp in sharedGroups)
                {
                    using (grp)
                    {
                        var s0Span = grp.Stream0Span;
                        var s1Span = grp.Stream1Span;
                        var idxSpan = grp.CombinedIndicesSpan;
                        foreach (var slice in grp.Slices)
                        {
                            var standalone = session.TryPrepareSplitMesh(snapshot, slice.MeshKey, null, CancellationToken.None);
                            Assert.NotNull(standalone?.PrepackedSplit);
                            var sp = standalone!.PrepackedSplit!;
                            Assert.Equal(sp.Indices.Length, slice.IndexCount);
                            for (int i = 0; i < slice.IndexCount; i++)
                            {
                                uint sharedVi = idxSpan[slice.StartIndex + i];
                                uint standaloneVi = sp.Indices[i];
                                Assert.Equal(sp.Stream0[standaloneVi], s0Span[(int)sharedVi]);
                                Assert.Equal(sp.Stream1[standaloneVi], s1Span[(int)sharedVi]);
                            }
                        }
                    }
                }

                if (!sel.HasMore)
                {
                    break;
                }
            }

            Assert.Equal(sourceMeshCount * subMeshesPerSource, meshTiers.Count);
            Assert.Equal(sourceMeshCount, totalMeshDecodes);
            Assert.Equal(sourceMeshCount, totalSharedGroups);
            Assert.Equal(sourceMeshCount * subMeshesPerSource, totalSharedSlices);
            // Only ONE SerializedFile header opened across all 8 worker threads!
            Assert.Equal(1, session.TotalBundleOpenCount);
            _output.WriteLine($"Grouped wave prep: waves={waves}, decodes={totalMeshDecodes}/{sourceMeshCount}, sharedGroups={totalSharedGroups}, sharedSlices={totalSharedSlices}, openFiles={session.TotalBundleOpenCount}.");
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    // -------------------------------------------------------------------------
    // 4. Idle Standalone File Header Release + Transparent Re-Open
    // -------------------------------------------------------------------------

    [Fact]
    public void ReleaseIdleStandaloneFileHeaders_FreesStandaloneHeaderAndReopensTransparentlyOnDemand()
    {
        string tempRoot = CreateTempDirectory("idle_standalone_release");
        try
        {
            byte[] meshPayload = BuildSerializedUnityMeshPayload(
                "StandaloneMesh",
                [(Center: Vector3.Zero, Extent: Vector3.One, TriOffset: 0, VertexOffset: 0)]);
            byte[] sfBytes = BuildSerializedFileWithObjects(
                "2022.3.40f1",
                [(ClassId: (int)ClassIDType.Mesh, TypeIndex: 0)],
                [(PathId: 9001L, TypeIndex: 0, Payload: meshPayload)]);
            string standalonePath = Path.Combine(tempRoot, "resources.assets");
            File.WriteAllBytes(standalonePath, sfBytes);

            var snapshot = new Scene3DPreviewSnapshot
            {
                SceneTitle = "StandaloneReleaseScene",
                UniqueMeshes =
                [
                    new Scene3DUniqueMesh
                    {
                        MeshIndex = 0,
                        Name = "StandaloneMesh",
                        MeshSourceFileName = "resources.assets",
                        MeshOriginalPath = standalonePath,
                        MeshPathId = 9001L,
                        FirstSubMesh = 0,
                        SubMeshCount = 1
                    }
                ]
            };

            using var mainManager = new AssetsManager { LazyLoading = true };
            using var session = new Scene3DShaderAssetSession(
                mainManager,
                name => string.Equals(Path.GetFileName(name), "resources.assets", StringComparison.OrdinalIgnoreCase) ? standalonePath : null);

            var firstPrepared = session.TryPrepareSplitMesh(snapshot, 0, null, CancellationToken.None);
            Assert.NotNull(firstPrepared?.PrepackedSplit);
            Assert.Equal(1, session.OpenStandaloneFileCount);
            Assert.Equal(1, session.OpenBundleCount);
            Assert.True(session.OpenBundleEstimatedBytes > 0);

            // Releasing idle standalone headers drops the open FileStream-backed SerializedFile cleanly.
            int released = session.ReleaseIdleStandaloneFileHeaders();
            Assert.Equal(1, released);
            Assert.Equal(0, session.OpenStandaloneFileCount);
            Assert.Equal(0, session.OpenBundleCount);
            Assert.Equal(0L, session.OpenBundleEstimatedBytes);
            Assert.Equal(0, session.ReleaseIdleStandaloneFileHeaders());

            // Subsequent query transparently re-opens resources.assets and returns identical mesh data.
            var secondPrepared = session.TryPrepareSplitMesh(snapshot, 0, null, CancellationToken.None);
            Assert.NotNull(secondPrepared?.PrepackedSplit);
            Assert.Equal(firstPrepared!.PrepackedSplit!.Stream0.Length, secondPrepared!.PrepackedSplit!.Stream0.Length);
            Assert.Equal(1, session.OpenStandaloneFileCount);
            Assert.Equal(2, session.TotalBundleOpenCount);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    // -------------------------------------------------------------------------
    // 5. Tightened Shared LZ4 Cache Caps, Linear Texture Dedup & Active Lightmaps
    // -------------------------------------------------------------------------

    [Fact]
    public void SharedLz4CacheCaps_LinearTextureCacheKeyAndDemandDrivenActiveLightmaps()
    {
        Assert.Equal(64L * 1024 * 1024, ShaderPreviewSceneCache.SharedMaxTextureBytes);
        Assert.Equal(long.MaxValue, ShaderPreviewSceneCache.Shared.MaxReaderBytes);

        var sessionCache = ShaderPreviewSceneCache.CreateSessionCache();
        Assert.Equal(long.MaxValue, sessionCache.MaxReaderBytes);
        Assert.Equal(ShaderPreviewSceneCache.SharedMaxTextureBytes, sessionCache.MaxTextureBytes);

        var rk1 = new ShaderPreviewSceneCache.ReaderCacheKey("bundle.assets", 10);
        var rk2 = new ShaderPreviewSceneCache.ReaderCacheKey("bundle.assets", 11);
        var r1 = (ShaderPreviewReader)RuntimeHelpers.GetUninitializedObject(typeof(LegacyShaderPreview));
        var r2 = (ShaderPreviewReader)RuntimeHelpers.GetUninitializedObject(typeof(LegacyShaderPreview));
        sessionCache.GetOrAddReader(rk1, () => r1);
        sessionCache.GetOrAddReader(rk2, () => r2);
        Assert.Equal(2, sessionCache.ReaderCount);
        Assert.True(sessionCache.TrimToFraction(0.5) > 0);
        Assert.Equal(1, sessionCache.ReaderCount);
        Assert.True(sessionCache.ClearReaders() > 0);
        Assert.Equal(0, sessionCache.ReaderCount);
        Assert.Equal(0L, sessionCache.ReaderBytes);

        var stubScoped = sessionCache.CreateScopedView(static (_, _, _) => null);
        var texKey = new ShaderPreviewSceneCache.TextureCacheKey("bundle.assets", 42L, LinearColorSpace: false);
        var decoded = new ShaderPreviewTexture(
            16, 16, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, new byte[16 * 16 * 4],
            Filter: 1, Wrap: 0, Anisotropy: 1, MipBias: 0f);
        Assert.Same(decoded, stubScoped.GetOrAddTexture(texKey, () => decoded));
        Assert.Equal(0, sessionCache.TextureCount);
        Assert.Equal(0L, sessionCache.TextureBytes);
        Assert.True(stubScoped.TryGetTexture(texKey, out var liveHit));
        Assert.Same(decoded, liveHit);

        // BuildTextureAssetCacheKey omits LinearColorSpace so linear textures (e.g. normal/mask maps)
        // share a single GPU texture upload across gamma and linear shaders (Srgb is tracked separately).
        var keyGamma = new ShaderPreviewSceneCache.TextureCacheKey("shared.assets", 42L, LinearColorSpace: false);
        var keyLinear = new ShaderPreviewSceneCache.TextureCacheKey("shared.assets", 42L, LinearColorSpace: true);
        Assert.Equal(
            ShaderPreviewSceneCache.BuildTextureAssetCacheKey(keyGamma, ShaderPreviewTextureDimension.Texture2D),
            ShaderPreviewSceneCache.BuildTextureAssetCacheKey(keyLinear, ShaderPreviewTextureDimension.Texture2D));

        // CollectReferencedLightmapIndices returns only active-referenced lightmaps when includeInactive=false,
        // includes inactive-only lightmaps when includeInactive=true, and excludes unreferenced lightmaps.
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "LightmapFilterScene",
            Items =
            [
                new Scene3DRenderItem { Index = 0, MeshIndex = 0, IsActive = true, LightmapIndex = 0 },
                new Scene3DRenderItem { Index = 1, MeshIndex = 0, IsActive = false, LightmapIndex = 1 },
                new Scene3DRenderItem { Index = 2, MeshIndex = 0, IsActive = true, IsCollider = true, LightmapIndex = 2 }
            ]
        };

        var activeOnly = MainWindow.CollectReferencedLightmapIndices(snapshot, includeInactive: false);
        Assert.Single(activeOnly);
        Assert.Contains(0, activeOnly);

        var withInactive = MainWindow.CollectReferencedLightmapIndices(snapshot, includeInactive: true);
        Assert.Equal(2, withInactive.Count);
        Assert.Contains(0, withInactive);
        Assert.Contains(1, withInactive);
        Assert.DoesNotContain(2, withInactive);
    }

    // -------------------------------------------------------------------------
    // 6. CPU Occluder Meshes Dropped Under D3D11 GPU Hi-Z Mode
    // -------------------------------------------------------------------------

    [Fact]
    public void MeshPreviewControl_SkipsAndReleasesCpuOccludersWhenGpuHiZActive_AndReRequestsOnLegacyFallback()
    {
        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "OccluderMemoryLessScene",
            UniqueMeshes =
            [
                new Scene3DUniqueMesh { MeshIndex = 0, Name = "WallMesh" }
            ],
            Items =
            [
                new Scene3DRenderItem { Index = 0, MeshIndex = 0, Name = "Wall", IsActive = true }
            ]
        };

        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => true);
        vm.LoadSnapshot(snapshot);
        vm.EnableOcclusionCulling = true;

        var control = new MeshPreviewControl();
        control.Arrange(new Rect(0, 0, 640, 360));
        control.LoadFullScene3DStreaming(snapshot, vm);

        int fallbackSyncRequests = 0;
        bool requestedMeshes = false;
        control.Scene3DGlFallbackSyncRequested += (_, needMeshes, _) =>
        {
            fallbackSyncRequests++;
            requestedMeshes |= needMeshes;
        };

        var occluder = new Scene3DOccluderMesh([0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f], [0, 1, 2]);
        var payload = new Scene3DMeshGeometryPayload
        {
            InterleavedPosNormUv =
            [
                0f, 0f, 0f,  0f, 0f, 1f,  0f, 0f,
                1f, 0f, 0f,  0f, 0f, 1f,  1f, 0f,
                0f, 1f, 0f,  0f, 0f, 1f,  0f, 1f
            ],
            Indices = [0, 1, 2],
            OccluderMesh = occluder
        };

        // Pre-populate occluder before activating GPU Hi-Z, then verify activating GPU Hi-Z releases it immediately.
        control.SetSceneShaderOccluders(snapshot, [(0, occluder)]);
        Assert.Equal(1, control.RetainedCpuOccluderCount);

        control.SetSceneShaderGpuHiZActive(true);
        Assert.False(control.ShouldRetainCpuOccluderMeshes());
        Assert.Equal(0, control.RetainedCpuOccluderCount);

        // Both ApplyScene3DMeshBatch and SetSceneShaderOccluders must skip storing CPU occluders under GPU Hi-Z.
        control.ApplyScene3DMeshBatch(snapshot, [(0, payload)]);
        control.SetSceneShaderOccluders(snapshot, [(0, occluder)]);
        Assert.Equal(0, control.RetainedCpuOccluderCount);
        Assert.Equal(0, fallbackSyncRequests);

        // Switching to legacy OpenGL Wireframe mode re-enables CPU occluder retention and triggers lazy fallback sync.
        control.SetScene3DDisplayMode(Scene3DDisplayMode.Wireframe);
        Assert.True(control.ShouldRetainCpuOccluderMeshes());
        Assert.Equal(1, fallbackSyncRequests);
        Assert.True(requestedMeshes);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static bool IsD3D11Available() =>
        OperatingSystem.IsWindows() && D3D11PreviewDevice.IsSupportedOnCurrentHost();

    private static void BuildQuadGridSplitMesh(
        int quadCount,
        out ShaderPreviewRenderer.PositionUv0Vertex[] stream0,
        out ShaderPreviewRenderer.ShadingVertex[] stream1,
        out uint[] indices,
        out Vector3 localMin,
        out Vector3 localMax)
    {
        int cols = Math.Max(1, (int)MathF.Ceiling(MathF.Sqrt(quadCount)));
        int rows = (quadCount + cols - 1) / cols;
        stream0 = new ShaderPreviewRenderer.PositionUv0Vertex[quadCount * 4];
        stream1 = new ShaderPreviewRenderer.ShadingVertex[quadCount * 4];
        indices = new uint[quadCount * 6];
        localMin = new Vector3(float.PositiveInfinity);
        localMax = new Vector3(float.NegativeInfinity);

        float cellW = 0.9f / cols;
        float cellH = 0.9f / rows;
        for (int q = 0; q < quadCount; q++)
        {
            int cx = q % cols;
            int cy = q / cols;
            float x0 = -0.45f + cx * cellW;
            float y0 = -0.45f + cy * cellH;
            float x1 = x0 + cellW * 0.92f;
            float y1 = y0 + cellH * 0.92f;

            int vBase = q * 4;
            uint color = ShaderPreviewRenderer.PackColorRgba8(new Vector4(
                0.2f + 0.7f * ((cx + 0.5f) / cols),
                0.2f + 0.7f * ((cy + 0.5f) / rows),
                0.65f,
                1f));

            Vector3[] pts = [new(x0, y0, 0f), new(x1, y0, 0f), new(x1, y1, 0f), new(x0, y1, 0f)];
            Vector2[] uvs = [new(0f, 0f), new(1f, 0f), new(1f, 1f), new(0f, 1f)];
            for (int k = 0; k < 4; k++)
            {
                localMin = Vector3.Min(localMin, pts[k]);
                localMax = Vector3.Max(localMax, pts[k]);
                stream0[vBase + k] = new ShaderPreviewRenderer.PositionUv0Vertex(pts[k], uvs[k]);
                stream1[vBase + k] = new ShaderPreviewRenderer.ShadingVertex(new Vector3(0f, 0f, 1f), new Vector4(1f, 0f, 0f, 1f), color, uvs[k]);
            }

            int iBase = q * 6;
            indices[iBase + 0] = (uint)(vBase + 0);
            indices[iBase + 1] = (uint)(vBase + 1);
            indices[iBase + 2] = (uint)(vBase + 2);
            indices[iBase + 3] = (uint)(vBase + 0);
            indices[iBase + 4] = (uint)(vBase + 2);
            indices[iBase + 5] = (uint)(vBase + 3);
        }
    }

    private static (Matrix4x4 View, Matrix4x4 Proj, Vector3 Eye, float Near, float Far) CreatePerspectiveCamera(Vector3 eyeRh, float aspect)
    {
        const float near = 0.1f;
        const float far = 100f;
        var view = Matrix4x4.CreateLookAt(eyeRh, Vector3.Zero, Vector3.UnitY);
        var proj = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, aspect, near, far);
        return (view, proj, eyeRh, near, far);
    }

    private static Scene3DShaderDraw MakeDraw(int itemIndex, int matKey, int meshKey, Vector3 posUnity, bool isFallback) =>
        new(
            ItemIndex: itemIndex,
            MaterialKey: matKey,
            MeshKey: meshKey,
            WorldUnity: Matrix4x4.CreateTranslation(posUnity),
            ViewDepth: 6.5f,
            IsFallbackPbr: isFallback,
            CastShadows: 0,
            ReceiveShadows: 0,
            WorldCenterUnity: posUnity,
            WorldBoundsExtentUnity: new Vector3(0.5f, 0.5f, 0.1f));

    private static ShaderPreviewScene PrepareSimpleInstancedPipelineMaterial(string shaderName, string renderPipelineTag)
    {
        const int maxInst = 64;
        const string nonInstVsHlsl = """
            cbuffer UnityPerDraw : register(b0) { float4x4 unity_ObjectToWorld; float4x4 unity_WorldToObject; };
            cbuffer UnityPerFrame : register(b1) { float4x4 unity_MatrixVP; };
            struct VsIn { float4 pos : POSITION; float3 norm : NORMAL; float4 col : COLOR0; };
            struct VsOut { float4 svPos : SV_POSITION; float4 color : COLOR0; };
            VsOut main(VsIn v) {
                VsOut o;
                float4 wp = mul(unity_ObjectToWorld, float4(v.pos.xyz, 1.0));
                o.svPos = mul(unity_MatrixVP, wp);
                o.color = float4(v.col.rgb * (0.65 + 0.35 * saturate(v.norm.z)), 1.0);
                return o;
            }
            """;
        const string instVsHlsl = """
            struct PerDrawInst { float4x4 unity_ObjectToWorld; float4x4 unity_WorldToObject; };
            cbuffer UnityInstancing_PerDraw0 : register(b0) { PerDrawInst unity_Builtins0Array[64]; };
            cbuffer UnityPerFrame : register(b1) { float4x4 unity_MatrixVP; };
            cbuffer UnityDrawCallInfo : register(b2) { uint unity_BaseInstanceID; uint unity_InstanceCount; uint2 _pad; };
            struct VsIn { float4 pos : POSITION; float3 norm : NORMAL; float4 col : COLOR0; uint instId : SV_InstanceID; };
            struct VsOut { float4 svPos : SV_POSITION; float4 color : COLOR0; };
            VsOut main(VsIn v) {
                VsOut o;
                uint id = v.instId + unity_BaseInstanceID;
                float4 wp = mul(unity_Builtins0Array[id].unity_ObjectToWorld, float4(v.pos.xyz, 1.0));
                o.svPos = mul(unity_MatrixVP, wp);
                o.color = float4(v.col.rgb * (0.65 + 0.35 * saturate(v.norm.z)), 1.0);
                return o;
            }
            """;
        const string psHlsl = """
            struct PsIn { float4 svPos : SV_POSITION; float4 color : COLOR0; };
            float4 main(PsIn i) : SV_Target0 { return i.color; }
            """;

        var perFrameCb = new ShaderPreviewBuffer("UnityPerFrame", 1, 64,
            [new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)]);
        var drawInfoCb = new ShaderPreviewBuffer("UnityDrawCallInfo", 2, 16,
            [
                new ShaderPreviewParameter("unity_BaseInstanceID", 5, 1, 1, false, 1, 0),
                new ShaderPreviewParameter("unity_InstanceCount", 5, 1, 1, false, 1, 4)
            ]);
        var nonInstPerDraw = new ShaderPreviewBuffer("UnityPerDraw", 0, 128,
            [
                new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                new ShaderPreviewParameter("unity_WorldToObject", 0, 4, 4, true, 1, 64)
            ]);
        var instPerDraw = new ShaderPreviewBuffer("UnityInstancing_PerDraw0", 0, maxInst * 128,
            [
                new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                new ShaderPreviewParameter("unity_WorldToObject", 0, 4, 4, true, 1, 64)
            ])
        {
            InstancedArrays =
            [
                new ShaderPreviewInstancedArray("unity_Builtins0Array", 0, 128, maxInst,
                [
                    new ShaderPreviewInstancedMember("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                    new ShaderPreviewInstancedMember("unity_WorldToObject", 0, 4, 4, true, 1, 64)
                ])
            ]
        };

        var nonInstVs = new ShaderPreviewStage(CompileHlsl(nonInstVsHlsl, "main", "vs_5_0"), [nonInstPerDraw, perFrameCb], []);
        var instVs = new ShaderPreviewStage(CompileHlsl(instVsHlsl, "main", "vs_5_0"), [instPerDraw, perFrameCb, drawInfoCb], []);
        var ps = new ShaderPreviewStage(CompileHlsl(psHlsl, "main", "ps_5_0"), [], []);

        string mode = string.Equals(renderPipelineTag, "UniversalPipeline", StringComparison.OrdinalIgnoreCase)
            ? "UniversalForward"
            : "ForwardBase";
        var pass = new SyntheticPassDef(mode, mode, [([], nonInstVs), (["INSTANCING_ON"], instVs)], [([], ps), (["INSTANCING_ON"], ps)])
        {
            State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
        };
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(renderPipelineTag))
        {
            tags["RenderPipeline"] = renderPipelineTag;
        }
        var sub = new ShaderPreviewSubShader(tags, "", [pass]);
        return ShaderPreviewService.PrepareFromReader(new SyntheticShaderPreviewReader(shaderName, [sub]));
    }

    private static ShaderPreviewScene PrepareHdrpInstancedGBufferMaterial()
    {
        const int maxInst = 64;
        const string nonInstVsHlsl = """
            cbuffer UnityPerDraw : register(b0) { float4x4 unity_ObjectToWorld; float4x4 unity_WorldToObject; };
            cbuffer ShaderVariablesGlobal : register(b1) { float4x4 _ViewProjMatrix; float4 _WorldSpaceCameraPos_Internal; };
            struct VsIn { float4 pos : POSITION; float3 norm : NORMAL; float4 col : COLOR0; };
            struct VsOut { float4 svPos : SV_POSITION; float4 color : COLOR0; };
            VsOut main(VsIn v) {
                VsOut o;
                float4 wp = mul(unity_ObjectToWorld, float4(v.pos.xyz, 1.0));
                wp.xyz -= _WorldSpaceCameraPos_Internal.xyz;
                o.svPos = mul(_ViewProjMatrix, wp);
                o.color = float4(v.col.rgb, 1.0);
                return o;
            }
            """;
        const string instVsHlsl = """
            struct PerDrawInst { float4x4 unity_ObjectToWorld; float4x4 unity_WorldToObject; };
            cbuffer UnityInstancing_PerDraw0 : register(b0) { PerDrawInst unity_Builtins0Array[64]; };
            cbuffer ShaderVariablesGlobal : register(b1) { float4x4 _ViewProjMatrix; float4 _WorldSpaceCameraPos_Internal; };
            cbuffer UnityDrawCallInfo : register(b2) { uint unity_BaseInstanceID; uint unity_InstanceCount; uint2 _pad; };
            struct VsIn { float4 pos : POSITION; float3 norm : NORMAL; float4 col : COLOR0; uint instId : SV_InstanceID; };
            struct VsOut { float4 svPos : SV_POSITION; float4 color : COLOR0; };
            VsOut main(VsIn v) {
                VsOut o;
                uint id = v.instId + unity_BaseInstanceID;
                float4 wp = mul(unity_Builtins0Array[id].unity_ObjectToWorld, float4(v.pos.xyz, 1.0));
                wp.xyz -= _WorldSpaceCameraPos_Internal.xyz;
                o.svPos = mul(_ViewProjMatrix, wp);
                o.color = float4(v.col.rgb, 1.0);
                return o;
            }
            """;
        const string gbufPsHlsl = """
            struct PsIn { float4 svPos : SV_POSITION; float4 color : COLOR0; };
            struct GBufferOut { float4 rt0 : SV_Target0; float4 rt1 : SV_Target1; float4 rt2 : SV_Target2; float4 rt3 : SV_Target3; };
            GBufferOut main(PsIn i) {
                GBufferOut o;
                o.rt0 = float4(i.color.rgb, 1.0);
                o.rt1 = float4(0.0, 0.0, 136.0 / 255.0, 0.55);
                o.rt2 = float4(0.0, 0.0, 0.0, 0.0);
                o.rt3 = float4(2048.0, 1.0, 1024.0, 0.0);
                return o;
            }
            """;

        var globalCb = new ShaderPreviewBuffer("ShaderVariablesGlobal", 1, 80,
            [
                new ShaderPreviewParameter("_ViewProjMatrix", 0, 4, 4, true, 1, 0),
                new ShaderPreviewParameter("_WorldSpaceCameraPos_Internal", 0, 1, 4, false, 1, 64)
            ]);
        var drawInfoCb = new ShaderPreviewBuffer("UnityDrawCallInfo", 2, 16,
            [
                new ShaderPreviewParameter("unity_BaseInstanceID", 5, 1, 1, false, 1, 0),
                new ShaderPreviewParameter("unity_InstanceCount", 5, 1, 1, false, 1, 4)
            ]);
        var nonInstPerDraw = new ShaderPreviewBuffer("UnityPerDraw", 0, 128,
            [
                new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                new ShaderPreviewParameter("unity_WorldToObject", 0, 4, 4, true, 1, 64)
            ]);
        var instPerDraw = new ShaderPreviewBuffer("UnityInstancing_PerDraw0", 0, maxInst * 128,
            [
                new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                new ShaderPreviewParameter("unity_WorldToObject", 0, 4, 4, true, 1, 64)
            ])
        {
            InstancedArrays =
            [
                new ShaderPreviewInstancedArray("unity_Builtins0Array", 0, 128, maxInst,
                [
                    new ShaderPreviewInstancedMember("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                    new ShaderPreviewInstancedMember("unity_WorldToObject", 0, 4, 4, true, 1, 64)
                ])
            ]
        };

        var nonInstVs = new ShaderPreviewStage(CompileHlsl(nonInstVsHlsl, "main", "vs_5_0"), [nonInstPerDraw, globalCb], []);
        var instVs = new ShaderPreviewStage(CompileHlsl(instVsHlsl, "main", "vs_5_0"), [instPerDraw, globalCb, drawInfoCb], []);
        var gbufPs = new ShaderPreviewStage(CompileHlsl(gbufPsHlsl, "main", "ps_5_0"), [], []);
        var depthPs = new ShaderPreviewStage(CompileHlsl("void main(float4 p : SV_POSITION) { }", "main", "ps_5_0"), [], []);

        var passes = new List<ShaderPreviewPassDefinition>
        {
            new SyntheticPassDef("GBuffer", "GBuffer", [([], nonInstVs), (["INSTANCING_ON"], instVs)], [([], gbufPs), (["INSTANCING_ON"], gbufPs)])
            {
                State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Equal, ZWrite = true }
            },
            new SyntheticPassDef("DepthOnly", "DepthOnly", [([], nonInstVs), (["INSTANCING_ON"], instVs)], [([], depthPs), (["INSTANCING_ON"], depthPs)])
            {
                State = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true }
            }
        };
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "", passes);
        return ShaderPreviewService.PrepareFromReader(new SyntheticShaderPreviewReader("Synthetic/HdrpIndexParity", [sub]));
    }

    private static int CountLitPixels(byte[] pixels)
    {
        int lit = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i] > 5 || pixels[i + 1] > 5 || pixels[i + 2] > 5) lit++;
        }
        return lit;
    }

    private static int CountDifferentPixels(byte[] a, byte[] b, out int maxChannelDelta)
    {
        Assert.Equal(a.Length, b.Length);
        int diff = 0;
        int maxDelta = 0;
        for (int i = 0; i < a.Length; i += 4)
        {
            int localMax = Math.Max(
                Math.Max(Math.Abs(a[i] - b[i]), Math.Abs(a[i + 1] - b[i + 1])),
                Math.Max(Math.Abs(a[i + 2] - b[i + 2]), Math.Abs(a[i + 3] - b[i + 3])));
            if (localMax > 0)
            {
                diff++;
                if (localMax > maxDelta) maxDelta = localMax;
            }
        }
        maxChannelDelta = maxDelta;
        return diff;
    }

    private static string CreateTempDirectory(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"as_memless_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private static byte[] BuildSerializedUnityMeshPayload(
        string name,
        (Vector3 Center, Vector3 Extent, int TriOffset, int VertexOffset)[] subMeshes)
    {
        int totalVerts = subMeshes.Length * 3;
        int totalIndices = subMeshes.Length * 3;
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        WriteAlignedString(bw, ms, name);
        bw.Write(subMeshes.Length);
        for (int s = 0; s < subMeshes.Length; s++)
        {
            var sm = subMeshes[s];
            bw.Write((uint)(sm.TriOffset * 2));
            bw.Write(3u);
            bw.Write((int)GfxPrimitiveType.Triangles);
            bw.Write(0u);
            bw.Write((uint)sm.VertexOffset);
            bw.Write(3u);
            bw.Write(sm.Center.X); bw.Write(sm.Center.Y); bw.Write(sm.Center.Z);
            bw.Write(sm.Extent.X); bw.Write(sm.Extent.Y); bw.Write(sm.Extent.Z);
        }

        bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);
        bw.Write(0); bw.Write(0); bw.Write(0u);
        bw.Write(0); bw.Write(0);
        bw.Write((byte)0); bw.Write((byte)1); bw.Write((byte)1); bw.Write((byte)1);
        AlignStream(bw, ms, 4);
        bw.Write(0);
        bw.Write(totalIndices * 2);
        for (int i = 0; i < totalIndices; i++) bw.Write((ushort)i);
        AlignStream(bw, ms, 4);

        bw.Write((uint)totalVerts);
        bw.Write(14);
        for (int ch = 0; ch < 14; ch++)
        {
            switch (ch)
            {
                case 0: bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)3); break;
                case 1: bw.Write((byte)0); bw.Write((byte)12); bw.Write((byte)0); bw.Write((byte)3); break;
                case 4: bw.Write((byte)0); bw.Write((byte)24); bw.Write((byte)0); bw.Write((byte)2); break;
                default: bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); break;
            }
        }

        bw.Write(totalVerts * 32);
        for (int s = 0; s < subMeshes.Length; s++)
        {
            var c = subMeshes[s].Center;
            (float X, float Y, float Z, float U, float V)[] tri =
            [
                (c.X, c.Y, c.Z, 0f, 0f),
                (c.X + 1f, c.Y, c.Z + 0.2f, 1f, 0f),
                (c.X + 0.5f, c.Y + 1f, c.Z - 0.2f, 0.5f, 1f)
            ];
            for (int k = 0; k < 3; k++)
            {
                bw.Write(tri[k].X); bw.Write(tri[k].Y); bw.Write(tri[k].Z);
                bw.Write(0f); bw.Write(0f); bw.Write(1f);
                bw.Write(tri[k].U); bw.Write(tri[k].V);
            }
        }
        AlignStream(bw, ms, 4);

        for (int i = 0; i < 4; i++) WriteEmptyPackedFloatVector(bw);
        for (int i = 0; i < 3; i++) WriteEmptyPackedIntVector(bw);
        WriteEmptyPackedFloatVector(bw);
        for (int i = 0; i < 2; i++) WriteEmptyPackedIntVector(bw);
        bw.Write(0u);
        bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(1f); bw.Write(1f); bw.Write(1f);
        bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);
        bw.Write(1f); bw.Write(1f);
        bw.Write(0UL); bw.Write(0u);
        WriteAlignedString(bw, ms, string.Empty);

        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildSerializedFileWithObjects(
        string unityVersion,
        (int ClassId, int TypeIndex)[] types,
        (long PathId, int TypeIndex, byte[] Payload)[] objects)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        const int headerSize = 48;
        bw.Write(new byte[headerSize]);
        bw.Write(Encoding.UTF8.GetBytes(unityVersion + "\0"));
        bw.Write(19);
        bw.Write((byte)0);

        bw.Write(types.Length);
        for (int t = 0; t < types.Length; t++)
        {
            bw.Write(types[t].ClassId);
            bw.Write((byte)0);
            bw.Write((short)-1);
            bw.Write(new byte[16]);
        }

        bw.Write(objects.Length);
        long start = 0;
        for (int i = 0; i < objects.Length; i++)
        {
            AlignStream(bw, ms, 4);
            bw.Write(objects[i].PathId);
            bw.Write(start);
            bw.Write((uint)objects[i].Payload.Length);
            bw.Write(objects[i].TypeIndex);
            start += (objects[i].Payload.Length + 7) & ~7;
        }

        bw.Write(0); bw.Write(0); bw.Write(0); bw.Write((byte)0);
        uint metadataSize = (uint)(ms.Position - headerSize);
        AlignStream(bw, ms, 16);
        long dataOffset = ms.Position;

        for (int i = 0; i < objects.Length; i++)
        {
            bw.Write(objects[i].Payload);
            while ((ms.Position - dataOffset) % 8 != 0) bw.Write((byte)0);
        }

        bw.Flush();
        byte[] bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), 22u);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), metadataSize);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24), bytes.Length);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), dataOffset);
        return bytes;
    }

    private static void WriteAlignedString(BinaryWriter bw, Stream ms, string text)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        bw.Write(utf8.Length);
        bw.Write(utf8);
        AlignStream(bw, ms, 4);
    }

    private static void AlignStream(BinaryWriter bw, Stream ms, int alignment)
    {
        long mod = ms.Position % alignment;
        if (mod != 0)
        {
            long pad = alignment - mod;
            for (long i = 0; i < pad; i++) bw.Write((byte)0);
        }
    }

    private static void WriteEmptyPackedFloatVector(BinaryWriter bw)
    {
        bw.Write(0u); bw.Write(0f); bw.Write(0f); bw.Write(0);
        bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0);
    }

    private static void WriteEmptyPackedIntVector(BinaryWriter bw)
    {
        bw.Write(0u); bw.Write(0);
        bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0);
    }

    private sealed record SyntheticPassDef(
        string passName,
        string mode,
        (string[] Keywords, ShaderPreviewStage Stage)[] vertexVariants,
        (string[] Keywords, ShaderPreviewStage Stage)[] pixelVariants)
        : ShaderPreviewPassDefinition(PassType.Normal, passName, mode, "", [0], [0])
    {
        public string Mode { get; } = mode;
        public (string[] Keywords, ShaderPreviewStage Stage)[] VertexVariants { get; } = vertexVariants;
        public (string[] Keywords, ShaderPreviewStage Stage)[] PixelVariants { get; } = pixelVariants;
        public ShaderPreviewState State { get; init; } = new();
    }

    private sealed class SyntheticShaderPreviewReader(
        string name,
        IReadOnlyList<ShaderPreviewSubShader> subShaders) : ShaderPreviewReader
    {
        public override string Name { get; } = name;
        public override IReadOnlyDictionary<string, Vector4> Values { get; } = new Dictionary<string, Vector4>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> TextureDefaults { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> Dependencies { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlySet<string> PropertyKeywords { get; } = new HashSet<string>(StringComparer.Ordinal);
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders { get; } = subShaders;

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind)
        {
            if (pass is not SyntheticPassDef def) return [];
            return kind switch
            {
                ShaderPreviewProgramKind.Vertex => def.VertexVariants.Select(static v => (IReadOnlyList<string>)v.Keywords),
                ShaderPreviewProgramKind.Pixel => def.PixelVariants.Select(static p => (IReadOnlyList<string>)p.Keywords),
                _ => []
            };
        }

        public override LegacyShaderPreviewPass PreparePass(
            ShaderPreviewSubShader subShader,
            ShaderPreviewPassDefinition pass,
            IReadOnlySet<string> enabledKeywords,
            IReadOnlyDictionary<string, Vector4> values)
        {
            var def = (SyntheticPassDef)pass;
            var vMatch = MatchVariants(def.VertexVariants, static v => v.Keywords, enabledKeywords, pass, ShaderPreviewProgramKind.Vertex)[0];
            var pMatch = MatchVariants(def.PixelVariants, static p => p.Keywords, enabledKeywords, pass, ShaderPreviewProgramKind.Pixel)[0];
            var merged = vMatch.Keywords.Concat(pMatch.Keywords).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return new LegacyShaderPreviewPass(Name, def.Name, def.Mode, merged, def.State, vMatch.Stage, pMatch.Stage);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint BlobGetBufferPointerDelegate(nint blob);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nuint BlobGetBufferSizeDelegate(nint blob);

    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.Winapi)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3DCompile(
        byte[] pSrcData,
        nuint srcDataSize,
        [MarshalAs(UnmanagedType.LPStr)] string? pSourceName,
        nint pDefines,
        nint pInclude,
        [MarshalAs(UnmanagedType.LPStr)] string pEntrypoint,
        [MarshalAs(UnmanagedType.LPStr)] string pTarget,
        uint flags1,
        uint flags2,
        out nint ppCode,
        out nint ppErrorMsgs);

    private static byte[] CompileHlsl(string source, string entryPoint, string target)
    {
        byte[] srcBytes = Encoding.UTF8.GetBytes(source);
        nint codeBlob = 0;
        nint errBlob = 0;
        try
        {
            int hr = D3DCompile(srcBytes, (nuint)srcBytes.Length, "preview_memory_less_tests.hlsl", 0, 0, entryPoint, target, 1u << 15, 0, out codeBlob, out errBlob);
            if (hr < 0 || codeBlob == 0)
            {
                string err = errBlob != 0 ? Encoding.UTF8.GetString(ReadBlobBytes(errBlob)) : $"HRESULT 0x{hr:X8}";
                throw new InvalidOperationException($"HLSL compile failed ({target}/{entryPoint}): {err}");
            }
            return ReadBlobBytes(codeBlob);
        }
        finally
        {
            if (errBlob != 0) Marshal.Release(errBlob);
            if (codeBlob != 0) Marshal.Release(codeBlob);
        }
    }

    private static byte[] ReadBlobBytes(nint blob)
    {
        nint vtbl = Marshal.ReadIntPtr(blob);
        var getPtr = Marshal.GetDelegateForFunctionPointer<BlobGetBufferPointerDelegate>(Marshal.ReadIntPtr(vtbl, 3 * nint.Size));
        var getSize = Marshal.GetDelegateForFunctionPointer<BlobGetBufferSizeDelegate>(Marshal.ReadIntPtr(vtbl, 4 * nint.Size));
        nint data = getPtr(blob);
        int len = checked((int)getSize(blob));
        var result = new byte[len];
        Marshal.Copy(data, result, 0, len);
        return result;
    }
}
