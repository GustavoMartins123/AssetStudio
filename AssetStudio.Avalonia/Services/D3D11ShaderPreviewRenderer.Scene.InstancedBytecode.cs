#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Vulkan;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private struct InstancedPassAnalysis
        {
            public int MaxBatchInstances;
            public bool VertexHasInstancedTransform;
            public bool Rejected;
            public bool HasPerInstanceRenderingLayer;
            public bool HasPerInstanceLightmapST;
            public bool HasPerInstanceDynamicLightmapST;
            public bool HasPerInstanceLightProbeSh;
            public bool HasScalarRenderingLayer;
            public bool HasScalarLightmapST;
            public bool HasScalarDynamicLightmapST;
            public bool HasScalarProbeSh;
            public bool HasScalarProbesOcclusion;
            public bool HasScalarUrpLightIndices;
            public bool HasScalarBuiltInVertexLights;
        }

        private CompiledPass? TryCompileInstancedCompanionPass(
            ShaderPreviewScene scene,
            ShaderPreviewDraw baseDraw,
            LegacyShaderPreviewPass instPassDef,
            Dictionary<string, NumericsVector4>? ownValuesTarget,
            IReadOnlyDictionary<string, NumericsVector4> effectiveFrameValues,
            IReadOnlyDictionary<string, NumericsVector4> effectiveProbeValues,
            Dictionary<string, ShaderPreviewRenderer.GpuTexture> materialTextures,
            List<GpuBufferHandle> parentOwnedCbs,
            bool isSrp,
            bool isForwardBase,
            bool isForwardAdd,
            bool isLinear,
            bool depthOnly,
            PreviewTextureFormat[]? effectiveFormats,
            IReadOnlySet<string>? grabTextures,
            PerFramePassDomain passDomain)
        {
            if (instPassDef.Hull != null || instPassDef.Domain != null)
            {
                return null;
            }

            var instCbs = new List<GpuBufferHandle>();
            try
            {
                instPassDef = ExpandInstancedPassBytecode(instPassDef);
                var instDraw = baseDraw with { Pass = instPassDef };
                var instFrameDraw = instDraw with { Values = effectiveFrameValues };
                var instProbeDraw = instDraw with { Values = effectiveProbeValues, Matrices = IdentityObjectMatrices };
                var instGpu = depthOnly ? GetDepthPassMeta(instPassDef) : GetPassDeferred(instPassDef, effectiveFormats);

                var analysis = new InstancedPassAnalysis { MaxBatchInstances = int.MaxValue };
                var iv = CompileInstancedStage(
                    scene, instDraw, instProbeDraw, instPassDef.Vertex, instGpu.UnusedVertexParameter,
                    instGpu.VertexStructuredDecls, isSrp, materialTextures, instCbs, isForwardBase, isForwardAdd,
                    grabTextures, ShaderPreviewProgramKind.Vertex, passDomain, isLinear, ref analysis);
                if (analysis.Rejected || !analysis.VertexHasInstancedTransform || analysis.MaxBatchInstances < 2 || analysis.MaxBatchInstances == int.MaxValue)
                {
                    foreach (var cb in instCbs) ReleaseBuffer(cb);
                    return null;
                }

                var ip = CompileInstancedStage(
                    scene, instDraw, instProbeDraw, instPassDef.Fragment, null,
                    instGpu.FragmentStructuredDecls, isSrp, materialTextures, instCbs, isForwardBase, isForwardAdd,
                    grabTextures, ShaderPreviewProgramKind.Pixel, passDomain, isLinear, ref analysis);
                if (analysis.Rejected || analysis.MaxBatchInstances < 2)
                {
                    foreach (var cb in instCbs) ReleaseBuffer(cb);
                    return null;
                }

                CompiledStage? ig = null;
                if (instPassDef.Geometry != null)
                {
                    ig = CompileInstancedStage(
                        scene, instDraw, instProbeDraw, instPassDef.Geometry, null,
                        instGpu.GeometryStructuredDecls, isSrp, materialTextures, instCbs, isForwardBase, isForwardAdd,
                        grabTextures, ShaderPreviewProgramKind.Geometry, passDomain, isLinear, ref analysis);
                    if (analysis.Rejected || analysis.MaxBatchInstances < 2)
                    {
                        foreach (var cb in instCbs) ReleaseBuffer(cb);
                        return null;
                    }
                }

                parentOwnedCbs.AddRange(instCbs);
                return new CompiledPass(instDraw, instFrameDraw, ownValuesTarget, instGpu, iv, ip, ig)
                {
                    MaxBatchInstances = analysis.MaxBatchInstances,
                    HasPerInstanceRenderingLayer = analysis.HasPerInstanceRenderingLayer,
                    HasPerInstanceLightmapST = analysis.HasPerInstanceLightmapST,
                    HasPerInstanceDynamicLightmapST = analysis.HasPerInstanceDynamicLightmapST,
                    HasPerInstanceLightProbeSh = analysis.HasPerInstanceLightProbeSh,
                    RequiresSameRenderingLayer = analysis.HasScalarRenderingLayer,
                    RequiresSameLightmapST = analysis.HasScalarLightmapST,
                    RequiresSameDynamicLightmapST = analysis.HasScalarDynamicLightmapST,
                    HasScalarProbeSh = analysis.HasScalarProbeSh,
                    HasScalarProbesOcclusion = analysis.HasScalarProbesOcclusion,
                    HasScalarUrpLightIndices = analysis.HasScalarUrpLightIndices,
                    HasScalarBuiltInVertexLights = analysis.HasScalarBuiltInVertexLights
                };
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
            {
                foreach (var cb in instCbs) ReleaseBuffer(cb);
                return null;
            }
        }

        private LegacyShaderPreviewPass ExpandInstancedPassBytecode(LegacyShaderPreviewPass pass)
        {
            if (_expandedInstancedPasses.TryGetValue(pass, out var cached))
            {
                return cached;
            }

            var v = ExpandInstancedStageBytecode(pass.Vertex);
            var f = ExpandInstancedStageBytecode(pass.Fragment);
            var g = pass.Geometry != null ? ExpandInstancedStageBytecode(pass.Geometry) : null;
            var result = ReferenceEquals(v, pass.Vertex) && ReferenceEquals(f, pass.Fragment) && ReferenceEquals(g, pass.Geometry)
                ? pass
                : pass with { Vertex = v, Fragment = f, Geometry = g };
            _expandedInstancedPasses.Add(pass, result);
            return result;
        }

        private ShaderPreviewStage ExpandInstancedStageBytecode(ShaderPreviewStage stage)
        {
            if (_expandedInstancedStages.TryGetValue(stage, out var cached))
            {
                return cached;
            }

            var expanded = TryExpandInstancedStageBytecodeCore(stage);
            _expandedInstancedStages.Add(stage, expanded);
            return expanded;
        }

        private readonly record struct InstancedBytecodeCacheKey(
            ShaderContentDigest BytecodeDigest,
            ShaderContentDigest CandidatesDigest);

        private readonly record struct InstancedBufferExpansion(
            int BufferIndex,
            int ExpandedSize,
            int ExpandedMax);

        private sealed class InstancedBytecodePatch(
            byte[]? patchedBytecode,
            ImmutableArray<InstancedBufferExpansion> expansions)
        {
            public static readonly InstancedBytecodePatch NoChange = new(null, ImmutableArray<InstancedBufferExpansion>.Empty);
            public byte[]? PatchedBytecode { get; } = patchedBytecode;
            public ImmutableArray<InstancedBufferExpansion> Expansions { get; } = expansions;
            public long ApproximateBytes => PatchedBytecode?.Length ?? 0L;
        }

        private static readonly ConditionalWeakTable<byte[], ContentDigestBox> InstancedBytecodeDigestCache = new();

        private static readonly SingleFlightCache<InstancedBytecodeCacheKey, InstancedBytecodePatch> SharedInstancedBytecodeCache =
            new(maxApproximateBytes: 32L * 1024 * 1024);

        private static ShaderContentDigest GetOrComputeInstancedBytecodeDigest(byte[] bytecode)
        {
            if (InstancedBytecodeDigestCache.TryGetValue(bytecode, out var cached))
            {
                return cached.Value;
            }
            var computed = ShaderContentDigest.Compute(bytecode);
            InstancedBytecodeDigestCache.AddOrUpdate(bytecode, new ContentDigestBox(computed));
            return computed;
        }

        /// <summary>
        /// Unity's D3D11 shader compiler emits dynamic-indexed instanced constant buffers with a small default
        /// array bound (typically UNITY_INSTANCED_ARRAY_SIZE = 2) and expands the DXBC declaration up to the
        /// 4096-vector hardware CB limit at load time. When a CB ends with a single 16-byte-aligned instanced
        /// array whose DXBC declaration is <c>dcl_constantbuffer CBx[N], dynamicIndexed</c>, expand both the
        /// DXBC declaration (recomputing the DXBC MD5 checksum) and the buffer metadata up to 511 instances
        /// within 65536 bytes so large batches draw in a single <c>DrawIndexedInstanced</c> call.
        /// </summary>
        internal static ShaderPreviewStage TryExpandInstancedStageBytecodeCore(ShaderPreviewStage stage)
        {
            var buffers = stage.Buffers;
            var bytecode = stage.Bytecode;
            if (buffers.Length == 0 || bytecode.Length < 32)
            {
                return stage;
            }

            List<(int BufferIndex, int Slot, int ExpandedMax, int ExpandedSize, int NewVecs)>? candidates = null;
            for (int i = 0; i < buffers.Length; i++)
            {
                var cb = buffers[i];
                if (cb.InstancedArrays is not { Length: 1 })
                {
                    continue;
                }

                var arr = cb.InstancedArrays[0];
                int alignedSize = (cb.Size + 15) & ~15;
                if (arr.BaseOffset < 0 || arr.ElementStride < 16 || (arr.ElementStride & 15) != 0 || arr.MaxInstances < 2)
                {
                    continue;
                }

                long arrEnd = arr.BaseOffset + (long)arr.MaxInstances * arr.ElementStride;
                if (arrEnd != alignedSize)
                {
                    continue;
                }

                bool hasTrailingParam = false;
                var parameters = cb.Parameters;
                for (int p = 0; p < parameters.Length; p++)
                {
                    if (parameters[p].Offset >= arrEnd)
                    {
                        hasTrailingParam = true;
                        break;
                    }
                }
                if (hasTrailingParam)
                {
                    continue;
                }

                int expandedMax = (CbRingMaxSliceBytes - arr.BaseOffset) / arr.ElementStride;
                if (expandedMax <= arr.MaxInstances)
                {
                    continue;
                }

                int expandedSize = arr.BaseOffset + expandedMax * arr.ElementStride;
                int newVecs = (expandedSize + 15) / 16;
                if (newVecs is < 1 or > 4096)
                {
                    continue;
                }

                candidates ??= new List<(int, int, int, int, int)>(2);
                candidates.Add((i, cb.Slot, expandedMax, expandedSize, newVecs));
            }

            if (candidates == null)
            {
                return stage;
            }

            ShaderContentDigest bytecodeDigest = GetOrComputeInstancedBytecodeDigest(bytecode);
            ShaderContentDigest candidatesDigest;
            using (var builder = ShaderDigestBuilder.Create())
            {
                builder.AppendInt32(candidates.Count);
                for (int i = 0; i < candidates.Count; i++)
                {
                    var cand = candidates[i];
                    builder.AppendInt32(cand.BufferIndex);
                    builder.AppendInt32(cand.Slot);
                    builder.AppendInt32(cand.ExpandedMax);
                    builder.AppendInt32(cand.ExpandedSize);
                    builder.AppendInt32(cand.NewVecs);
                }
                candidatesDigest = builder.Finish();
            }

            var cacheKey = new InstancedBytecodeCacheKey(bytecodeDigest, candidatesDigest);
            var patch = SharedInstancedBytecodeCache.GetOrAdd(
                cacheKey,
                _ => ComputeInstancedBytecodePatch(bytecode, candidates),
                static value => value.ApproximateBytes);

            if (patch.Expansions.IsEmpty)
            {
                return stage;
            }

            var updatedBuffers = (ShaderPreviewBuffer[])buffers.Clone();
            var expansions = patch.Expansions;
            for (int i = 0; i < expansions.Length; i++)
            {
                var exp = expansions[i];
                var oldBuf = buffers[exp.BufferIndex];
                var oldArr = oldBuf.InstancedArrays[0];
                updatedBuffers[exp.BufferIndex] = oldBuf with
                {
                    Size = exp.ExpandedSize,
                    InstancedArrays = [oldArr with { MaxInstances = exp.ExpandedMax }]
                };
            }

            return stage with
            {
                Bytecode = patch.PatchedBytecode ?? bytecode,
                Buffers = updatedBuffers
            };
        }

        private static InstancedBytecodePatch ComputeInstancedBytecodePatch(
            byte[] bytecode,
            List<(int BufferIndex, int Slot, int ExpandedMax, int ExpandedSize, int NewVecs)> candidates)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(0, 4)) != 0x43425844u) // "DXBC"
            {
                return InstancedBytecodePatch.NoChange;
            }
            uint totalSize = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(24, 4));
            uint chunkCount = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(28, 4));
            if (totalSize != (uint)bytecode.Length || chunkCount == 0 || 32L + (long)chunkCount * 4 > bytecode.Length)
            {
                return InstancedBytecodePatch.NoChange;
            }

            int shaderPayloadOffset = -1;
            int shaderPayloadLength = 0;
            for (uint c = 0; c < chunkCount; c++)
            {
                uint chunkOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan((int)(32 + c * 4), 4));
                if ((long)chunkOffset + 8 > bytecode.Length)
                {
                    return InstancedBytecodePatch.NoChange;
                }
                uint fourCc = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan((int)chunkOffset, 4));
                uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan((int)chunkOffset + 4, 4));
                if ((long)chunkOffset + 8 + chunkSize > bytecode.Length)
                {
                    return InstancedBytecodePatch.NoChange;
                }
                if (fourCc is 0x52444853u or 0x58454853u) // "SHDR" or "SHEX"
                {
                    shaderPayloadOffset = (int)chunkOffset + 8;
                    shaderPayloadLength = (int)chunkSize;
                    break;
                }
            }

            if (shaderPayloadOffset < 0 || shaderPayloadLength < 8)
            {
                return InstancedBytecodePatch.NoChange;
            }

            uint versionToken = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(shaderPayloadOffset, 4));
            uint majorVersion = (versionToken >> 4) & 0xFu;
            uint minorVersion = versionToken & 0xFu;
            if (majorVersion != 4u && !(majorVersion == 5u && minorVersion == 0u))
            {
                return InstancedBytecodePatch.NoChange;
            }

            uint tokenCount = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(shaderPayloadOffset + 4, 4));
            if (tokenCount < 2u || (long)tokenCount * 4 > shaderPayloadLength)
            {
                return InstancedBytecodePatch.NoChange;
            }

            Span<bool> verified = stackalloc bool[candidates.Count];
            List<(int ByteOffset, uint NewVecs)>? patches = null;
            int verifiedCount = 0;

            int tokenIndex = 2;
            int totalTokens = (int)tokenCount;
            while (tokenIndex < totalTokens)
            {
                int opByteOffset = shaderPayloadOffset + tokenIndex * 4;
                uint opToken = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(opByteOffset, 4));
                uint opcode = opToken & 0x7FFu;
                int instLen;
                if (opcode == 53u) // D3D10_SB_OPCODE_CUSTOMDATA
                {
                    if (tokenIndex + 1 >= totalTokens)
                    {
                        break;
                    }
                    instLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(opByteOffset + 4, 4));
                    if (instLen < 2 || tokenIndex + instLen > totalTokens)
                    {
                        break;
                    }
                }
                else
                {
                    instLen = (int)((opToken >> 24) & 0x7Fu);
                    if (instLen <= 0 || tokenIndex + instLen > totalTokens)
                    {
                        break;
                    }
                }

                if (opcode == 89u && instLen == 4) // D3D10_SB_OPCODE_DCL_CONSTANT_BUFFER
                {
                    bool isDynamicIndexed = ((opToken >> 11) & 1u) != 0;
                    if (isDynamicIndexed)
                    {
                        uint operandToken = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(opByteOffset + 4, 4));
                        bool extended = (operandToken & 0x80000000u) != 0;
                        uint operandType = (operandToken >> 12) & 0xFFu;
                        uint indexDim = (operandToken >> 20) & 0x3u;
                        uint idx0Rep = (operandToken >> 22) & 0x7u;
                        uint idx1Rep = (operandToken >> 25) & 0x7u;
                        if (!extended && operandType == 8u && indexDim == 2u && idx0Rep == 0u && idx1Rep == 0u)
                        {
                            uint cbSlot = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(opByteOffset + 8, 4));
                            uint declaredVecs = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(opByteOffset + 12, 4));
                            for (int c = 0; c < candidates.Count; c++)
                            {
                                if (verified[c] || (uint)candidates[c].Slot != cbSlot)
                                {
                                    continue;
                                }
                                verified[c] = true;
                                verifiedCount++;
                                if (declaredVecs < (uint)candidates[c].NewVecs)
                                {
                                    patches ??= new List<(int, uint)>(2);
                                    patches.Add((opByteOffset + 12, (uint)candidates[c].NewVecs));
                                }
                                break;
                            }
                        }
                    }
                }

                tokenIndex += instLen;
            }

            if (verifiedCount == 0)
            {
                return InstancedBytecodePatch.NoChange;
            }

            byte[]? patchedBytecode = null;
            if (patches is { Count: > 0 })
            {
                patchedBytecode = (byte[])bytecode.Clone();
                for (int i = 0; i < patches.Count; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(patchedBytecode.AsSpan(patches[i].ByteOffset, 4), patches[i].NewVecs);
                }
                UrpRenderPipelineProvider.ComputeDxbcChecksum(patchedBytecode, patchedBytecode.AsSpan(4, 16));
            }

            var expansions = ImmutableArray.CreateBuilder<InstancedBufferExpansion>(verifiedCount);
            for (int c = 0; c < candidates.Count; c++)
            {
                if (verified[c])
                {
                    var cand = candidates[c];
                    expansions.Add(new InstancedBufferExpansion(cand.BufferIndex, cand.ExpandedSize, cand.ExpandedMax));
                }
            }

            return new InstancedBytecodePatch(patchedBytecode, expansions.MoveToImmutable());
        }

        private static bool IsParamInsideInstancedArrays(ShaderPreviewParameter param, ShaderPreviewInstancedArray[] arrays)
        {
            for (int a = 0; a < arrays.Length; a++)
            {
                var arr = arrays[a];
                long start = arr.BaseOffset;
                long end = start + (long)arr.MaxInstances * arr.ElementStride;
                if (param.Offset >= start && param.Offset < end)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsHandledDynamicInstancedParam(ShaderPreviewParameter param, List<CompiledInstancedArrayPlan>? dynamicArrayPlans)
        {
            if (dynamicArrayPlans == null)
            {
                return false;
            }
            for (int a = 0; a < dynamicArrayPlans.Count; a++)
            {
                var plan = dynamicArrayPlans[a];
                long start = plan.BaseOffset;
                long end = start + (long)plan.MaxInstances * plan.ElementStride;
                if (param.Offset < start || param.Offset >= end)
                {
                    continue;
                }
                int relOff = (param.Offset - plan.BaseOffset) % plan.ElementStride;
                var fields = plan.DynamicFields;
                for (int f = 0; f < fields.Length; f++)
                {
                    if (fields[f].RelativeOffset == relOff)
                    {
                        return true;
                    }
                }
            }
            return false;
        }
    }
}
