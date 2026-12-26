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
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private enum BufferUpdateFrequency : byte
        {
            Static,
            PerFrame,
            PerDraw
        }

        private enum PerFramePassDomain : byte
        {
            Private = 0,
            MainCamera = 1,
            ShadowCaster = 2
        }

        private readonly record struct SharedBufferParamSpec(
            string Name,
            int Offset,
            int Type,
            int Rows,
            int Columns,
            bool IsMatrix,
            int ArraySize,
            bool IsCameraOrGrabTexParam,
            bool IsRowMajor = false,
            int ElementStrideBytes = 0);

        private sealed class SharedPerFrameBufferKey : IEquatable<SharedPerFrameBufferKey>
        {
            private readonly PerFramePassDomain _passDomain;
            private readonly string _bufferName;
            private readonly int _alignedByteSize;
            private readonly RenderPipelineKind _pipelineKind;
            private readonly Type? _providerType;
            private readonly ShaderPreviewGeometry _sceneGeometry;
            private readonly bool _universalPipeline;
            private readonly bool _isLinear;
            private readonly bool _serializedShader;
            private readonly bool _isForwardBase;
            private readonly bool _isForwardAdd;
            private readonly bool _allowSoft;
            private readonly NumericsVector3 _ambientLinear;
            private readonly ShaderPreviewLight _drawLight;
            private readonly ShaderPreviewLight[] _sceneLights;
            private readonly SharedBufferParamSpec[] _parameters;
            private readonly int _hashCode;

            public SharedPerFrameBufferKey(
                PerFramePassDomain passDomain,
                string bufferName,
                int alignedByteSize,
                RenderPipelineKind pipelineKind,
                Type? providerType,
                ShaderPreviewGeometry sceneGeometry,
                bool universalPipeline,
                bool isLinear,
                bool serializedShader,
                bool isForwardBase,
                bool isForwardAdd,
                bool allowSoft,
                NumericsVector3 ambientLinear,
                ShaderPreviewLight drawLight,
                ShaderPreviewLight[] sceneLights,
                SharedBufferParamSpec[] parameters)
            {
                _passDomain = passDomain;
                _bufferName = bufferName;
                _alignedByteSize = alignedByteSize;
                _pipelineKind = pipelineKind;
                _providerType = providerType;
                _sceneGeometry = sceneGeometry;
                _universalPipeline = universalPipeline;
                _isLinear = isLinear;
                _serializedShader = serializedShader;
                _isForwardBase = isForwardBase;
                _isForwardAdd = isForwardAdd;
                _allowSoft = allowSoft;
                _ambientLinear = ambientLinear;
                _drawLight = drawLight;
                _sceneLights = sceneLights;
                _parameters = parameters;

                var hc = new HashCode();
                hc.Add(_passDomain);
                hc.Add(_bufferName, StringComparer.Ordinal);
                hc.Add(_alignedByteSize);
                hc.Add(_pipelineKind);
                hc.Add(_providerType);
                hc.Add(_sceneGeometry);
                hc.Add(_universalPipeline);
                hc.Add(_isLinear);
                hc.Add(_serializedShader);
                hc.Add(_isForwardBase);
                hc.Add(_isForwardAdd);
                hc.Add(_allowSoft);
                hc.Add(_ambientLinear);
                hc.Add(_drawLight);
                hc.Add(_sceneLights.Length);
                for (int i = 0; i < _sceneLights.Length; i++)
                {
                    hc.Add(_sceneLights[i]);
                }
                hc.Add(_parameters.Length);
                for (int i = 0; i < _parameters.Length; i++)
                {
                    hc.Add(_parameters[i]);
                }
                _hashCode = hc.ToHashCode();
            }

            public bool Equals(SharedPerFrameBufferKey? other)
            {
                if (ReferenceEquals(this, other)) return true;
                if (other is null || _hashCode != other._hashCode) return false;
                if (_passDomain != other._passDomain
                    || _alignedByteSize != other._alignedByteSize
                    || _pipelineKind != other._pipelineKind
                    || _providerType != other._providerType
                    || _sceneGeometry != other._sceneGeometry
                    || _universalPipeline != other._universalPipeline
                    || _isLinear != other._isLinear
                    || _serializedShader != other._serializedShader
                    || _isForwardBase != other._isForwardBase
                    || _isForwardAdd != other._isForwardAdd
                    || _allowSoft != other._allowSoft
                    || _ambientLinear != other._ambientLinear
                    || _drawLight != other._drawLight
                    || _sceneLights.Length != other._sceneLights.Length
                    || _parameters.Length != other._parameters.Length
                    || !string.Equals(_bufferName, other._bufferName, StringComparison.Ordinal))
                {
                    return false;
                }
                for (int i = 0; i < _sceneLights.Length; i++)
                {
                    if (_sceneLights[i] != other._sceneLights[i]) return false;
                }
                for (int i = 0; i < _parameters.Length; i++)
                {
                    if (_parameters[i] != other._parameters[i]) return false;
                }
                return true;
            }

            public override bool Equals(object? obj) => obj is SharedPerFrameBufferKey other && Equals(other);
            public override int GetHashCode() => _hashCode;
        }

        private sealed class SharedPerDrawBucketKey : IEquatable<SharedPerDrawBucketKey>
        {
            private readonly PerFramePassDomain _passDomain;
            private readonly string _bufferName;
            private readonly int _alignedByteSize;
            private readonly RenderPipelineKind _pipelineKind;
            private readonly Type? _providerType;
            private readonly ShaderPreviewGeometry _sceneGeometry;
            private readonly bool _universalPipeline;
            private readonly bool _isLinear;
            private readonly bool _serializedShader;
            private readonly bool _isForwardBase;
            private readonly bool _isForwardAdd;
            private readonly bool _allowSoft;
            private readonly NumericsVector3 _ambientLinear;
            private readonly ShaderPreviewLight _drawLight;
            private readonly ShaderPreviewLight[] _sceneLights;
            private readonly int _hashCode;

            public SharedPerDrawBucketKey(
                PerFramePassDomain passDomain,
                string bufferName,
                int alignedByteSize,
                RenderPipelineKind pipelineKind,
                Type? providerType,
                ShaderPreviewGeometry sceneGeometry,
                bool universalPipeline,
                bool isLinear,
                bool serializedShader,
                bool isForwardBase,
                bool isForwardAdd,
                bool allowSoft,
                NumericsVector3 ambientLinear,
                ShaderPreviewLight drawLight,
                ShaderPreviewLight[] sceneLights)
            {
                _passDomain = passDomain;
                _bufferName = bufferName;
                _alignedByteSize = alignedByteSize;
                _pipelineKind = pipelineKind;
                _providerType = providerType;
                _sceneGeometry = sceneGeometry;
                _universalPipeline = universalPipeline;
                _isLinear = isLinear;
                _serializedShader = serializedShader;
                _isForwardBase = isForwardBase;
                _isForwardAdd = isForwardAdd;
                _allowSoft = allowSoft;
                _ambientLinear = ambientLinear;
                _drawLight = drawLight;
                _sceneLights = sceneLights;

                var hc = new HashCode();
                hc.Add(_passDomain);
                hc.Add(_bufferName, StringComparer.Ordinal);
                hc.Add(_alignedByteSize);
                hc.Add(_pipelineKind);
                hc.Add(_providerType);
                hc.Add(_sceneGeometry);
                hc.Add(_universalPipeline);
                hc.Add(_isLinear);
                hc.Add(_serializedShader);
                hc.Add(_isForwardBase);
                hc.Add(_isForwardAdd);
                hc.Add(_allowSoft);
                hc.Add(_ambientLinear);
                hc.Add(_drawLight);
                hc.Add(_sceneLights.Length);
                for (int i = 0; i < _sceneLights.Length; i++)
                {
                    hc.Add(_sceneLights[i]);
                }
                _hashCode = hc.ToHashCode();
            }

            public bool Equals(SharedPerDrawBucketKey? other)
            {
                if (ReferenceEquals(this, other)) return true;
                if (other is null || _hashCode != other._hashCode) return false;
                if (_passDomain != other._passDomain
                    || _alignedByteSize != other._alignedByteSize
                    || _pipelineKind != other._pipelineKind
                    || _providerType != other._providerType
                    || _sceneGeometry != other._sceneGeometry
                    || _universalPipeline != other._universalPipeline
                    || _isLinear != other._isLinear
                    || _serializedShader != other._serializedShader
                    || _isForwardBase != other._isForwardBase
                    || _isForwardAdd != other._isForwardAdd
                    || _allowSoft != other._allowSoft
                    || _ambientLinear != other._ambientLinear
                    || _drawLight != other._drawLight
                    || _sceneLights.Length != other._sceneLights.Length
                    || !string.Equals(_bufferName, other._bufferName, StringComparison.Ordinal))
                {
                    return false;
                }
                for (int i = 0; i < _sceneLights.Length; i++)
                {
                    if (_sceneLights[i] != other._sceneLights[i]) return false;
                }
                return true;
            }

            public override bool Equals(object? obj) => obj is SharedPerDrawBucketKey other && Equals(other);
            public override int GetHashCode() => _hashCode;
        }

        private sealed class SharedPerFrameBufferEntry(GpuBufferHandle gpuBuffer, byte[] scratchData)
        {
            public GpuBufferHandle GpuBuffer { get; } = gpuBuffer;
            public byte[] ScratchData { get; } = scratchData;
            public long LastUpdatedFrameId;
        }

        private readonly record struct SharedPerDrawParamEntry(
            SharedBufferParamSpec Spec,
            ShaderPreviewParameter Param,
            int Start,
            int End,
            PerDrawMatrixSlot? MatrixSlot,
            PerDrawVectorSlot? VectorSlot,
            FramePatchSlot? FramePatchSlot,
            bool IsFramePatched);

        private sealed class SharedPerDrawBufferEntry
        {
            private readonly string _bufferName;
            private readonly int _bufferSlot;
            private readonly int _alignedSize;
            private readonly List<SharedPerDrawParamEntry> _entries;

            public byte[] BaseData { get; }
            public byte[] ScratchData { get; }
            public GpuBufferHandle GpuBuffer { get; set; }
            public bool CanMerge { get; }
            public bool NeedsFrameRefresh;
            public long BaseLastUpdatedFrameId;
            public long LastUploadedDrawSeq;
            public ShaderPreviewBuffer MergedBuffer = null!;
            public ShaderPreviewBuffer? MergedUnifiedBindBuffer;
            public PerDrawMatrixSlot[]? MergedPerDrawMatrices;
            public PerDrawVectorSlot[]? MergedPerDrawVectors;
            public FramePatchSlot[]? MergedFramePatches;

            public SharedPerDrawBufferEntry(
                string bufferName,
                int bufferSlot,
                int alignedSize,
                byte[] baseData,
                byte[] scratchData,
                GpuBufferHandle gpuBuffer,
                bool canMerge,
                bool needsFrameRefresh,
                List<SharedPerDrawParamEntry> entries)
            {
                _bufferName = bufferName;
                _bufferSlot = bufferSlot;
                _alignedSize = alignedSize;
                BaseData = baseData;
                ScratchData = scratchData;
                GpuBuffer = gpuBuffer;
                CanMerge = canMerge;
                NeedsFrameRefresh = needsFrameRefresh;
                _entries = entries;
                RebuildMergedDescriptors();
            }

            public bool HasExactSpecs(IReadOnlyList<SharedPerDrawParamEntry> incoming)
            {
                if (_entries.Count != incoming.Count) return false;
                for (int i = 0; i < _entries.Count; i++)
                {
                    if (_entries[i].Spec != incoming[i].Spec) return false;
                }
                return true;
            }

            public bool IsCompatibleWith(IReadOnlyList<SharedPerDrawParamEntry> incoming)
            {
                if (!CanMerge) return false;
                for (int i = 0; i < incoming.Count; i++)
                {
                    var inc = incoming[i];
                    for (int j = 0; j < _entries.Count; j++)
                    {
                        var ex = _entries[j];
                        if (inc.Start < ex.End && ex.Start < inc.End)
                        {
                            if (inc.Spec != ex.Spec
                                || inc.MatrixSlot != ex.MatrixSlot
                                || inc.VectorSlot != ex.VectorSlot
                                || inc.FramePatchSlot != ex.FramePatchSlot
                                || inc.IsFramePatched != ex.IsFramePatched)
                            {
                                return false;
                            }
                        }
                    }
                }
                return true;
            }

            public bool MergeFrom(IReadOnlyList<SharedPerDrawParamEntry> incoming, bool incomingNeedsFrameRefresh)
            {
                bool added = false;
                for (int i = 0; i < incoming.Count; i++)
                {
                    var inc = incoming[i];
                    bool exists = false;
                    for (int j = 0; j < _entries.Count; j++)
                    {
                        if (_entries[j].Spec == inc.Spec)
                        {
                            exists = true;
                            break;
                        }
                    }
                    if (!exists)
                    {
                        _entries.Add(inc);
                        added = true;
                    }
                }
                bool refreshChanged = !NeedsFrameRefresh && incomingNeedsFrameRefresh;
                if (refreshChanged)
                {
                    NeedsFrameRefresh = true;
                }
                if (added)
                {
                    RebuildMergedDescriptors();
                }
                return added || refreshChanged;
            }

            private void RebuildMergedDescriptors()
            {
                var allParams = new ShaderPreviewParameter[_entries.Count];
                List<PerDrawMatrixSlot>? matrices = null;
                List<PerDrawVectorSlot>? vectors = null;
                List<FramePatchSlot>? patches = null;
                List<ShaderPreviewParameter>? unpatched = null;
                bool anyPatched = false;

                for (int i = 0; i < _entries.Count; i++)
                {
                    var e = _entries[i];
                    allParams[i] = e.Param;
                    if (e.MatrixSlot is { } ms)
                    {
                        matrices ??= [];
                        matrices.Add(ms);
                    }
                    if (e.VectorSlot is { } vs)
                    {
                        vectors ??= [];
                        vectors.Add(vs);
                    }
                    if (e.FramePatchSlot is { } fp)
                    {
                        patches ??= [];
                        patches.Add(fp);
                    }
                    if (e.IsFramePatched)
                    {
                        if (!anyPatched)
                        {
                            anyPatched = true;
                            unpatched = new List<ShaderPreviewParameter>(_entries.Count);
                            for (int prev = 0; prev < i; prev++)
                            {
                                unpatched.Add(_entries[prev].Param);
                            }
                        }
                    }
                    else if (anyPatched)
                    {
                        unpatched!.Add(e.Param);
                    }
                }

                MergedBuffer = new ShaderPreviewBuffer(_bufferName, _bufferSlot, _alignedSize, allParams);
                MergedUnifiedBindBuffer = anyPatched
                    ? new ShaderPreviewBuffer(_bufferName, _bufferSlot, _alignedSize,
                        unpatched!.Count == 0 ? Array.Empty<ShaderPreviewParameter>() : unpatched.ToArray())
                    : null;
                MergedPerDrawMatrices = matrices?.ToArray();
                MergedPerDrawVectors = vectors?.ToArray();
                MergedFramePatches = patches?.ToArray();
            }
        }

        private readonly record struct CachedPerObjectLightIndices(
            NumericsVector3 WorldCenterLH,
            NumericsVector4 LightData,
            NumericsVector4 LightIndices0,
            NumericsVector4 LightIndices1);

        private sealed class SharedShadowLayerVariant(GpuBufferHandle gpuBuffer)
        {
            public GpuBufferHandle GpuBuffer { get; } = gpuBuffer;
            public long LastUploadedFrameId;
            public bool HasUploadedStaticState;
        }

        private sealed class SharedShadowLayerBufferGroup(byte[] baseData, byte[] scratchData)
        {
            public byte[] BaseData { get; } = baseData;
            public byte[] ScratchData { get; } = scratchData;
            public long BaseLastUpdatedFrameId;
            public Dictionary<(byte ShadowState, uint LayerMask), SharedShadowLayerVariant> Variants { get; } = new();
        }

        private sealed class SharedFrameValuesEntry(
            bool isLinear,
            string[] cameraAndGrabTextures,
            Dictionary<string, NumericsVector4> values)
        {
            public bool IsLinear { get; } = isLinear;
            public string[] CameraAndGrabTextures { get; } = cameraAndGrabTextures;
            public Dictionary<string, NumericsVector4> Values { get; } = values;
            public long LastUpdatedFrameId;
            public bool LastUnifiedMode;
        }

        private static bool TryGetParamByteRange(in SharedBufferParamSpec spec, int alignedSize, out int start, out int end)
        {
            start = spec.Offset;
            if (start < 0 || spec.ArraySize < 1 || spec.Columns is < 1 or > 4 || spec.Rows is < 1 or > 4)
            {
                end = start;
                return false;
            }

            if (spec.IsMatrix)
            {
                bool columnPacked = !spec.IsRowMajor
                    && spec.ElementStrideBytes > 0
                    && spec.Rows != spec.Columns
                    && spec.ElementStrideBytes >= (spec.Columns - 1) * 16 + spec.Rows * 4;
                int majorDim = columnPacked ? spec.Columns : spec.Rows;
                int minorDim = columnPacked ? spec.Rows : spec.Columns;
                int strideBytes = spec.ElementStrideBytes > 0 ? spec.ElementStrideBytes : majorDim * 16;
                long lastByte = (long)start + (long)strideBytes * (spec.ArraySize - 1) + (majorDim - 1) * 16L + minorDim * 4L;
                if (lastByte > alignedSize)
                {
                    end = alignedSize;
                    return false;
                }
                end = (int)lastByte;
                return true;
            }

            long vecEnd = (long)start + 16L * (spec.ArraySize - 1) + spec.Columns * 4L;
            if (vecEnd > alignedSize)
            {
                end = alignedSize;
                return false;
            }
            end = (int)vecEnd;
            return true;
        }

        private static bool TryExtractPureGlobalSpecs(
            ShaderPreviewBuffer buffer,
            ShaderPreviewScene scene,
            ShaderPreviewDraw draw,
            ShaderPreviewParameter? unusedVertexParameter,
            PerFramePassDomain passDomain,
            IReadOnlySet<string>? grabTextures,
            out SharedBufferParamSpec[] specs,
            out bool hasCameraOrGrabTexParam,
            out bool hasUnusedVertexParam)
        {
            specs = Array.Empty<SharedBufferParamSpec>();
            hasCameraOrGrabTexParam = false;
            hasUnusedVertexParam = false;

            if (passDomain == PerFramePassDomain.Private)
            {
                return false;
            }
            if (draw.Matrices is { Count: > 0 }
                || draw.Values is { Count: > 0 }
                || draw.VectorArrays is { Count: > 0 }
                || draw.Inputs is { Count: > 0 }
                || draw.Output != null
                || draw.Geometry != null
                || scene.NoiseSettings != null
                || scene.ImageEffect != null
                || scene.LightingPass != BuiltInLightingPass.None)
            {
                return false;
            }

            var parameters = buffer.Parameters;
            var specList = new List<SharedBufferParamSpec>(parameters.Length);
            for (int i = 0; i < parameters.Length; i++)
            {
                var param = parameters[i];
                if (ReferenceEquals(param, unusedVertexParameter))
                {
                    hasUnusedVertexParam = true;
                    continue;
                }

                ShaderPreviewService.TryUnwrapInstancedParameterName(param.Name, out string canonicalName, out _);
                if (scene.Values.ContainsKey(param.Name) || scene.Values.ContainsKey(canonicalName))
                {
                    return false;
                }

                if (canonicalName is "_TextureSampleAdd" or "_HalfOverCutoff" or "_WaveScale4" or "_WaveOffset" or "_EnvMatrix")
                {
                    return false;
                }

                bool isCamOrGrabTexParam = false;
                if (canonicalName.EndsWith("_TexelSize", StringComparison.Ordinal))
                {
                    string slot = canonicalName[..^"_TexelSize".Length];
                    string texName = draw.TextureSource(slot);
                    isCamOrGrabTexParam = scene.CameraTextures.Contains(texName)
                        || (grabTextures != null && grabTextures.Contains(texName));
                    if (!isCamOrGrabTexParam)
                    {
                        return false;
                    }
                }
                else if (canonicalName.EndsWith("_ST", StringComparison.Ordinal))
                {
                    string baseName = canonicalName[..^3];
                    isCamOrGrabTexParam = scene.CameraTextures.Contains(baseName)
                        || (grabTextures != null && grabTextures.Contains(baseName));
                    if (!isCamOrGrabTexParam && scene.Textures.ContainsKey(baseName))
                    {
                        return false;
                    }
                }
                else if (canonicalName.EndsWith("_HDR", StringComparison.Ordinal)
                    && canonicalName is not ("unity_SpecCube0_HDR" or "unity_SpecCube1_HDR" or "_GlossyEnvironmentCubeMap_HDR" or "unity_Lightmap_HDR"))
                {
                    string baseName = canonicalName[..^4];
                    if (scene.Textures.ContainsKey(baseName))
                    {
                        return false;
                    }
                }

                hasCameraOrGrabTexParam |= isCamOrGrabTexParam;
                specList.Add(new SharedBufferParamSpec(
                    param.Name,
                    param.Offset,
                    param.Type,
                    param.Rows,
                    param.Columns,
                    param.IsMatrix,
                    param.ArraySize,
                    isCamOrGrabTexParam,
                    param.IsRowMajor,
                    param.ElementStrideBytes));
            }

            specs = specList.ToArray();
            return true;
        }

        private static SharedPerFrameBufferKey? TryBuildPureGlobalKey(
            ShaderPreviewBuffer buffer,
            int alignedSize,
            ShaderPreviewScene scene,
            ShaderPreviewDraw draw,
            ShaderPreviewParameter? unusedVertexParameter,
            PerFramePassDomain passDomain,
            bool isLinear,
            bool isForwardBase,
            bool isForwardAdd,
            bool allowSoft,
            IReadOnlySet<string>? grabTextures)
        {
            if (!TryExtractPureGlobalSpecs(buffer, scene, draw, unusedVertexParameter, passDomain, grabTextures,
                out var specs, out _, out _))
            {
                return null;
            }

            var lightsArray = scene.Lights.Count == 0
                ? Array.Empty<ShaderPreviewLight>()
                : scene.Lights as ShaderPreviewLight[] ?? scene.Lights.ToArray();

            return new SharedPerFrameBufferKey(
                passDomain,
                buffer.Name,
                alignedSize,
                scene.PipelineKind,
                scene.PipelineProvider?.GetType(),
                scene.Geometry,
                scene.UniversalPipeline,
                isLinear,
                scene.SerializedShader,
                isForwardBase,
                isForwardAdd,
                allowSoft,
                scene.AmbientLinear,
                draw.Light,
                lightsArray,
                specs);
        }
    }
}
