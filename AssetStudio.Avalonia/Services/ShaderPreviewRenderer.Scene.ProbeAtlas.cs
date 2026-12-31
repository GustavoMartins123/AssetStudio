#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private const int MipsPerAtlasProbe = 7;
        internal const int MaxProbeAtlasDimension = 4096;
        private const int MaxHardwareProbeAtlasDimension = 16384;

        internal static (int Width, int Height, int EffectiveMaxFaceSize, (int X, int Y)[] Locations, List<(int Probe, int Mip, int Size)> Tiles)
            ComputeProbeAtlasLayout(IReadOnlyList<(int FaceSize, int MipCount)> probes, int maxDimension = MaxProbeAtlasDimension)
        {
            int cap = Math.Clamp(maxDimension, 16, MaxHardwareProbeAtlasDimension);
            int maxFaceCap = Math.Max(1, cap / 4);
            var tiles = new List<(int Probe, int Mip, int Size)>(probes.Count * MipsPerAtlasProbe);

            while (true)
            {
                tiles.Clear();
                long area = 0;
                int maxTile = 2;
                for (int i = 0; i < probes.Count; i++)
                {
                    int mips = Math.Clamp(probes[i].MipCount, 1, MipsPerAtlasProbe);
                    int clampedFaceSize = Math.Clamp(probes[i].FaceSize, 1, maxFaceCap);
                    for (int mip = 0; mip < mips; mip++)
                    {
                        int side = Math.Max(2, (2 * clampedFaceSize) >> mip);
                        tiles.Add((i, mip, side));
                        area += (long)side * side;
                        if (side > maxTile)
                        {
                            maxTile = side;
                        }
                    }
                }

                // Pack largest squares first. A shader samples each rectangle at LOD 0 and
                // interpolates between the two roughness levels itself.
                tiles.Sort(static (a, b) => b.Size.CompareTo(a.Size));
                uint rawWidth = (uint)Math.Max(maxTile, Math.Ceiling(Math.Sqrt(area)));
                int width = (int)Math.Min((uint)cap, BitOperations.RoundUpToPowerOf2(Math.Max(2u, rawWidth)));
                int x = 0, y = 0, rowHeight = 0;
                var locations = new (int X, int Y)[tiles.Count];
                for (int i = 0; i < tiles.Count; i++)
                {
                    int size = tiles[i].Size;
                    if (x + size > width)
                    {
                        x = 0;
                        y += rowHeight;
                        rowHeight = 0;
                    }
                    locations[i] = (x, y);
                    x += size;
                    rowHeight = Math.Max(rowHeight, size);
                }

                int height = Math.Max(2, y + rowHeight);
                if ((width <= cap && height <= cap) || maxFaceCap <= 1)
                {
                    return (width, height, maxFaceCap, locations, tiles);
                }

                maxFaceCap = Math.Max(1, maxFaceCap >> 1);
            }
        }

        private sealed class ProbeAtlas(int count)
        {
            public ShaderPreviewRenderer.GpuTexture Texture;
            public NumericsVector4[] BoxMin { get; } = new NumericsVector4[count];
            public NumericsVector4[] BoxMax { get; } = new NumericsVector4[count];
            public NumericsVector4[] Position { get; } = new NumericsVector4[count];
            public NumericsVector4[] Rotation { get; } = new NumericsVector4[count];
            public NumericsVector4[] ScaleOffsets { get; } = new NumericsVector4[count * MipsPerAtlasProbe];
            public Pipelines.ForwardPlusProbeBounds[] ClusterBounds { get; } = new Pipelines.ForwardPlusProbeBounds[count];
            public long EstimatedBytes { get; set; }
        }

        private ProbeAtlas? _probeAtlas;
        private GpuGraphicsPipelineHandle _probeAtlasPipeline;
        private GpuBufferHandle _probeBlitConstants;
        private GpuSamplerHandle _probeAtlasSampler;

        internal bool HasBakedProbeAtlas => _probeAtlas != null && _probeAtlas.Texture.Image.IsValid;
        internal int BakedProbeAtlasCount => _probeAtlas?.Position.Length ?? 0;

        private ProbeAtlas? GetProbeAtlas(CancellationToken token)
        {
            if (_probeAtlas != null)
            {
                return _probeAtlas;
            }

            if (_reflectionProbes.Count == 0)
            {
                return null;
            }

            // The cluster iterator gives earlier intersecting probes priority when blending.
            // Match Unity ForwardLights.cs: importance descending, then box volume ascending (smaller inner probe wins).
            var probes = _reflectionProbes
                .OrderByDescending(static p => p.Importance)
                .ThenBy(static p =>
                {
                    var size = p.BoxMaxUnity - p.BoxMinUnity;
                    return MathF.Abs(size.X * size.Y * size.Z);
                })
                .ToArray();
            var atlas = new ProbeAtlas(probes.Length);
            var probeSizes = new (int FaceSize, int MipCount)[probes.Length];
            for (int i = 0; i < probes.Length; i++)
            {
                var probe = probes[i];
                int mips = Math.Clamp(probe.MipCount, 1, MipsPerAtlasProbe);
                int faceSize = Math.Max(1, probe.FaceSize);
                float safeBlendDistance = float.IsFinite(probe.BlendDistance)
                    ? MathF.Max(probe.BlendDistance, 1e-4f)
                    : 1e-4f;
                probeSizes[i] = (faceSize, mips);
                atlas.BoxMin[i] = new NumericsVector4(probe.BoxMinUnity, probe.Importance);
                atlas.BoxMax[i] = new NumericsVector4(probe.BoxMaxUnity, safeBlendDistance);
                atlas.Position[i] = new NumericsVector4(probe.WorldPositionUnity, probe.BoxProjection ? mips : -mips);
                atlas.Rotation[i] = probe.Rotation;
                var pad = new System.Numerics.Vector3(safeBlendDistance);
                atlas.ClusterBounds[i] = new Pipelines.ForwardPlusProbeBounds(probe.BoxMinUnity - pad, probe.BoxMaxUnity + pad);
            }

            int atlasCap = MaxProbeAtlasDimension;
            var (width, height, _, locations, tiles) = ComputeProbeAtlasLayout(probeSizes, atlasCap);
            while ((width <= 0 || height <= 0 || width > atlasCap || height > atlasCap) && atlasCap < MaxHardwareProbeAtlasDimension)
            {
                atlasCap = Math.Min(MaxHardwareProbeAtlasDimension, atlasCap * 2);
                (width, height, _, locations, tiles) = ComputeProbeAtlasLayout(probeSizes, atlasCap);
            }
            if (width <= 0 || height <= 0 || width > atlasCap || height > atlasCap)
            {
                return null;
            }

            if (!_probeAtlasPipeline.IsValid)
            {
                _probeAtlasPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                    SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.ReflectionProbeAtlasPs),
                    new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = false },
                    SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    0));
            }
            if (!_probeAtlasSampler.IsValid)
            {
                _probeAtlasSampler = _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1));
            }
            if (!_probeBlitConstants.IsValid)
            {
                _probeBlitConstants = _device.CreateBuffer<NumericsVector4>([default, default], PreviewBufferKind.Constant, mutable: true);
                _device.TagBufferCategory(_probeBlitConstants, GpuMemoryCategory.ConstantBuffers);
            }

            GpuTextureHandle image;
            try
            {
                image = _device.CreateTexture(new PreviewTextureDesc(
                    width,
                    height,
                    PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                _device.TagTextureCategory(image, GpuMemoryCategory.ReflectionResources);
            }
            catch (Exception ex) when (ex is not COMException && SceneRenderFailure.FindDeviceError(ex) == null)
            {
                Logger.Warning($"ProbeAtlas allocation ({width}x{height}) on {_device.BackendKind} skipped: {ex.Message}");
                return null;
            }
            try
            {
                _device.ClearBindings();
                _device.ClearColor(image, NumericsVector4.Zero);
                for (int i = 0; i < tiles.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var (probeIndex, mip, side) = tiles[i];
                    var probe = probes[probeIndex];
                    int probeMips = Math.Clamp(probe.MipCount, 1, MipsPerAtlasProbe);
                    var (left, top) = locations[i];
                    var scaleOffset = new NumericsVector4(
                        (side - 1f) / width,
                        (side - 1f) / height,
                        (left + 0.5f) / width,
                        (top + 0.5f) / height);
                    int index = probeIndex * MipsPerAtlasProbe + mip;
                    atlas.ScaleOffsets[index] = scaleOffset;
                    if (mip == probeMips - 1)
                    {
                        Array.Fill(atlas.ScaleOffsets, scaleOffset, index, MipsPerAtlasProbe - mip);
                    }

                    _device.UpdateBuffer<NumericsVector4>(_probeBlitConstants, [probe.HdrLinear, new NumericsVector4(mip, side, 0f, 0f)]);
                    _device.SetRenderPass(new PreviewRenderPassDesc(image, default, _probeAtlasPipeline, left, top, side, side));
                    _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, _probeBlitConstants);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ReflectionProbeAtlasSourceSlot, probe.Cubemap.Image);
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ReflectionProbeAtlasSamplerSlot, _probeAtlasSampler);
                    _device.DrawVertices(3);
                }
                _device.ClearBindings();
                atlas.Texture = new ShaderPreviewRenderer.GpuTexture(image, _probeAtlasSampler);
                atlas.EstimatedBytes = PreviewMemoryMetrics.EstimateTextureBytes(new PreviewTextureDesc(
                    width,
                    height,
                    PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                _probeAtlas = atlas;
                return atlas;
            }
            catch
            {
                _device.ClearBindings();
                ReleaseTexture(image);
                throw;
            }
        }

        private void InvalidateProbeAtlas()
        {
            if (_probeAtlas != null)
            {
                ReleaseTexture(_probeAtlas.Texture.Image);
                _probeAtlas = null;
            }
        }
    }
}
