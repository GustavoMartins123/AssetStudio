#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private const int MipsPerAtlasProbe = 7;

        private sealed class ProbeAtlas(int count)
        {
            public ShaderPreviewRenderer.GpuTexture Texture;
            public NumericsVector4[] BoxMin { get; } = new NumericsVector4[count];
            public NumericsVector4[] BoxMax { get; } = new NumericsVector4[count];
            public NumericsVector4[] Position { get; } = new NumericsVector4[count];
            public NumericsVector4[] Rotation { get; } = new NumericsVector4[count];
            public NumericsVector4[] ScaleOffsets { get; } = new NumericsVector4[count * MipsPerAtlasProbe];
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
            var probes = _reflectionProbes
                .OrderByDescending(static p => p.Importance)
                .ThenBy(static p => (p.BoxMaxUnity - p.BoxMinUnity).LengthSquared())
                .Take(64)
                .ToArray();
            var atlas = new ProbeAtlas(probes.Length);
            var tiles = new List<(int Probe, int Mip, int Size)>(probes.Length * MipsPerAtlasProbe);
            long area = 0;
            for (int i = 0; i < probes.Length; i++)
            {
                var probe = probes[i];
                int mips = Math.Clamp(probe.MipCount, 1, MipsPerAtlasProbe);
                int faceSize = Math.Max(1, probe.FaceSize);
                atlas.BoxMin[i] = new NumericsVector4(probe.BoxMinUnity, probe.Importance);
                atlas.BoxMax[i] = new NumericsVector4(probe.BoxMaxUnity, probe.BlendDistance);
                atlas.Position[i] = new NumericsVector4(probe.WorldPositionUnity, probe.BoxProjection ? mips : -mips);
                atlas.Rotation[i] = probe.Rotation;
                for (int mip = 0; mip < mips; mip++)
                {
                    int side = Math.Max(2, (2 * faceSize) >> mip);
                    tiles.Add((i, mip, side));
                    area += (long)side * side;
                }
            }

            // Pack largest squares first. A shader samples each rectangle at LOD 0 and
            // interpolates between the two roughness levels itself.
            tiles.Sort(static (a, b) => b.Size.CompareTo(a.Size));
            int width = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(2, Math.Ceiling(Math.Sqrt(area))));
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
            }

            var image = _device.CreateTexture(new PreviewTextureDesc(
                width,
                height,
                PreviewTextureFormat.Rgba16Float,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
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
