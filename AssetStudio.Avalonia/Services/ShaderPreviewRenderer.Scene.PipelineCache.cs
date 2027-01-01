#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Vulkan;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private readonly Dictionary<GpuGraphicsPipelineHandle, ShaderExecutionRecord> _pipelineRoutes = new();
        private readonly record struct CachedScenePipelineFailure(Type ExceptionType, string Message, int HResult);
        private readonly Dictionary<(PipelineCacheKey Key, long Revision), CachedScenePipelineFailure> _pipelineFailureCache = new();
        private long _pipelineFailureCacheRevision;
        internal long PipelineFailureCacheHits { get; private set; }
        internal long PipelineFailureCacheStores { get; private set; }
        internal long D3D12AsyncPsoWarmupScheduled { get; private set; }

        internal void InvalidatePipelineFailureCache()
        {
            _pipelineFailureCacheRevision++;
            _pipelineFailureCache.Clear();
        }

        private static bool IsDeterministicScenePipelineFailure(Exception ex)
        {
            if (ex is OutOfMemoryException or OperationCanceledException or ObjectDisposedException or GpuMemoryAllocationException)
                return false;
            if (ex is InvalidDataException or NotSupportedException)
                return true;
            if (ex is COMException com)
            {
                uint code = unchecked((uint)com.HResult);
                if (code is 0x8007000Eu or 0x887A0005u or 0x887A0006u or 0x887A0007u or 0x887A0020u)
                    return false;
                return code is 0x80070057u or 0x887A0001u or 0x80004001u or 0x80004005u;
            }
            return false;
        }

        private static Exception ReconstructScenePipelineFailure(in CachedScenePipelineFailure cached)
        {
            if (cached.ExceptionType == typeof(InvalidDataException))
                return new InvalidDataException(cached.Message);
            if (cached.ExceptionType == typeof(NotSupportedException))
                return new NotSupportedException(cached.Message);
            if (cached.ExceptionType == typeof(COMException))
                return new COMException(cached.Message, cached.HResult);
            return new InvalidOperationException(cached.Message);
        }

        private void ScheduleD3D12AsyncPsoWarmup(D3D12PreviewDevice d3d12, GpuGraphicsPipelineHandle pipeline, in PreviewGraphicsPipelineDesc desc)
        {
            if (_disposed || !pipeline.IsValid) return;
            var topology = desc.Hull != null && desc.Domain != null
                ? PreviewPrimitiveTopology.TrianglePatchList
                : PreviewPrimitiveTopology.TriangleList;
            bool includeStencil = _frameTargets.HasStencil || desc.State.Stencil != null;
            int samples = desc.Multisampled ? Math.Max(1, _device.Capabilities.MaxMsaaSamples) : 1;

            D3D12PreviewDevice.AttachmentKey targetKey;
            if (desc.DepthOnly)
            {
                targetKey = D3D12PreviewDevice.MakeAttachmentKey(
                    colorFormat: null,
                    depthFormat: PreviewTextureFormat.Depth32Float,
                    sampleCount: samples,
                    topology: topology,
                    includeStencil: includeStencil);
            }
            else if (desc.ColorTargetFormats is { Count: > 0 } explicitFormats)
            {
                targetKey = D3D12PreviewDevice.MakeAttachmentKey(
                    colorFormats: explicitFormats,
                    depthFormat: PreviewTextureFormat.Depth32Float,
                    sampleCount: samples,
                    topology: topology,
                    includeStencil: includeStencil);
            }
            else
            {
                var defaultColorFormat = _frameTargets.ColorFormat;
                targetKey = D3D12PreviewDevice.MakeAttachmentKey(
                    colorFormat: defaultColorFormat,
                    depthFormat: PreviewTextureFormat.Depth32Float,
                    sampleCount: samples,
                    topology: topology,
                    includeStencil: includeStencil);
            }

            try
            {
                var warmupTask = d3d12.PrepareGraphicsPipelineAsync(pipeline, targetKey);
                D3D12AsyncPsoWarmupScheduled++;
                if (!warmupTask.IsCompletedSuccessfully)
                {
                    _ = warmupTask.ContinueWith(
                        static t => _ = t.Exception,
                        CancellationToken.None,
                        System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted | System.Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously,
                        System.Threading.Tasks.TaskScheduler.Default);
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or NotSupportedException or COMException)
            {
                // Best-effort warm-up: draw-time resolution will report any fatal or deterministic error cleanly.
            }
        }

        internal ShaderExecutionRecord? GetMaterialRoute(int key)
        {
            if (!TryGetMaterial(key, out var material) || material.Passes.Length == 0) return null;
            return _pipelineRoutes.GetValueOrDefault(material.Passes[0].Gpu.Pipeline);
        }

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

        private sealed class ContentDigestBox(ShaderContentDigest value)
        {
            public readonly ShaderContentDigest Value = value;
        }

        private readonly ConditionalWeakTable<byte[], ContentDigestBox> _bytecodeDigestCache = new();
        private readonly ConditionalWeakTable<PreviewVertexAttribute[], ContentDigestBox> _vertexAttributesDigestCache = new();
        private readonly ConditionalWeakTable<ShaderPreviewStage, ContentDigestBox> _stageMetadataDigestCache = new();

        internal ShaderContentDigest GetShaderContentDigest(byte[]? bytecode)
        {
            if (bytecode == null || bytecode.Length == 0)
            {
                return ShaderContentDigest.Zero;
            }
            if (_bytecodeDigestCache.TryGetValue(bytecode, out var cached))
            {
                return cached.Value;
            }
            var computed = ShaderContentDigest.Compute(bytecode);
            _bytecodeDigestCache.AddOrUpdate(bytecode, new ContentDigestBox(computed));
            return computed;
        }

        private ShaderContentDigest GetVertexAttributesDigest(IReadOnlyList<PreviewVertexAttribute>? attributes)
        {
            if (attributes == null || attributes.Count == 0)
            {
                return ShaderContentDigest.Zero;
            }
            if (attributes is PreviewVertexAttribute[] array)
            {
                if (_vertexAttributesDigestCache.TryGetValue(array, out var cached))
                {
                    return cached.Value;
                }
                var computed = ComputeVertexAttributesDigest(attributes);
                _vertexAttributesDigestCache.AddOrUpdate(array, new ContentDigestBox(computed));
                return computed;
            }
            return ComputeVertexAttributesDigest(attributes);
        }

        private static ShaderContentDigest ComputeVertexAttributesDigest(IReadOnlyList<PreviewVertexAttribute> attributes)
        {
            using var builder = ShaderDigestBuilder.Create();
            builder.AppendInt32(attributes.Count);
            for (int i = 0; i < attributes.Count; i++)
            {
                var attr = attributes[i];
                builder.AppendUtf8(attr.SemanticName);
                builder.AppendInt32(attr.SemanticIndex);
                builder.AppendInt32(attr.ByteOffset);
                builder.AppendInt32(attr.ComponentCount);
                builder.AppendInt32((int)attr.Format);
                builder.AppendInt32(attr.InputSlot);
                builder.AppendInt32(attr.Location ?? -1);
                builder.AppendBool(attr.Signed);
                builder.AppendInt32(attr.InstanceStepRate);
            }
            return builder.Finish();
        }

        private static bool HasPipelineMetadata(ShaderPreviewStage? stage) =>
            stage != null && (stage.SpecializationConstants.Length > 0 ||
                stage.Textures.Length > 0 && PreviewSpirv.IsModule(stage.Bytecode));

        private ShaderContentDigest GetStageMetadataDigest(ShaderPreviewStage? stage)
        {
            if (stage == null || !HasPipelineMetadata(stage))
            {
                return ShaderContentDigest.Zero;
            }
            if (_stageMetadataDigestCache.TryGetValue(stage, out var cached))
            {
                return cached.Value;
            }
            var computed = ComputeStageMetadataDigest(stage);
            _stageMetadataDigestCache.AddOrUpdate(stage, new ContentDigestBox(computed));
            return computed;
        }

        internal static ShaderContentDigest ComputeStageMetadataDigest(ShaderPreviewStage stage)
        {
            var specs = stage.SpecializationConstants;
            using var builder = ShaderDigestBuilder.Create();
            builder.AppendInt32(specs.Length);
            for (int i = 0; i < specs.Length; i++)
            {
                builder.AppendUtf8(specs[i].Name);
                builder.AppendInt32(specs[i].Slot);
                builder.AppendUInt32(specs[i].EncodedData);
            }
            if (PreviewSpirv.IsModule(stage.Bytecode))
            {
                // Vulkan stores the sampler association in the compiled descriptor layout.
                // Texture contents and material names remain draw-time data.
                builder.AppendInt32(stage.Textures.Length);
                foreach (var binding in stage.Textures)
                {
                    builder.AppendInt32(binding.DescriptorSet);
                    builder.AppendInt32(binding.Slot);
                    builder.AppendInt32(binding.SamplerSlot);
                }
            }
            return builder.Finish();
        }

        private ShaderContentDigest ComputePipelineMetadataDigest(
            ShaderPreviewStage vertex,
            ShaderPreviewStage? fragment,
            ShaderPreviewStage? geometry,
            ShaderPreviewStage? hull,
            ShaderPreviewStage? domain,
            IReadOnlyList<PreviewSpecializationConstantOverride>? overrides)
        {
            bool hasMetadata = HasPipelineMetadata(vertex) || HasPipelineMetadata(fragment) ||
                HasPipelineMetadata(geometry) || HasPipelineMetadata(hull) || HasPipelineMetadata(domain);
            if (!hasMetadata && (overrides == null || overrides.Count == 0))
            {
                return ShaderContentDigest.Zero;
            }

            using var builder = ShaderDigestBuilder.Create();
            builder.AppendDigest(GetStageMetadataDigest(vertex));
            builder.AppendDigest(GetStageMetadataDigest(fragment));
            builder.AppendDigest(GetStageMetadataDigest(geometry));
            builder.AppendDigest(GetStageMetadataDigest(hull));
            builder.AppendDigest(GetStageMetadataDigest(domain));
            if (overrides != null && overrides.Count > 0)
            {
                builder.AppendInt32(overrides.Count);
                for (int i = 0; i < overrides.Count; i++)
                {
                    var ov = overrides[i];
                    builder.AppendUInt32(ov.ConstantId);
                    builder.AppendInt32((int)ov.Type);
                    builder.AppendUInt64(ov.RawBits);
                }
            }
            else
            {
                builder.AppendInt32(0);
            }
            return builder.Finish();
        }

        private readonly struct ColorTargetFormatsKey : IEquatable<ColorTargetFormatsKey>
        {
            internal static readonly ColorTargetFormatsKey Empty = new(null, -1);

            private readonly IReadOnlyList<PreviewTextureFormat>? _formats;
            private readonly int _hash;

            private ColorTargetFormatsKey(IReadOnlyList<PreviewTextureFormat>? formats, int hash)
            {
                _formats = formats;
                _hash = hash;
            }

            internal static ColorTargetFormatsKey From(IReadOnlyList<PreviewTextureFormat>? formats)
            {
                if (formats == null)
                {
                    return Empty;
                }
                var hash = new HashCode();
                hash.Add(formats.Count);
                for (int i = 0; i < formats.Count; i++)
                {
                    hash.Add(formats[i]);
                }
                return new ColorTargetFormatsKey(formats, hash.ToHashCode());
            }

            internal ColorTargetFormatsKey ToOwned()
            {
                if (_formats == null || _formats.Count == 0)
                {
                    return _formats == null ? Empty : new ColorTargetFormatsKey(Array.Empty<PreviewTextureFormat>(), _hash);
                }
                var copy = new PreviewTextureFormat[_formats.Count];
                for (int i = 0; i < copy.Length; i++)
                {
                    copy[i] = _formats[i];
                }
                return new ColorTargetFormatsKey(copy, _hash);
            }

            internal PreviewTextureFormat[]? ToArrayCopy()
            {
                if (_formats == null)
                {
                    return null;
                }
                if (_formats.Count == 0)
                {
                    return Array.Empty<PreviewTextureFormat>();
                }
                var copy = new PreviewTextureFormat[_formats.Count];
                for (int i = 0; i < copy.Length; i++)
                {
                    copy[i] = _formats[i];
                }
                return copy;
            }

            public bool Equals(ColorTargetFormatsKey other)
            {
                if (_hash != other._hash)
                {
                    return false;
                }
                if (ReferenceEquals(_formats, other._formats))
                {
                    return true;
                }
                if (_formats == null || other._formats == null || _formats.Count != other._formats.Count)
                {
                    return false;
                }
                for (int i = 0; i < _formats.Count; i++)
                {
                    if (_formats[i] != other._formats[i])
                    {
                        return false;
                    }
                }
                return true;
            }

            public override bool Equals(object? obj) => obj is ColorTargetFormatsKey other && Equals(other);
            public override int GetHashCode() => _hash;
        }

        private readonly record struct PassCacheKey(
            LegacyShaderPreviewPass Pass,
            ColorTargetFormatsKey ColorTargetFormats,
            PreviewVertexLayoutKind VertexLayout);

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
            ShaderContentDigest Vertex,
            ShaderContentDigest Fragment,
            ShaderContentDigest Geometry,
            ShaderContentDigest Hull,
            ShaderContentDigest Domain,
            string VertexEntryPoint,
            string FragmentEntryPoint,
            string GeometryEntryPoint,
            string HullEntryPoint,
            string DomainEntryPoint,
            ShaderContentDigest VertexAttributesDigest,
            int VertexStride,
            bool Multisampled,
            int OutputArraySize,
            ShaderContentDigest PipelineMetadataDigest,
            bool DepthOnly,
            bool FrontCounterClockwise,
            ColorTargetFormatsKey ColorTargetFormats,
            int ColorTargetCount,
            SharedTextureSlots? SharedFragmentTextures,
            PreviewVertexLayoutKind VertexLayout = PreviewVertexLayoutKind.Monolithic240)
        {
            internal PipelineCacheKey ToOwned() =>
                this with { ColorTargetFormats = ColorTargetFormats.ToOwned() };
        }

        private GpuBufferHandle GetOrCreateSharedStaticConstantBuffer(ReadOnlySpan<byte> staticData)
        {
            var key = (staticData.Length, ShaderContentDigest.Compute(staticData));
            if (_sharedStaticConstantBuffers.TryGetValue(key, out var existing))
            {
                return existing;
            }
            var created = _device.CreateBuffer<byte>(staticData, PreviewBufferKind.Constant, mutable: false);
            _sharedStaticConstantBuffers.Add(key, created);
            return created;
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

            var formatsKey = ColorTargetFormatsKey.From(gpu.ColorTargetFormats);
            var key = (pass, formatsKey, frontCounterClockwise, vertexLayout);
            if (_opaquePipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var pipeline = GetOrCreateGraphicsPipeline(pass.Vertex, pass.Fragment, pass.State, gpu.VertexAttributes,
                depthOnly: false, frontCounterClockwise: frontCounterClockwise,
                geometry: pass.Geometry, hull: pass.Hull, domain: pass.Domain,
                targetFormats: gpu.ColorTargetFormats,
                vertexLayout: vertexLayout);
            _opaquePipelines.Add((pass, formatsKey.ToOwned(), frontCounterClockwise, vertexLayout), pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetSinglePassHdrpGBufferPipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout)
        {
            var formatsKey = ColorTargetFormatsKey.From(gpu.ColorTargetFormats);
            var key = (pass, formatsKey, frontCounterClockwise, vertexLayout);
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
            _singlePassHdrpGBufferPipelines.Add((pass, formatsKey.ToOwned(), frontCounterClockwise, vertexLayout), pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetTransparentPipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout = PreviewVertexLayoutKind.Monolithic240)
        {
            var formatsKey = ColorTargetFormatsKey.From(gpu.ColorTargetFormats);
            var key = (pass, formatsKey, frontCounterClockwise, vertexLayout);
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
            _transparentPipelines.Add((pass, formatsKey.ToOwned(), frontCounterClockwise, vertexLayout), pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetForwardAddPipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout = PreviewVertexLayoutKind.Monolithic240,
            bool transparentAlphaAdd = false)
        {
            var key = (pass, ColorTargetFormatsKey.Empty, frontCounterClockwise, vertexLayout, transparentAlphaAdd);
            if (_forwardAddPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            bool keepColorBlend = HasColorBlending(pass.State);
            var desiredSrc = keepColorBlend
                ? pass.State.Source
                : (transparentAlphaAdd ? ShaderPreviewBlend.SrcAlpha : ShaderPreviewBlend.One);
            var desiredDst = keepColorBlend ? pass.State.Destination : ShaderPreviewBlend.One;
            var desiredOp = keepColorBlend ? pass.State.Operation : ShaderPreviewBlendOp.Add;
            var desiredZTest = pass.State.ZTest == ShaderPreviewDepth.Equal
                ? ShaderPreviewDepth.Equal
                : ShaderPreviewDepth.LEqual;

            var state = pass.State with
            {
                ZWrite = false,
                ZTest = desiredZTest,
                Blend = true,
                Source = desiredSrc,
                Destination = desiredDst,
                Operation = desiredOp,
                SourceAlpha = ShaderPreviewBlend.Zero,
                DestinationAlpha = ShaderPreviewBlend.One,
                AlphaOperation = ShaderPreviewBlendOp.Add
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
            var key = (pass, ColorTargetFormatsKey.Empty, frontCounterClockwise, vertexLayout);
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
                OffsetUnits = pass.State.OffsetUnits,
                Stencil = pass.State.Stencil,
                AlphaToMask = false
            };
            var pipeline = GetOrCreateGraphicsPipeline(
                pass.Vertex,
                fragment: null,
                depthState,
                gpu.VertexAttributes,
                depthOnly: true,
                frontCounterClockwise: frontCounterClockwise,
                keepFragmentForDepthOnly: false,
                geometry: pass.Geometry,
                hull: pass.Hull,
                domain: pass.Domain,
                vertexLayout: vertexLayout);
            _depthOnlyPipelines.Add(key, pipeline);
            return pipeline;
        }

        private SceneGpuPass GetPass(LegacyShaderPreviewPass pass, PreviewTextureFormat[]? targetFormats = null)
        {
            var defaultLayout = UsesSplitVertexStreams
                ? PreviewVertexLayoutKind.SplitCompact64
                : PreviewVertexLayoutKind.Monolithic240;
            var formatsKey = ColorTargetFormatsKey.From(targetFormats);
            var cacheKey = new PassCacheKey(pass, formatsKey, defaultLayout);
            if (_passes.TryGetValue(cacheKey, out var gpu) && gpu.Pipeline.IsValid)
            {
                return gpu;
            }

            var meta = _passes.TryGetValue(cacheKey, out var existingMeta)
                ? existingMeta
                : GetDepthPassMeta(pass);
            var ownedFormats = formatsKey.ToArrayCopy();
            var pipeline = GetOrCreateGraphicsPipeline(
                pass.Vertex,
                pass.Fragment,
                pass.State,
                meta.VertexAttributes,
                depthOnly: false,
                frontCounterClockwise: true,
                geometry: pass.Geometry,
                hull: pass.Hull,
                domain: pass.Domain,
                targetFormats: ownedFormats,
                vertexLayout: defaultLayout);
            if (!_pipelineSortIds.TryGetValue(pipeline.Id, out int sortId))
            {
                sortId = _nextPipelineSortId++;
                _pipelineSortIds.Add(pipeline.Id, sortId);
            }
            gpu = meta with
            {
                Pipeline = pipeline,
                ColorTargetFormats = ownedFormats,
                DefaultVertexLayout = defaultLayout,
                PipelineSortId = sortId
            };
            _passes[new PassCacheKey(pass, ColorTargetFormatsKey.From(ownedFormats), defaultLayout)] = gpu;
            return gpu;
        }

        private SceneGpuPass GetPassDeferred(LegacyShaderPreviewPass pass, PreviewTextureFormat[]? targetFormats = null)
        {
            var defaultLayout = UsesSplitVertexStreams
                ? PreviewVertexLayoutKind.SplitCompact64
                : PreviewVertexLayoutKind.Monolithic240;
            var formatsKey = ColorTargetFormatsKey.From(targetFormats);
            var cacheKey = new PassCacheKey(pass, formatsKey, defaultLayout);
            if (_passes.TryGetValue(cacheKey, out var gpu))
            {
                return gpu;
            }

            var meta = GetDepthPassMeta(pass);
            var ownedFormats = formatsKey.ToArrayCopy();
            gpu = meta with
            {
                Pipeline = default,
                ColorTargetFormats = ownedFormats,
                DefaultVertexLayout = defaultLayout,
                PipelineSortId = 0
            };
            _passes[new PassCacheKey(pass, ColorTargetFormatsKey.From(ownedFormats), defaultLayout)] = gpu;
            return gpu;
        }

        private SceneGpuPass GetDepthPassMeta(LegacyShaderPreviewPass pass)
        {
            if (_depthPassMeta.TryGetValue(pass, out var gpu))
            {
                return gpu;
            }

            PreviewSpirv.ValidatePass(pass);
            var attributes = ShaderPreviewRenderer.ExtractVertexAttributes(pass.Vertex, usesSecondaryUv: true, uiElements: false);
            var vertexDecls = SceneStructuredBufferReflection.ExtractStructuredBufferStrides(pass.Vertex, ShaderPreviewProgramKind.Vertex);
            var fragmentDecls = SceneStructuredBufferReflection.ExtractStructuredBufferStrides(pass.Fragment, ShaderPreviewProgramKind.Pixel);
            var geometryDecls = pass.Geometry != null ? SceneStructuredBufferReflection.ExtractStructuredBufferStrides(pass.Geometry, ShaderPreviewProgramKind.Geometry) : [];
            var hullDecls = pass.Hull != null ? SceneStructuredBufferReflection.ExtractStructuredBufferStrides(pass.Hull, ShaderPreviewProgramKind.Hull) : [];
            var domainDecls = pass.Domain != null ? SceneStructuredBufferReflection.ExtractStructuredBufferStrides(pass.Domain, ShaderPreviewProgramKind.Domain) : [];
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
            _depthPassMeta.Add(pass, gpu);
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
            var effectiveFragment = includeFragment ? fragment : null;
            var desc = new PreviewGraphicsPipelineDesc(
                Vertex: vertex,
                Fragment: effectiveFragment,
                State: reversedState,
                VertexAttributes: attributes,
                VertexStride: ShaderPreviewRenderer.VertexStride,
                Geometry: geometry,
                Hull: hull,
                Domain: domain,
                DepthOnly: depthOnly,
                ColorTargetCount: depthOnly ? 0 : targetFormats?.Length ?? 1,
                ColorTargetFormats: targetFormats,
                ColorTargetBlends: depthOnly ? null : reversedState.ColorTargetBlends,
                FrontCounterClockwise: frontCounterClockwise,
                VertexLayout: vertexLayout);
            return GetOrCreateGraphicsPipelineCore(desc, isDeviceLifetime: false);
        }

        private GpuGraphicsPipelineHandle GetOrCreateGraphicsPipelineCore(
            PreviewGraphicsPipelineDesc desc,
            bool isDeviceLifetime)
        {
            long start = Stopwatch.GetTimestamp();
            var effectiveFragment = desc.Fragment;
            var formatsKey = ColorTargetFormatsKey.From(desc.ColorTargetFormats);
            var effectiveBlends = desc.DepthOnly ? null : (desc.ColorTargetBlends ?? desc.State.ColorTargetBlends);
            var effectiveState = desc.DepthOnly
                ? desc.State
                : effectiveBlends != null && !ReferenceEquals(desc.State.ColorTargetBlends, effectiveBlends)
                    ? desc.State with { ColorTargetBlends = effectiveBlends }
                    : desc.State;
            var key = new PipelineCacheKey(
                effectiveState,
                GetShaderContentDigest(desc.Vertex.Bytecode),
                GetShaderContentDigest(effectiveFragment?.Bytecode),
                GetShaderContentDigest(desc.Geometry?.Bytecode),
                GetShaderContentDigest(desc.Hull?.Bytecode),
                GetShaderContentDigest(desc.Domain?.Bytecode),
                desc.Vertex.EntryPoint ?? string.Empty,
                effectiveFragment?.EntryPoint ?? string.Empty,
                desc.Geometry?.EntryPoint ?? string.Empty,
                desc.Hull?.EntryPoint ?? string.Empty,
                desc.Domain?.EntryPoint ?? string.Empty,
                GetVertexAttributesDigest(desc.VertexAttributes),
                desc.VertexStride,
                desc.Multisampled,
                desc.OutputArraySize,
                ComputePipelineMetadataDigest(
                    desc.Vertex,
                    effectiveFragment,
                    desc.Geometry,
                    desc.Hull,
                    desc.Domain,
                    desc.SpecializationConstants),
                desc.DepthOnly,
                desc.FrontCounterClockwise,
                formatsKey,
                desc.EffectiveColorTargetCount,
                effectiveFragment?.SharedTextures,
                desc.VertexLayout);
            if (_pipelines.TryGetValue(key, out var cached))
            {
                if (isDeviceLifetime && !_deviceLifetimePipelineKeys.Contains(key))
                {
                    _deviceLifetimePipelineKeys.Add(key.ToOwned());
                }
                ShaderArtifactShareHub.Default.Telemetry.RecordStage(
                    ShaderPipelineStage.PipelineCreation,
                    Stopwatch.GetTimestamp() - start,
                    cacheHit: true);
                return cached;
            }

            var failureLookupKey = (key, _pipelineFailureCacheRevision);
            if (_pipelineFailureCache.TryGetValue(failureLookupKey, out var cachedFailure))
            {
                PipelineFailureCacheHits++;
                throw ReconstructScenePipelineFailure(in cachedFailure);
            }

            if (!desc.DepthOnly && effectiveFragment != null && PreviewSpirv.IsModule(effectiveFragment.Bytecode))
            {
                var outputs = PreviewSpirv.Attachments(PreviewSpirv.Resolve(effectiveFragment, ShaderPreviewProgramKind.Pixel).Interface);
                outputs.Validate(Math.Min(desc.EffectiveColorTargetCount, _device.Capabilities.MaxColorAttachments));
            }
            var telemetry = ShaderArtifactShareHub.Default.Telemetry;
            telemetry.RecordUiThreadCheck();
            GpuGraphicsPipelineHandle pipeline;
            try
            {
                pipeline = _device.CreateGraphicsPipeline(desc);
            }
            catch (Exception ex) when (IsDeterministicScenePipelineFailure(ex))
            {
                var ownedFailureKey = (key.ToOwned(), _pipelineFailureCacheRevision);
                if (_pipelineFailureCache.TryAdd(ownedFailureKey, new CachedScenePipelineFailure(ex.GetType(), ex.Message, ex.HResult)))
                    PipelineFailureCacheStores++;
                throw;
            }
            var request = Shaders.Preparation.DevicePipelineRoute.Graphics(GraphicsRouting.Current, _device.BackendKind, desc);
            if (request.Route.Executions.Find(_device.BackendKind, request.Program, request.Stage) is { } program)
                _pipelineRoutes[pipeline] = program;
            var ownedKey = key.ToOwned();
            _pipelines.Add(ownedKey, pipeline);
            if (isDeviceLifetime)
            {
                _deviceLifetimePipelineKeys.Add(ownedKey);
            }
            if (!isDeviceLifetime && _device is D3D12PreviewDevice d3d12Device)
            {
                ScheduleD3D12AsyncPsoWarmup(d3d12Device, pipeline, in desc);
            }
            if (_inBackgroundPrecompile > 0)
            {
                telemetry.RecordAsyncCompile();
            }
            else if (_inAddMaterialDepth == 0)
            {
                telemetry.RecordSyncDrawTimeCompile();
            }
            telemetry.RecordStage(
                ShaderPipelineStage.PipelineCreation,
                Stopwatch.GetTimestamp() - start,
                cacheHit: false);
            return pipeline;
        }
    }
}
