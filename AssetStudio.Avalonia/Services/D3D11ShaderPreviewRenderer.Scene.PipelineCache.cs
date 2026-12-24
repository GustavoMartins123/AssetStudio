#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private readonly record struct SceneGpuPass(
            GpuGraphicsPipelineHandle Pipeline,
            PreviewVertexAttribute[] VertexAttributes,
            ShaderPreviewParameter? UnusedVertexParameter,
            (int Slot, int Stride)[] VertexStructuredDecls,
            (int Slot, int Stride)[] FragmentStructuredDecls,
            (int Slot, int Stride)[] GeometryStructuredDecls,
            (int Slot, int Stride)[] HullStructuredDecls,
            (int Slot, int Stride)[] DomainStructuredDecls,
            PreviewTextureFormat[]? ColorTargetFormats = null,
            bool CanUseSplitDepth20 = false,
            PreviewVertexLayoutKind DefaultVertexLayout = PreviewVertexLayoutKind.Monolithic240,
            int PipelineSortId = 0);

        private readonly record struct BytecodeDigest(int Length, ulong H0, ulong H1, ulong H2, ulong H3)
        {
            public static BytecodeDigest Compute(byte[]? bytecode)
            {
                if (bytecode == null || bytecode.Length == 0)
                {
                    return default;
                }

                Span<byte> digest = stackalloc byte[32];
                SHA256.TryHashData(bytecode, digest, out _);
                return new BytecodeDigest(
                    bytecode.Length,
                    BinaryPrimitives.ReadUInt64LittleEndian(digest[0..8]),
                    BinaryPrimitives.ReadUInt64LittleEndian(digest[8..16]),
                    BinaryPrimitives.ReadUInt64LittleEndian(digest[16..24]),
                    BinaryPrimitives.ReadUInt64LittleEndian(digest[24..32]));
            }
        }

        private sealed class BytecodeDigestBox(BytecodeDigest value)
        {
            public readonly BytecodeDigest Value = value;
        }

        private readonly ConditionalWeakTable<byte[], BytecodeDigestBox> _bytecodeDigestCache = new();

        private BytecodeDigest GetBytecodeDigest(byte[]? bytecode)
        {
            if (bytecode == null || bytecode.Length == 0)
            {
                return default;
            }
            if (_bytecodeDigestCache.TryGetValue(bytecode, out var cached))
            {
                return cached.Value;
            }
            var computed = BytecodeDigest.Compute(bytecode);
            _bytecodeDigestCache.AddOrUpdate(bytecode, new BytecodeDigestBox(computed));
            return computed;
        }

        private static bool FormatArraysEqual(PreviewTextureFormat[]? a, PreviewTextureFormat[]? b)
        {
            if (ReferenceEquals(a, b))
            {
                return true;
            }
            if (a == null || b == null || a.Length != b.Length)
            {
                return false;
            }
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i])
                {
                    return false;
                }
            }
            return true;
        }

        private readonly record struct PipelineCacheKey(
            ShaderPreviewState State,
            BytecodeDigest Vertex,
            BytecodeDigest Fragment,
            BytecodeDigest Geometry,
            BytecodeDigest Hull,
            BytecodeDigest Domain,
            bool DepthOnly,
            bool FrontCounterClockwise,
            PreviewTextureFormat[]? ColorTargetFormats,
            SharedTextureSlots? SharedFragmentTextures,
            PreviewVertexLayoutKind VertexLayout = PreviewVertexLayoutKind.Monolithic240)
        {
            public bool Equals(PipelineCacheKey other) =>
                State == other.State
                && Vertex == other.Vertex
                && Fragment == other.Fragment
                && Geometry == other.Geometry
                && Hull == other.Hull
                && Domain == other.Domain
                && DepthOnly == other.DepthOnly
                && FrontCounterClockwise == other.FrontCounterClockwise
                && FormatArraysEqual(ColorTargetFormats, other.ColorTargetFormats)
                && Equals(SharedFragmentTextures, other.SharedFragmentTextures)
                && VertexLayout == other.VertexLayout;

            public override int GetHashCode()
            {
                var hash = new HashCode();
                hash.Add(State);
                hash.Add(Vertex);
                hash.Add(Fragment);
                hash.Add(Geometry);
                hash.Add(Hull);
                hash.Add(Domain);
                hash.Add(DepthOnly);
                hash.Add(FrontCounterClockwise);
                if (ColorTargetFormats != null)
                {
                    hash.Add(ColorTargetFormats.Length);
                    for (int i = 0; i < ColorTargetFormats.Length; i++)
                    {
                        hash.Add(ColorTargetFormats[i]);
                    }
                }
                else
                {
                    hash.Add(-1);
                }
                hash.Add(SharedFragmentTextures);
                hash.Add(VertexLayout);
                return hash.ToHashCode();
            }
        }

        private GpuGraphicsPipelineHandle GetOpaquePipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout = PreviewVertexLayoutKind.Monolithic240)
        {
            if (frontCounterClockwise && vertexLayout == gpu.DefaultVertexLayout && gpu.Pipeline.IsValid)
            {
                return gpu.Pipeline;
            }

            var key = (pass, frontCounterClockwise, vertexLayout);
            if (_opaquePipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var pipeline = GetOrCreateGraphicsPipeline(pass.Vertex, pass.Fragment, pass.State, gpu.VertexAttributes,
                depthOnly: false, frontCounterClockwise: frontCounterClockwise,
                geometry: pass.Geometry, hull: pass.Hull, domain: pass.Domain,
                targetFormats: gpu.ColorTargetFormats,
                vertexLayout: vertexLayout);
            _opaquePipelines.Add(key, pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetSinglePassHdrpGBufferPipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout)
        {
            var key = (pass, frontCounterClockwise, vertexLayout);
            if (_singlePassHdrpGBufferPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var singlePassState = pass.State with
            {
                ZTest = ShaderPreviewDepth.LEqual,
                ZWrite = true
            };
            var pipeline = GetOrCreateGraphicsPipeline(pass.Vertex, pass.Fragment, singlePassState, gpu.VertexAttributes,
                depthOnly: false, frontCounterClockwise: frontCounterClockwise,
                geometry: pass.Geometry, hull: pass.Hull, domain: pass.Domain,
                targetFormats: gpu.ColorTargetFormats,
                vertexLayout: vertexLayout);
            _singlePassHdrpGBufferPipelines.Add(key, pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetTransparentPipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout = PreviewVertexLayoutKind.Monolithic240)
        {
            var key = (pass, frontCounterClockwise, vertexLayout);
            if (_transparentPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var adjusted = AdjustTransparentOverlayBlend(pass.State);
            var pipeline = frontCounterClockwise && vertexLayout == gpu.DefaultVertexLayout && adjusted == pass.State && gpu.Pipeline.IsValid
                ? gpu.Pipeline
                : GetOrCreateGraphicsPipeline(pass.Vertex, pass.Fragment, adjusted, gpu.VertexAttributes,
                    depthOnly: false, frontCounterClockwise: frontCounterClockwise,
                    geometry: pass.Geometry, hull: pass.Hull, domain: pass.Domain,
                    targetFormats: gpu.ColorTargetFormats,
                    vertexLayout: vertexLayout);
            _transparentPipelines.Add(key, pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetForwardAddPipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout = PreviewVertexLayoutKind.Monolithic240)
        {
            var key = (pass, frontCounterClockwise, vertexLayout);
            if (_forwardAddPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var state = pass.State with
            {
                ZWrite = false,
                ZTest = ShaderPreviewDepth.LEqual,
                Blend = true,
                Source = HasColorBlending(pass.State) ? pass.State.Source : ShaderPreviewBlend.One,
                Destination = HasColorBlending(pass.State) ? pass.State.Destination : ShaderPreviewBlend.One,
                Operation = ShaderPreviewBlendOp.Add
            };
            var pipeline = GetOrCreateGraphicsPipeline(pass.Vertex, pass.Fragment, state, gpu.VertexAttributes,
                depthOnly: false, frontCounterClockwise: frontCounterClockwise,
                geometry: pass.Geometry, hull: pass.Hull, domain: pass.Domain,
                vertexLayout: vertexLayout);
            _forwardAddPipelines.Add(key, pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetDepthOnlyPipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout = PreviewVertexLayoutKind.Monolithic240)
        {
            var key = (pass, frontCounterClockwise, vertexLayout);
            if (_depthOnlyPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var depthState = new ShaderPreviewState
            {
                Cull = pass.State.Cull,
                ZWrite = true,
                ZTest = ShaderPreviewDepth.LEqual,
                ZClip = pass.State.ZClip,
                OffsetFactor = pass.State.OffsetFactor,
                OffsetUnits = pass.State.OffsetUnits
            };
            var pipeline = GetOrCreateGraphicsPipeline(pass.Vertex, fragment: null, depthState, gpu.VertexAttributes,
                depthOnly: true, frontCounterClockwise: frontCounterClockwise,
                geometry: pass.Geometry, hull: pass.Hull, domain: pass.Domain,
                vertexLayout: vertexLayout);
            _depthOnlyPipelines.Add(key, pipeline);
            return pipeline;
        }

        private SceneGpuPass GetPass(LegacyShaderPreviewPass pass, PreviewTextureFormat[]? targetFormats = null)
        {
            var defaultLayout = UsesSplitVertexStreams
                ? PreviewVertexLayoutKind.SplitCompact64
                : PreviewVertexLayoutKind.Monolithic240;
            if (_passes.TryGetValue(pass, out var gpu) && FormatArraysEqual(gpu.ColorTargetFormats, targetFormats) && gpu.Pipeline.IsValid && gpu.DefaultVertexLayout == defaultLayout)
            {
                return gpu;
            }

            var attributes = ShaderPreviewRenderer.ExtractVertexAttributes(pass.Vertex.Bytecode, usesSecondaryUv: true, uiElements: false);
            var pipeline = GetOrCreateGraphicsPipeline(
                pass.Vertex,
                pass.Fragment,
                pass.State,
                attributes,
                depthOnly: false,
                frontCounterClockwise: true,
                geometry: pass.Geometry,
                hull: pass.Hull,
                domain: pass.Domain,
                targetFormats: targetFormats,
                vertexLayout: defaultLayout);
            if (!_pipelineSortIds.TryGetValue(pipeline.Id, out int sortId))
            {
                sortId = _nextPipelineSortId++;
                _pipelineSortIds.Add(pipeline.Id, sortId);
            }
            var vertexDecls = SceneStructuredBufferReflection.ExtractStructuredBufferStrides(pass.Vertex.Bytecode);
            var fragmentDecls = SceneStructuredBufferReflection.ExtractStructuredBufferStrides(pass.Fragment.Bytecode);
            var geometryDecls = pass.Geometry != null ? SceneStructuredBufferReflection.ExtractStructuredBufferStrides(pass.Geometry.Bytecode) : [];
            var hullDecls = pass.Hull != null ? SceneStructuredBufferReflection.ExtractStructuredBufferStrides(pass.Hull.Bytecode) : [];
            var domainDecls = pass.Domain != null ? SceneStructuredBufferReflection.ExtractStructuredBufferStrides(pass.Domain.Bytecode) : [];
            gpu = new SceneGpuPass(
                pipeline,
                attributes,
                ShaderPreviewRenderer.FindUnusedVertexTransform(pass),
                vertexDecls,
                fragmentDecls,
                geometryDecls,
                hullDecls,
                domainDecls,
                targetFormats,
                CanUseSplitDepth20: ShaderPreviewRenderer.CanUseSplitDepth20(attributes),
                DefaultVertexLayout: defaultLayout,
                PipelineSortId: sortId);
            _passes[pass] = gpu;
            return gpu;
        }

        private SceneGpuPass GetDepthPassMeta(LegacyShaderPreviewPass pass)
        {
            if (_passes.TryGetValue(pass, out var gpu))
            {
                return gpu;
            }

            var attributes = ShaderPreviewRenderer.ExtractVertexAttributes(pass.Vertex.Bytecode, usesSecondaryUv: true, uiElements: false);
            var vertexDecls = SceneStructuredBufferReflection.ExtractStructuredBufferStrides(pass.Vertex.Bytecode);
            var fragmentDecls = SceneStructuredBufferReflection.ExtractStructuredBufferStrides(pass.Fragment.Bytecode);
            var geometryDecls = pass.Geometry != null ? SceneStructuredBufferReflection.ExtractStructuredBufferStrides(pass.Geometry.Bytecode) : [];
            var hullDecls = pass.Hull != null ? SceneStructuredBufferReflection.ExtractStructuredBufferStrides(pass.Hull.Bytecode) : [];
            var domainDecls = pass.Domain != null ? SceneStructuredBufferReflection.ExtractStructuredBufferStrides(pass.Domain.Bytecode) : [];
            gpu = new SceneGpuPass(
                default,
                attributes,
                ShaderPreviewRenderer.FindUnusedVertexTransform(pass),
                vertexDecls,
                fragmentDecls,
                geometryDecls,
                hullDecls,
                domainDecls,
                CanUseSplitDepth20: ShaderPreviewRenderer.CanUseSplitDepth20(attributes));
            _passes.Add(pass, gpu);
            return gpu;
        }

        private GpuGraphicsPipelineHandle GetOrCreateGraphicsPipeline(
            ShaderPreviewStage vertex,
            ShaderPreviewStage? fragment,
            ShaderPreviewState state,
            PreviewVertexAttribute[] attributes,
            bool depthOnly,
            bool frontCounterClockwise = true,
            bool keepFragmentForDepthOnly = false,
            ShaderPreviewStage? geometry = null,
            ShaderPreviewStage? hull = null,
            ShaderPreviewStage? domain = null,
            PreviewTextureFormat[]? targetFormats = null,
            PreviewVertexLayoutKind vertexLayout = PreviewVertexLayoutKind.Monolithic240)
        {
            var reversedState = AdaptStateForReversedZ(state);
            bool includeFragment = !depthOnly || (keepFragmentForDepthOnly && fragment != null);
            var key = new PipelineCacheKey(
                reversedState,
                GetBytecodeDigest(vertex.Bytecode),
                includeFragment ? GetBytecodeDigest(fragment?.Bytecode) : default,
                GetBytecodeDigest(geometry?.Bytecode),
                GetBytecodeDigest(hull?.Bytecode),
                GetBytecodeDigest(domain?.Bytecode),
                depthOnly,
                frontCounterClockwise,
                targetFormats,
                includeFragment ? fragment?.SharedTextures : null,
                vertexLayout);
            if (_pipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var pipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: vertex,
                Fragment: includeFragment ? fragment : null,
                State: reversedState,
                VertexAttributes: attributes,
                VertexStride: ShaderPreviewRenderer.VertexStride,
                Geometry: geometry,
                Hull: hull,
                Domain: domain,
                DepthOnly: depthOnly,
                ColorTargetCount: depthOnly ? 0 : targetFormats?.Length ?? 1,
                ColorTargetFormats: targetFormats,
                ColorTargetBlends: depthOnly ? null : state.ColorTargetBlends,
                FrontCounterClockwise: frontCounterClockwise,
                VertexLayout: vertexLayout));
            _pipelines.Add(key, pipeline);
            return pipeline;
        }
    }
}
