#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading.Tasks;
using AssetStudio.Scheduling;

namespace AssetStudio.Avalonia.Services;

using Mat4 = System.Numerics.Matrix4x4;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

[StructLayout(LayoutKind.Sequential)]
internal struct Scene3DGpuSkinningVertexSpan
{
    public uint Offset;
    public uint Count;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Scene3DGpuBoneInfluence
{
    public uint BoneIndex;
    public float Weight;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Scene3DGpuRestVertex
{
    public Vec3 Position;
    public float Pad0;
    public Vec3 Normal;
    public float Pad1;
    public Vec4 Tangent;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Scene3DGpuDeformedVertex
{
    public Vec3 Position;
    public float Pad0;
    public Vec3 Normal;
    public float Pad1;
    public Vec4 Tangent;
    public Vec3 PreviousPosition;
    public float Pad2;
}

internal sealed class Scene3DGpuSkinningWeightTable
{
    public Scene3DGpuSkinningWeightTable(
        int vertexCount,
        Scene3DGpuSkinningVertexSpan[] spans,
        Scene3DGpuBoneInfluence[] influences,
        int maxInfluencesPerVertex)
    {
        VertexCount = vertexCount;
        Spans = spans;
        Influences = influences;
        MaxInfluencesPerVertex = maxInfluencesPerVertex;
    }

    public int VertexCount { get; }
    public Scene3DGpuSkinningVertexSpan[] Spans { get; }
    public Scene3DGpuBoneInfluence[] Influences { get; }
    public int MaxInfluencesPerVertex { get; }
    public int TotalInfluenceCount => Influences.Length;
    public bool HasMoreThanFourWeights => MaxInfluencesPerVertex > 4;

    public static Scene3DGpuSkinningWeightTable FromMeshWeights(BoneWeights4[]? skin, int vertexCount)
    {
        if (vertexCount <= 0)
        {
            return new Scene3DGpuSkinningWeightTable(0, Array.Empty<Scene3DGpuSkinningVertexSpan>(), Array.Empty<Scene3DGpuBoneInfluence>(), 0);
        }

        var spans = new Scene3DGpuSkinningVertexSpan[vertexCount];
        if (skin == null || skin.Length == 0)
        {
            return new Scene3DGpuSkinningWeightTable(vertexCount, spans, Array.Empty<Scene3DGpuBoneInfluence>(), 0);
        }

        int count = Math.Min(vertexCount, skin.Length);
        int totalInfluences = 0;
        for (int v = 0; v < count; v++)
        {
            var bw = skin[v];
            var weights = bw?.weight;
            var bones = bw?.boneIndex;
            if (weights == null || bones == null)
            {
                continue;
            }

            int n = Math.Min(weights.Length, bones.Length);
            for (int j = 0; j < n; j++)
            {
                float w = weights[j];
                if (float.IsFinite(w) && w > 0f && bones[j] >= 0)
                {
                    totalInfluences++;
                }
            }
        }

        var influences = totalInfluences > 0
            ? new Scene3DGpuBoneInfluence[totalInfluences]
            : Array.Empty<Scene3DGpuBoneInfluence>();

        int write = 0;
        int maxPerVertex = 0;
        for (int v = 0; v < count; v++)
        {
            var bw = skin[v];
            var weights = bw?.weight;
            var bones = bw?.boneIndex;
            if (weights == null || bones == null)
            {
                spans[v] = default;
                continue;
            }

            int start = write;
            float sum = 0f;
            int n = Math.Min(weights.Length, bones.Length);
            for (int j = 0; j < n; j++)
            {
                float w = weights[j];
                int bone = bones[j];
                if (!float.IsFinite(w) || w <= 0f || bone < 0)
                {
                    continue;
                }

                influences[write++] = new Scene3DGpuBoneInfluence
                {
                    BoneIndex = (uint)bone,
                    Weight = w
                };
                sum += w;
            }

            int vertexInfluenceCount = write - start;
            if (vertexInfluenceCount > 0 && sum > 1e-6f && MathF.Abs(sum - 1f) > 1e-6f)
            {
                float invSum = 1f / sum;
                for (int k = start; k < write; k++)
                {
                    influences[k].Weight *= invSum;
                }
            }

            spans[v] = new Scene3DGpuSkinningVertexSpan
            {
                Offset = (uint)start,
                Count = (uint)vertexInfluenceCount
            };
            if (vertexInfluenceCount > maxPerVertex)
            {
                maxPerVertex = vertexInfluenceCount;
            }
        }

        return new Scene3DGpuSkinningWeightTable(vertexCount, spans, influences, maxPerVertex);
    }

    public static Scene3DGpuSkinningWeightTable FromVariableInfluences(
        IReadOnlyList<ReadOnlyMemory<(int BoneIndex, float Weight)>> vertexInfluences)
    {
        ArgumentNullException.ThrowIfNull(vertexInfluences);
        int vertexCount = vertexInfluences.Count;
        var spans = new Scene3DGpuSkinningVertexSpan[vertexCount];
        int total = 0;
        for (int v = 0; v < vertexCount; v++)
        {
            var span = vertexInfluences[v].Span;
            for (int j = 0; j < span.Length; j++)
            {
                if (span[j].BoneIndex >= 0 && float.IsFinite(span[j].Weight) && span[j].Weight > 0f)
                {
                    total++;
                }
            }
        }

        var influences = total > 0
            ? new Scene3DGpuBoneInfluence[total]
            : Array.Empty<Scene3DGpuBoneInfluence>();

        int write = 0;
        int maxPerVertex = 0;
        for (int v = 0; v < vertexCount; v++)
        {
            int start = write;
            float sum = 0f;
            var span = vertexInfluences[v].Span;
            for (int j = 0; j < span.Length; j++)
            {
                var (bone, w) = span[j];
                if (bone < 0 || !float.IsFinite(w) || w <= 0f)
                {
                    continue;
                }

                influences[write++] = new Scene3DGpuBoneInfluence
                {
                    BoneIndex = (uint)bone,
                    Weight = w
                };
                sum += w;
            }

            int count = write - start;
            if (count > 0 && sum > 1e-6f && MathF.Abs(sum - 1f) > 1e-6f)
            {
                float inv = 1f / sum;
                for (int k = start; k < write; k++)
                {
                    influences[k].Weight *= inv;
                }
            }

            spans[v] = new Scene3DGpuSkinningVertexSpan
            {
                Offset = (uint)start,
                Count = (uint)count
            };
            if (count > maxPerVertex)
            {
                maxPerVertex = count;
            }
        }

        return new Scene3DGpuSkinningWeightTable(vertexCount, spans, influences, maxPerVertex);
    }
}

internal sealed class Scene3DGpuSkinningBufferSet : IDisposable
{
    private readonly Scene3DGpuSkinningWeightTable _weightTable;
    private readonly Scene3DGpuRestVertex[] _restVertices;
    private readonly Scene3DGpuDeformedVertex[] _deformedVertices;
    private readonly Vec3[] _previousPositions;
    private Mat4[] _currentBonePoses;
    private Mat4[] _previousBonePoses;
    private bool _hasPreviousPose;
    private bool _hasLastEvaluatedInputs;
    private bool _lastFrameWasStationary;
    private int _lastActiveBones;
    private bool _lastHadMorphedPos;
    private bool _lastHadMorphedNorm;
    private bool _lastHadMorphedTang;
    private float[] _lastMorphedPos = Array.Empty<float>();
    private float[] _lastMorphedNorm = Array.Empty<float>();
    private float[] _lastMorphedTang = Array.Empty<float>();
    private bool _disposed;

    private const int ParallelSkinningThreshold = 65_536;
    private const int ParallelSkinningChunkSize = 1024;

    private IShaderPreviewDevice? _device;
    private GpuBufferHandle _restVertexBuffer;
    private GpuBufferHandle _weightSpanBuffer;
    private GpuBufferHandle _influenceBuffer;
    private GpuBufferHandle _currentBonePoseBuffer;
    private GpuBufferHandle _previousBonePoseBuffer;
    private GpuBufferHandle _deformedVertexBuffer;

    public Scene3DGpuSkinningBufferSet(
        Scene3DGpuSkinningWeightTable weightTable,
        ReadOnlySpan<float> restPositions,
        ReadOnlySpan<float> restNormals,
        ReadOnlySpan<float> restTangents,
        int boneCount)
    {
        ArgumentNullException.ThrowIfNull(weightTable);
        _weightTable = weightTable;
        int vertexCount = weightTable.VertexCount;
        _restVertices = new Scene3DGpuRestVertex[vertexCount];
        _deformedVertices = new Scene3DGpuDeformedVertex[vertexCount];
        _previousPositions = new Vec3[vertexCount];
        int safeBoneCount = Math.Max(1, boneCount);
        _currentBonePoses = new Mat4[safeBoneCount];
        _previousBonePoses = new Mat4[safeBoneCount];
        Array.Fill(_currentBonePoses, Mat4.Identity);
        Array.Fill(_previousBonePoses, Mat4.Identity);

        bool hasNormals = restNormals.Length >= vertexCount * 3;
        bool hasTangents = restTangents.Length >= vertexCount * 4;
        for (int v = 0; v < vertexCount; v++)
        {
            int pOff = v * 3;
            var pos = pOff + 2 < restPositions.Length
                ? new Vec3(restPositions[pOff], restPositions[pOff + 1], restPositions[pOff + 2])
                : Vec3.Zero;
            var norm = hasNormals
                ? new Vec3(restNormals[pOff], restNormals[pOff + 1], restNormals[pOff + 2])
                : Vec3.UnitY;
            Vec4 tang;
            if (hasTangents)
            {
                int tOff = v * 4;
                tang = new Vec4(restTangents[tOff], restTangents[tOff + 1], restTangents[tOff + 2], restTangents[tOff + 3]);
            }
            else
            {
                tang = new Vec4(1f, 0f, 0f, 1f);
            }

            _restVertices[v] = new Scene3DGpuRestVertex
            {
                Position = pos,
                Normal = norm,
                Tangent = tang
            };
            _deformedVertices[v] = new Scene3DGpuDeformedVertex
            {
                Position = pos,
                Normal = norm,
                Tangent = tang,
                PreviousPosition = pos
            };
            _previousPositions[v] = pos;
        }
    }

    public Scene3DGpuSkinningWeightTable WeightTable => _weightTable;
    public int VertexCount => _weightTable.VertexCount;
    public int BoneCount => _currentBonePoses.Length;
    public bool HasPreviousPose => _hasPreviousPose;
    public bool IsUploadedToGpu => _device != null && _deformedVertexBuffer.IsValid;
    public ReadOnlySpan<Scene3DGpuDeformedVertex> DeformedVertices => _deformedVertices;
    public ReadOnlySpan<Mat4> CurrentBonePoses => _currentBonePoses;
    public ReadOnlySpan<Mat4> PreviousBonePoses => _previousBonePoses;
    public GpuBufferHandle RestVertexBuffer => _restVertexBuffer;
    public GpuBufferHandle WeightSpanBuffer => _weightSpanBuffer;
    public GpuBufferHandle InfluenceBuffer => _influenceBuffer;
    public GpuBufferHandle CurrentBonePoseBuffer => _currentBonePoseBuffer;
    public GpuBufferHandle PreviousBonePoseBuffer => _previousBonePoseBuffer;
    public GpuBufferHandle DeformedVertexBuffer => _deformedVertexBuffer;

    public bool BindPreviousMotionBuffers(
        IShaderPreviewDevice device,
        ShaderPreviewProgramKind stage,
        int prevBonePoseSlot,
        int deformedVertexSlot)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(device);
        bool bound = false;
        if (prevBonePoseSlot >= 0 && _previousBonePoseBuffer.IsValid)
        {
            device.SetStructuredBuffer(stage, prevBonePoseSlot, _previousBonePoseBuffer);
            bound = true;
        }
        if (deformedVertexSlot >= 0 && _deformedVertexBuffer.IsValid)
        {
            device.SetStructuredBuffer(stage, deformedVertexSlot, _deformedVertexBuffer);
            bound = true;
        }
        return bound;
    }

    public void AttachDevice(IShaderPreviewDevice device)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(device);
        if (ReferenceEquals(_device, device) && _deformedVertexBuffer.IsValid)
        {
            return;
        }

        ReleaseGpuBuffers();
        _device = device;
        if (_restVertices.Length == 0)
        {
            return;
        }

        _restVertexBuffer = device.CreateBuffer<Scene3DGpuRestVertex>(
            _restVertices,
            PreviewBufferKind.StructuredShaderResource,
            mutable: false,
            structured: true);
        _weightSpanBuffer = device.CreateBuffer<Scene3DGpuSkinningVertexSpan>(
            _weightTable.Spans,
            PreviewBufferKind.StructuredShaderResource,
            mutable: false,
            structured: true);
        var influenceInit = _weightTable.Influences.Length > 0
            ? _weightTable.Influences
            : new Scene3DGpuBoneInfluence[1];
        _influenceBuffer = device.CreateBuffer<Scene3DGpuBoneInfluence>(
            influenceInit,
            PreviewBufferKind.StructuredShaderResource,
            mutable: false,
            structured: true);
        _currentBonePoseBuffer = device.CreateBuffer<Mat4>(
            _currentBonePoses,
            PreviewBufferKind.StructuredShaderResource,
            mutable: true,
            structured: true);
        _previousBonePoseBuffer = device.CreateBuffer<Mat4>(
            _previousBonePoses,
            PreviewBufferKind.StructuredShaderResource,
            mutable: true,
            structured: true);
        _deformedVertexBuffer = device.CreateBuffer<Scene3DGpuDeformedVertex>(
            _deformedVertices,
            PreviewBufferKind.StructuredShaderResource,
            mutable: true,
            structured: true);
    }

    public void ResetHistory()
    {
        _hasPreviousPose = false;
        _lastFrameWasStationary = true;
        _currentBonePoses.AsSpan().CopyTo(_previousBonePoses);
        for (int v = 0; v < _deformedVertices.Length; v++)
        {
            _previousPositions[v] = _deformedVertices[v].Position;
            _deformedVertices[v].PreviousPosition = _deformedVertices[v].Position;
        }

        if (_device != null && _previousBonePoseBuffer.IsValid)
        {
            _device.UpdateBuffer<Mat4>(_previousBonePoseBuffer, _previousBonePoses);
            _device.UpdateBuffer<Scene3DGpuDeformedVertex>(_deformedVertexBuffer, _deformedVertices);
        }
    }

    public unsafe void EvaluateAndUpload(
        ReadOnlySpan<Mat4> boneMatrices,
        ReadOnlySpan<float> morphedPositions,
        ReadOnlySpan<float> morphedNormals,
        ReadOnlySpan<float> morphedTangents,
        Span<float> outPositions,
        Span<float> outNormals,
        Span<float> outTangents,
        bool resetHistory = false,
        bool forceScalar = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        int activeBones = boneMatrices.Length;
        int vertexCount = _weightTable.VertexCount;
        bool hasMorphedPos = morphedPositions.Length >= vertexCount * 3;
        bool hasMorphedNorm = morphedNormals.Length >= vertexCount * 3;
        bool hasMorphedTang = morphedTangents.Length >= vertexCount * 4;
        bool writePos = outPositions.Length >= vertexCount * 3;
        bool writeNorm = outNormals.Length >= vertexCount * 3;
        bool writeTang = outTangents.Length >= vertexCount * 4;

        bool canCheckUnchanged = !resetHistory
            && _hasPreviousPose
            && _hasLastEvaluatedInputs
            && activeBones > 0
            && activeBones == _lastActiveBones
            && hasMorphedPos == _lastHadMorphedPos
            && hasMorphedNorm == _lastHadMorphedNorm
            && hasMorphedTang == _lastHadMorphedTang;

        if (canCheckUnchanged)
        {
            bool bonesUnchanged = MemoryMarshal.AsBytes(boneMatrices)
                .SequenceEqual(MemoryMarshal.AsBytes(_currentBonePoses.AsSpan(0, activeBones)));
            bool morphsUnchanged = bonesUnchanged
                && (!hasMorphedPos || _lastMorphedPos.AsSpan(0, vertexCount * 3).SequenceEqual(morphedPositions.Slice(0, vertexCount * 3)))
                && (!hasMorphedNorm || _lastMorphedNorm.AsSpan(0, vertexCount * 3).SequenceEqual(morphedNormals.Slice(0, vertexCount * 3)))
                && (!hasMorphedTang || _lastMorphedTang.AsSpan(0, vertexCount * 4).SequenceEqual(morphedTangents.Slice(0, vertexCount * 4)));

            if (morphsUnchanged)
            {
                if (!_lastFrameWasStationary)
                {
                    _currentBonePoses.AsSpan().CopyTo(_previousBonePoses);
                    for (int v = 0; v < vertexCount; v++)
                    {
                        var pos = _deformedVertices[v].Position;
                        _previousPositions[v] = pos;
                        _deformedVertices[v].PreviousPosition = pos;
                    }

                    if (_device != null && _deformedVertexBuffer.IsValid)
                    {
                        _device.UpdateBuffer<Mat4>(_previousBonePoseBuffer, _previousBonePoses);
                        _device.UpdateBuffer<Scene3DGpuDeformedVertex>(_deformedVertexBuffer, _deformedVertices);
                    }

                    _lastFrameWasStationary = true;
                }

                if (writePos || writeNorm || writeTang)
                {
                    CopyDeformedOutputs(vertexCount, outPositions, outNormals, outTangents, writePos, writeNorm, writeTang);
                }
                return;
            }
        }

        if (activeBones > _currentBonePoses.Length)
        {
            var prev = new Mat4[activeBones];
            var curr = new Mat4[activeBones];
            Array.Fill(prev, Mat4.Identity);
            Array.Fill(curr, Mat4.Identity);
            _currentBonePoses.CopyTo(prev, 0);
            _previousBonePoses = prev;
            _currentBonePoses = curr;
            if (_device != null)
            {
                if (_currentBonePoseBuffer.IsValid) _device.DestroyBuffer(_currentBonePoseBuffer);
                if (_previousBonePoseBuffer.IsValid) _device.DestroyBuffer(_previousBonePoseBuffer);
                _currentBonePoseBuffer = _device.CreateBuffer<Mat4>(_currentBonePoses, PreviewBufferKind.StructuredShaderResource, mutable: true, structured: true);
                _previousBonePoseBuffer = _device.CreateBuffer<Mat4>(_previousBonePoses, PreviewBufferKind.StructuredShaderResource, mutable: true, structured: true);
            }
        }

        bool hadPreviousPose = _hasPreviousPose;
        if (!resetHistory && hadPreviousPose)
        {
            _currentBonePoses.AsSpan().CopyTo(_previousBonePoses);
        }

        if (activeBones > 0)
        {
            boneMatrices.CopyTo(_currentBonePoses);
        }

        if (resetHistory || !hadPreviousPose)
        {
            _currentBonePoses.AsSpan().CopyTo(_previousBonePoses);
        }

        if (hasMorphedPos)
        {
            int len = vertexCount * 3;
            EnsurePooledBuffer(ref _lastMorphedPos, len);
            morphedPositions.Slice(0, len).CopyTo(_lastMorphedPos);
        }
        if (hasMorphedNorm)
        {
            int len = vertexCount * 3;
            EnsurePooledBuffer(ref _lastMorphedNorm, len);
            morphedNormals.Slice(0, len).CopyTo(_lastMorphedNorm);
        }
        if (hasMorphedTang)
        {
            int len = vertexCount * 4;
            EnsurePooledBuffer(ref _lastMorphedTang, len);
            morphedTangents.Slice(0, len).CopyTo(_lastMorphedTang);
        }

        bool useHistory = !resetHistory && hadPreviousPose;
        bool hasNonUniformOrNegativeBoneScale = HasNonUniformOrNegativeBoneScale(_currentBonePoses, activeBones);

        fixed (float* pMorphPos = morphedPositions)
        fixed (float* pMorphNorm = morphedNormals)
        fixed (float* pMorphTang = morphedTangents)
        fixed (float* pOutPos = outPositions)
        fixed (float* pOutNorm = outNormals)
        fixed (float* pOutTang = outTangents)
        {
            if (vertexCount >= ParallelSkinningThreshold)
            {
                EvaluateParallelChunks(
                    vertexCount,
                    activeBones,
                    useHistory,
                    forceScalar,
                    hasNonUniformOrNegativeBoneScale,
                    hasMorphedPos ? pMorphPos : null,
                    hasMorphedNorm ? pMorphNorm : null,
                    hasMorphedTang ? pMorphTang : null,
                    writePos ? pOutPos : null,
                    writeNorm ? pOutNorm : null,
                    writeTang ? pOutTang : null);
            }
            else
            {
                SkinVertexRange(
                    0,
                    vertexCount,
                    activeBones,
                    useHistory,
                    forceScalar,
                    hasNonUniformOrNegativeBoneScale,
                    hasMorphedPos ? pMorphPos : null,
                    hasMorphedNorm ? pMorphNorm : null,
                    hasMorphedTang ? pMorphTang : null,
                    writePos ? pOutPos : null,
                    writeNorm ? pOutNorm : null,
                    writeTang ? pOutTang : null);
            }
        }

        _hasPreviousPose = true;
        _hasLastEvaluatedInputs = true;
        _lastActiveBones = activeBones;
        _lastHadMorphedPos = hasMorphedPos;
        _lastHadMorphedNorm = hasMorphedNorm;
        _lastHadMorphedTang = hasMorphedTang;
        _lastFrameWasStationary = !useHistory;

        if (_device != null && _deformedVertexBuffer.IsValid)
        {
            _device.UpdateBuffer<Mat4>(_currentBonePoseBuffer, _currentBonePoses);
            _device.UpdateBuffer<Mat4>(_previousBonePoseBuffer, _previousBonePoses);
            _device.UpdateBuffer<Scene3DGpuDeformedVertex>(_deformedVertexBuffer, _deformedVertices);
        }
    }

    private static bool HasNonUniformOrNegativeBoneScale(Mat4[] bonePoses, int activeBones)
    {
        int count = Math.Min(activeBones, bonePoses.Length);
        for (int b = 0; b < count; b++)
        {
            ref readonly var m = ref bonePoses[b];
            var r0 = new Vec3(m.M11, m.M12, m.M13);
            var r1 = new Vec3(m.M21, m.M22, m.M23);
            var r2 = new Vec3(m.M31, m.M32, m.M33);
            float l0 = r0.LengthSquared();
            float l1 = r1.LengthSquared();
            float l2 = r2.LengthSquared();
            float maxL = MathF.Max(1e-6f, MathF.Max(l0, MathF.Max(l1, l2)));
            float tol = 1e-3f * maxL;
            if (MathF.Abs(l0 - l1) > tol
                || MathF.Abs(l0 - l2) > tol
                || MathF.Abs(Vec3.Dot(r0, r1)) > tol
                || MathF.Abs(Vec3.Dot(r0, r2)) > tol
                || MathF.Abs(Vec3.Dot(r1, r2)) > tol)
            {
                return true;
            }

            float det3 = Vec3.Dot(r0, Vec3.Cross(r1, r2));
            if (!float.IsFinite(det3) || det3 <= 0f)
            {
                return true;
            }
        }
        return false;
    }

    private unsafe void EvaluateParallelChunks(
        int vertexCount,
        int activeBones,
        bool useHistory,
        bool forceScalar,
        bool hasNonUniformOrNegativeBoneScale,
        float* morphedPositions,
        float* morphedNormals,
        float* morphedTangents,
        float* outPositions,
        float* outNormals,
        float* outTangents)
    {
        nint morphPosPtr = (nint)morphedPositions;
        nint morphNormPtr = (nint)morphedNormals;
        nint morphTangPtr = (nint)morphedTangents;
        nint outPosPtr = (nint)outPositions;
        nint outNormPtr = (nint)outNormals;
        nint outTangPtr = (nint)outTangents;
        int chunkCount = (vertexCount + ParallelSkinningChunkSize - 1) / ParallelSkinningChunkSize;
        int dop = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
            WorkloadKind.CpuBound,
            WorkloadPriority.High,
            chunkCount);

        if (dop <= 1)
        {
            for (int chunk = 0; chunk < chunkCount; chunk++)
            {
                int startV = chunk * ParallelSkinningChunkSize;
                int endV = Math.Min(startV + ParallelSkinningChunkSize, vertexCount);
                SkinVertexRange(
                    startV,
                    endV,
                    activeBones,
                    useHistory,
                    forceScalar,
                    hasNonUniformOrNegativeBoneScale,
                    (float*)morphPosPtr,
                    (float*)morphNormPtr,
                    (float*)morphTangPtr,
                    (float*)outPosPtr,
                    (float*)outNormPtr,
                    (float*)outTangPtr);
            }
        }
        else
        {
            Parallel.For(
                0,
                chunkCount,
                new ParallelOptions { MaxDegreeOfParallelism = dop },
                chunk =>
                {
                    int startV = chunk * ParallelSkinningChunkSize;
                    int endV = Math.Min(startV + ParallelSkinningChunkSize, vertexCount);
                    SkinVertexRange(
                        startV,
                        endV,
                        activeBones,
                        useHistory,
                        forceScalar,
                        hasNonUniformOrNegativeBoneScale,
                        (float*)morphPosPtr,
                        (float*)morphNormPtr,
                        (float*)morphTangPtr,
                        (float*)outPosPtr,
                        (float*)outNormPtr,
                        (float*)outTangPtr);
                });
        }
    }

    private void CopyDeformedOutputs(
        int vertexCount,
        Span<float> outPositions,
        Span<float> outNormals,
        Span<float> outTangents,
        bool writePos,
        bool writeNorm,
        bool writeTang)
    {
        for (int v = 0; v < vertexCount; v++)
        {
            ref readonly var d = ref _deformedVertices[v];
            if (writePos)
            {
                int pOff = v * 3;
                outPositions[pOff] = d.Position.X;
                outPositions[pOff + 1] = d.Position.Y;
                outPositions[pOff + 2] = d.Position.Z;
            }
            if (writeNorm)
            {
                int pOff = v * 3;
                outNormals[pOff] = d.Normal.X;
                outNormals[pOff + 1] = d.Normal.Y;
                outNormals[pOff + 2] = d.Normal.Z;
            }
            if (writeTang)
            {
                int tOff = v * 4;
                outTangents[tOff] = d.Tangent.X;
                outTangents[tOff + 1] = d.Tangent.Y;
                outTangents[tOff + 2] = d.Tangent.Z;
                outTangents[tOff + 3] = d.Tangent.W;
            }
        }
    }

    private unsafe void SkinVertexRange(
        int startV,
        int endV,
        int activeBones,
        bool useHistory,
        bool forceScalar,
        bool hasNonUniformOrNegativeBoneScale,
        float* morphedPositions,
        float* morphedNormals,
        float* morphedTangents,
        float* outPositions,
        float* outNormals,
        float* outTangents)
    {
        var spans = _weightTable.Spans;
        var influences = _weightTable.Influences;
        bool useSimd = !forceScalar && Vector128.IsHardwareAccelerated;
        bool useFma = useSimd && Fma.IsSupported;

        for (int v = startV; v < endV; v++)
        {
            int pOff = v * 3;
            int tOff = v * 4;
            ref readonly var rest = ref _restVertices[v];

            Vec3 srcPos = morphedPositions != null
                ? new Vec3(morphedPositions[pOff], morphedPositions[pOff + 1], morphedPositions[pOff + 2])
                : rest.Position;
            Vec3 srcNorm = morphedNormals != null
                ? new Vec3(morphedNormals[pOff], morphedNormals[pOff + 1], morphedNormals[pOff + 2])
                : rest.Normal;
            Vec4 srcTang = morphedTangents != null
                ? new Vec4(morphedTangents[tOff], morphedTangents[tOff + 1], morphedTangents[tOff + 2], morphedTangents[tOff + 3])
                : rest.Tangent;

            Vec3 pos = srcPos;
            Vec3 norm = srcNorm;
            Vec3 tangXyz = new Vec3(srcTang.X, srcTang.Y, srcTang.Z);
            float handedness = float.IsFinite(srcTang.W) && srcTang.W < 0f ? -1f : 1f;

            var span = spans[v];
            if (span.Count > 0 && activeBones > 0)
            {
                int start = (int)span.Offset;
                int count = (int)span.Count;
                if (useSimd)
                {
                    Vector128<float> b0 = Vector128<float>.Zero;
                    Vector128<float> b1 = Vector128<float>.Zero;
                    Vector128<float> b2 = Vector128<float>.Zero;
                    Vector128<float> b3 = Vector128<float>.Zero;
                    float weightSum = 0f;

                    if (count <= 4)
                    {
                        for (int k = 0; k < count; k++)
                        {
                            ref readonly var inf = ref influences[start + k];
                            if (inf.BoneIndex >= (uint)activeBones) continue;
                            ref float matPtr = ref Unsafe.As<Mat4, float>(ref _currentBonePoses[(int)inf.BoneIndex]);
                            var vw = Vector128.Create(inf.Weight);
                            var r0 = Vector128.LoadUnsafe(ref matPtr, 0);
                            var r1 = Vector128.LoadUnsafe(ref matPtr, 4);
                            var r2 = Vector128.LoadUnsafe(ref matPtr, 8);
                            var r3 = Vector128.LoadUnsafe(ref matPtr, 12);
                            if (useFma)
                            {
                                b0 = Fma.MultiplyAdd(r0, vw, b0);
                                b1 = Fma.MultiplyAdd(r1, vw, b1);
                                b2 = Fma.MultiplyAdd(r2, vw, b2);
                                b3 = Fma.MultiplyAdd(r3, vw, b3);
                            }
                            else
                            {
                                b0 += r0 * vw;
                                b1 += r1 * vw;
                                b2 += r2 * vw;
                                b3 += r3 * vw;
                            }
                            weightSum += inf.Weight;
                        }
                    }
                    else
                    {
                        int end = start + count;
                        for (int i = start; i < end; i++)
                        {
                            ref readonly var inf = ref influences[i];
                            if (inf.BoneIndex >= (uint)activeBones) continue;
                            ref float matPtr = ref Unsafe.As<Mat4, float>(ref _currentBonePoses[(int)inf.BoneIndex]);
                            var vw = Vector128.Create(inf.Weight);
                            var r0 = Vector128.LoadUnsafe(ref matPtr, 0);
                            var r1 = Vector128.LoadUnsafe(ref matPtr, 4);
                            var r2 = Vector128.LoadUnsafe(ref matPtr, 8);
                            var r3 = Vector128.LoadUnsafe(ref matPtr, 12);
                            if (useFma)
                            {
                                b0 = Fma.MultiplyAdd(r0, vw, b0);
                                b1 = Fma.MultiplyAdd(r1, vw, b1);
                                b2 = Fma.MultiplyAdd(r2, vw, b2);
                                b3 = Fma.MultiplyAdd(r3, vw, b3);
                            }
                            else
                            {
                                b0 += r0 * vw;
                                b1 += r1 * vw;
                                b2 += r2 * vw;
                                b3 += r3 * vw;
                            }
                            weightSum += inf.Weight;
                        }
                    }

                    if (weightSum > 1e-6f)
                    {
                        var vInvW = Vector128.Create(1f / weightSum);
                        b0 *= vInvW;
                        b1 *= vInvW;
                        b2 *= vInvW;
                        b3 *= vInvW;

                        Vector128<float> vPos = useFma
                            ? Fma.MultiplyAdd(b0, Vector128.Create(srcPos.X),
                                Fma.MultiplyAdd(b1, Vector128.Create(srcPos.Y),
                                    Fma.MultiplyAdd(b2, Vector128.Create(srcPos.Z), b3)))
                            : b0 * srcPos.X + b1 * srcPos.Y + b2 * srcPos.Z + b3;

                        Vector128<float> vTang = useFma
                            ? Fma.MultiplyAdd(b0, Vector128.Create(tangXyz.X),
                                Fma.MultiplyAdd(b1, Vector128.Create(tangXyz.Y), b2 * tangXyz.Z))
                            : b0 * tangXyz.X + b1 * tangXyz.Y + b2 * tangXyz.Z;

                        pos = new Vec3(vPos.GetElement(0), vPos.GetElement(1), vPos.GetElement(2));
                        tangXyz = new Vec3(vTang.GetElement(0), vTang.GetElement(1), vTang.GetElement(2));
                        if (hasNonUniformOrNegativeBoneScale)
                        {
                            var row0 = new Vec3(b0.GetElement(0), b0.GetElement(1), b0.GetElement(2));
                            var row1 = new Vec3(b1.GetElement(0), b1.GetElement(1), b1.GetElement(2));
                            var row2 = new Vec3(b2.GetElement(0), b2.GetElement(1), b2.GetElement(2));
                            var cof0 = Vec3.Cross(row1, row2);
                            var cof1 = Vec3.Cross(row2, row0);
                            var cof2 = Vec3.Cross(row0, row1);
                            float det3 = Vec3.Dot(row0, cof0);
                            if (float.IsFinite(det3) && MathF.Abs(det3) >= 1e-12f)
                            {
                                float invDet = 1f / det3;
                                norm = (cof0 * srcNorm.X + cof1 * srcNorm.Y + cof2 * srcNorm.Z) * invDet;
                                if (det3 < 0f)
                                {
                                    handedness = -handedness;
                                }
                            }
                            else
                            {
                                norm = row0 * srcNorm.X + row1 * srcNorm.Y + row2 * srcNorm.Z;
                            }
                        }
                        else
                        {
                            Vector128<float> vNorm = useFma
                                ? Fma.MultiplyAdd(b0, Vector128.Create(srcNorm.X),
                                    Fma.MultiplyAdd(b1, Vector128.Create(srcNorm.Y), b2 * srcNorm.Z))
                                : b0 * srcNorm.X + b1 * srcNorm.Y + b2 * srcNorm.Z;
                            norm = new Vec3(vNorm.GetElement(0), vNorm.GetElement(1), vNorm.GetElement(2));
                        }
                    }
                }
                else
                {
                    Vec3 row0 = Vec3.Zero;
                    Vec3 row1 = Vec3.Zero;
                    Vec3 row2 = Vec3.Zero;
                    Vec3 row3 = Vec3.Zero;
                    float weightSum = 0f;
                    int end = start + count;
                    for (int i = start; i < end; i++)
                    {
                        ref readonly var inf = ref influences[i];
                        if (inf.BoneIndex >= (uint)activeBones)
                        {
                            continue;
                        }

                        ref readonly var boneMat = ref _currentBonePoses[(int)inf.BoneIndex];
                        float w = inf.Weight;
                        row0 += new Vec3(boneMat.M11, boneMat.M12, boneMat.M13) * w;
                        row1 += new Vec3(boneMat.M21, boneMat.M22, boneMat.M23) * w;
                        row2 += new Vec3(boneMat.M31, boneMat.M32, boneMat.M33) * w;
                        row3 += new Vec3(boneMat.M41, boneMat.M42, boneMat.M43) * w;
                        weightSum += w;
                    }

                    if (weightSum > 1e-6f)
                    {
                        float invW = 1f / weightSum;
                        row0 *= invW;
                        row1 *= invW;
                        row2 *= invW;
                        row3 *= invW;
                        pos = row0 * srcPos.X + row1 * srcPos.Y + row2 * srcPos.Z + row3;
                        tangXyz = row0 * tangXyz.X + row1 * tangXyz.Y + row2 * tangXyz.Z;

                        if (hasNonUniformOrNegativeBoneScale)
                        {
                            var cof0 = Vec3.Cross(row1, row2);
                            var cof1 = Vec3.Cross(row2, row0);
                            var cof2 = Vec3.Cross(row0, row1);
                            float det3 = Vec3.Dot(row0, cof0);
                            if (float.IsFinite(det3) && MathF.Abs(det3) >= 1e-12f)
                            {
                                float invDet = 1f / det3;
                                norm = (cof0 * srcNorm.X + cof1 * srcNorm.Y + cof2 * srcNorm.Z) * invDet;
                                if (det3 < 0f)
                                {
                                    handedness = -handedness;
                                }
                            }
                            else
                            {
                                norm = row0 * srcNorm.X + row1 * srcNorm.Y + row2 * srcNorm.Z;
                            }
                        }
                        else
                        {
                            norm = row0 * srcNorm.X + row1 * srcNorm.Y + row2 * srcNorm.Z;
                        }
                    }
                }
            }

            Vec3 unitNorm;
            Vec3 finalTangXyz;
            if (useSimd)
            {
                var vN = Vector128.Create(norm.X, norm.Y, norm.Z, 0f);
                var nSqVec = vN * vN;
                float nLenSq = nSqVec.GetElement(0) + nSqVec.GetElement(1) + nSqVec.GetElement(2);
                Vector128<float> vUnitN = float.IsFinite(nLenSq) && nLenSq > 1e-12f
                    ? vN * Vector128.Create(1f / MathF.Sqrt(nLenSq))
                    : Vector128.Create(0f, 1f, 0f, 0f);
                unitNorm = new Vec3(vUnitN.GetElement(0), vUnitN.GetElement(1), vUnitN.GetElement(2));

                var vT = Vector128.Create(tangXyz.X, tangXyz.Y, tangXyz.Z, 0f);
                var ntProd = vUnitN * vT;
                float dot = ntProd.GetElement(0) + ntProd.GetElement(1) + ntProd.GetElement(2);
                vT = useFma ? Fma.MultiplyAddNegated(vUnitN, Vector128.Create(dot), vT) : vT - vUnitN * dot;
                var tSqVec = vT * vT;
                float tLenSq = tSqVec.GetElement(0) + tSqVec.GetElement(1) + tSqVec.GetElement(2);
                if (float.IsFinite(tLenSq) && tLenSq > 1e-10f)
                {
                    vT *= Vector128.Create(1f / MathF.Sqrt(tLenSq));
                    finalTangXyz = new Vec3(vT.GetElement(0), vT.GetElement(1), vT.GetElement(2));
                }
                else
                {
                    Scene3DBlendShapes.BuildFallbackOrthogonalTangent(unitNorm.X, unitNorm.Y, unitNorm.Z, out float tx, out float ty, out float tz);
                    finalTangXyz = new Vec3(tx, ty, tz);
                }
            }
            else
            {
                float nLenSq = norm.LengthSquared();
                if (float.IsFinite(nLenSq) && nLenSq > 1e-12f)
                {
                    unitNorm = norm * (1f / MathF.Sqrt(nLenSq));
                }
                else
                {
                    unitNorm = Vec3.UnitY;
                }

                tangXyz -= unitNorm * Vec3.Dot(unitNorm, tangXyz);
                float tLenSq = tangXyz.LengthSquared();
                if (float.IsFinite(tLenSq) && tLenSq > 1e-10f)
                {
                    finalTangXyz = tangXyz * (1f / MathF.Sqrt(tLenSq));
                }
                else
                {
                    Scene3DBlendShapes.BuildFallbackOrthogonalTangent(unitNorm.X, unitNorm.Y, unitNorm.Z, out float tx, out float ty, out float tz);
                    finalTangXyz = new Vec3(tx, ty, tz);
                }
            }

            Vec3 outputNorm = activeBones > 0 ? unitNorm : norm;
            Vec3 prevPos = useHistory ? _previousPositions[v] : pos;
            _previousPositions[v] = pos;
            var finalTang = new Vec4(finalTangXyz, handedness);
            _deformedVertices[v] = new Scene3DGpuDeformedVertex
            {
                Position = pos,
                Normal = unitNorm,
                Tangent = finalTang,
                PreviousPosition = prevPos
            };

            if (outPositions != null)
            {
                outPositions[pOff] = pos.X;
                outPositions[pOff + 1] = pos.Y;
                outPositions[pOff + 2] = pos.Z;
            }
            if (outNormals != null)
            {
                outNormals[pOff] = outputNorm.X;
                outNormals[pOff + 1] = outputNorm.Y;
                outNormals[pOff + 2] = outputNorm.Z;
            }
            if (outTangents != null)
            {
                outTangents[tOff] = finalTang.X;
                outTangents[tOff + 1] = finalTang.Y;
                outTangents[tOff + 2] = finalTang.Z;
                outTangents[tOff + 3] = finalTang.W;
            }
        }
    }

    private void ReleaseGpuBuffers()
    {
        if (_device == null)
        {
            return;
        }

        if (_restVertexBuffer.IsValid) _device.DestroyBuffer(_restVertexBuffer);
        if (_weightSpanBuffer.IsValid) _device.DestroyBuffer(_weightSpanBuffer);
        if (_influenceBuffer.IsValid) _device.DestroyBuffer(_influenceBuffer);
        if (_currentBonePoseBuffer.IsValid) _device.DestroyBuffer(_currentBonePoseBuffer);
        if (_previousBonePoseBuffer.IsValid) _device.DestroyBuffer(_previousBonePoseBuffer);
        if (_deformedVertexBuffer.IsValid) _device.DestroyBuffer(_deformedVertexBuffer);

        _restVertexBuffer = default;
        _weightSpanBuffer = default;
        _influenceBuffer = default;
        _currentBonePoseBuffer = default;
        _previousBonePoseBuffer = default;
        _deformedVertexBuffer = default;
        _device = null;
    }

    private static void EnsurePooledBuffer(ref float[] buffer, int requiredLength)
    {
        if (buffer.Length >= requiredLength)
        {
            return;
        }
        if (buffer.Length > 0)
        {
            ArrayPool<float>.Shared.Return(buffer);
        }
        buffer = ArrayPool<float>.Shared.Rent(requiredLength);
    }

    private void ReturnPooledMorphBuffers()
    {
        if (_lastMorphedPos.Length > 0)
        {
            ArrayPool<float>.Shared.Return(_lastMorphedPos);
            _lastMorphedPos = Array.Empty<float>();
        }
        if (_lastMorphedNorm.Length > 0)
        {
            ArrayPool<float>.Shared.Return(_lastMorphedNorm);
            _lastMorphedNorm = Array.Empty<float>();
        }
        if (_lastMorphedTang.Length > 0)
        {
            ArrayPool<float>.Shared.Return(_lastMorphedTang);
            _lastMorphedTang = Array.Empty<float>();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        ReleaseGpuBuffers();
        ReturnPooledMorphBuffers();
        _disposed = true;
    }
}

internal sealed class Scene3DCameraMotionState
{
    public int CameraId;
    public long CurrentFrameToken;
    public int ViewportX;
    public int ViewportY;
    public int Width;
    public int Height;
    public bool WasOrtho;
    public bool HasValidHistory;
    public bool WasCutThisFrame;
    public int FramesSinceReset;

    public Mat4 CurrentView = Mat4.Identity;
    public Mat4 CurrentProjection = Mat4.Identity;
    public Mat4 CurrentNonJitteredProjection = Mat4.Identity;
    public Mat4 CurrentViewProj = Mat4.Identity;
    public Mat4 CurrentInvViewProj = Mat4.Identity;
    public Mat4 CurrentNonJitteredViewProj = Mat4.Identity;
    public Vec3 CurrentEye;
    public Vec2 CurrentJitterUv;

    public Mat4 PreviousView = Mat4.Identity;
    public Mat4 PreviousProjection = Mat4.Identity;
    public Mat4 PreviousNonJitteredProjection = Mat4.Identity;
    public Mat4 PreviousViewProj = Mat4.Identity;
    public Mat4 PreviousInvViewProj = Mat4.Identity;
    public Mat4 PreviousNonJitteredViewProj = Mat4.Identity;
    public Vec3 PreviousEye;
    public Vec2 PreviousJitterUv;

    public void Reset()
    {
        HasValidHistory = false;
        WasCutThisFrame = true;
        FramesSinceReset = 0;
        ViewportX = 0;
        ViewportY = 0;
        Width = 0;
        Height = 0;
        CurrentJitterUv = Vec2.Zero;
        PreviousJitterUv = Vec2.Zero;
    }
}

internal sealed class Scene3DMotionHistoryTracker
{
    private struct InstanceMotionRecord
    {
        public Mat4 CurrentModel;
        public Mat4 CurrentInverseModel;
        public Mat4 PreviousModel;
        public Mat4 PreviousInverseModel;
        public long LastUpdatedFrameToken;
        public int LastSceneGeneration;
    }

    private readonly Dictionary<int, Scene3DCameraMotionState> _cameras = new();
    private Dictionary<ulong, InstanceMotionRecord> _currentInstances = new();
    private Dictionary<ulong, InstanceMotionRecord> _previousInstances = new();
    private readonly HashSet<int> _activeCycleCameras = new();
    private long _frameToken;
    private int _sceneGeneration = 1;
    private int _activeCameraId;
    private Scene3DCameraMotionState _activeCamera;

    public Scene3DMotionHistoryTracker()
    {
        _activeCamera = new Scene3DCameraMotionState { CameraId = 0 };
        _cameras[0] = _activeCamera;
    }

    public float CameraCutDistanceSquared { get; set; } = float.PositiveInfinity;
    public bool DidSwitchCameraThisFrame { get; private set; }
    public long FrameToken => _frameToken;
    public int SceneGeneration => _sceneGeneration;
    public Scene3DCameraMotionState ActiveCamera => _activeCamera;

    public Scene3DCameraMotionState GetOrCreateCamera(int cameraId)
    {
        if (!_cameras.TryGetValue(cameraId, out var state))
        {
            state = new Scene3DCameraMotionState { CameraId = cameraId };
            _cameras[cameraId] = state;
        }
        return state;
    }

    private static bool AreCameraFrustumsDisjoint(
        Vec3 prevEye,
        in Mat4 prevProj,
        bool prevOrtho,
        Vec3 currEye,
        in Mat4 currProj,
        bool currOrtho)
    {
        float prevRadius = ComputeFrustumBoundingRadius(in prevProj, prevOrtho);
        float currRadius = ComputeFrustumBoundingRadius(in currProj, currOrtho);
        if (!float.IsFinite(prevRadius) || !float.IsFinite(currRadius))
        {
            return false;
        }
        float maxReach = prevRadius + currRadius;
        return Vec3.DistanceSquared(currEye, prevEye) > maxReach * maxReach;
    }

    private static float ComputeFrustumBoundingRadius(in Mat4 proj, bool isOrtho)
    {
        float absM11 = MathF.Abs(proj.M11);
        float absM22 = MathF.Abs(proj.M22);
        if (absM11 <= 1e-6f || absM22 <= 1e-6f)
        {
            return float.PositiveInfinity;
        }
        if (isOrtho)
        {
            float absM33 = MathF.Abs(proj.M33);
            if (absM33 <= 1e-6f)
            {
                return float.PositiveInfinity;
            }
            float halfW = 1f / absM11;
            float halfH = 1f / absM22;
            float depthReach = (1f + MathF.Abs(proj.M43)) / absM33;
            return MathF.Sqrt(halfW * halfW + halfH * halfH + depthReach * depthReach);
        }

        float m34 = proj.M34;
        float absM33p = MathF.Abs(proj.M33);
        float absDenom1 = MathF.Abs(m34 - proj.M33);
        if (absM33p <= 1e-6f || absDenom1 <= 1e-6f)
        {
            return float.PositiveInfinity;
        }
        float z0 = MathF.Abs(proj.M43 / proj.M33);
        float z1 = MathF.Abs(proj.M43 / (m34 - proj.M33));
        float far = MathF.Max(z0, z1);
        if (!float.IsFinite(far) || far <= 0f)
        {
            return float.PositiveInfinity;
        }
        float tanX = 1f / absM11;
        float tanY = 1f / absM22;
        return far * MathF.Sqrt(1f + tanX * tanX + tanY * tanY);
    }

    private static bool HasProjectionDiscontinuity(in Mat4 prev, in Mat4 curr, bool prevOrtho, bool currOrtho)
    {
        if (prevOrtho != currOrtho)
        {
            return true;
        }
        if (MathF.Sign(prev.M34) != MathF.Sign(curr.M34)
            || MathF.Sign(prev.M11) != MathF.Sign(curr.M11)
            || MathF.Sign(prev.M22) != MathF.Sign(curr.M22))
        {
            return true;
        }
        return ComponentJumped(prev.M11, curr.M11)
            || ComponentJumped(prev.M22, curr.M22)
            || ComponentJumped(prev.M33, curr.M33)
            || ComponentJumped(prev.M43, curr.M43)
            || ComponentJumped(prev.M31, curr.M31)
            || ComponentJumped(prev.M32, curr.M32);

        static bool ComponentJumped(float a, float b)
        {
            float scale = MathF.Max(1f, MathF.Max(MathF.Abs(a), MathF.Abs(b)));
            return MathF.Abs(a - b) > 1e-4f * scale;
        }
    }

    private void AdvanceInstanceCycle(int cameraId)
    {
        if (_cameras.Count <= 1 || !_activeCycleCameras.Add(cameraId))
        {
            (_currentInstances, _previousInstances) = (_previousInstances, _currentInstances);
            if (_currentInstances.Count > 0)
            {
                _currentInstances.Clear();
            }
            _activeCycleCameras.Clear();
            _activeCycleCameras.Add(cameraId);
        }
    }

    public Scene3DCameraMotionState BeginCameraFrame(
        int cameraId,
        in Mat4 view,
        in Mat4 nonJitteredProjection,
        in Mat4 jitteredProjection,
        Vec3 eye,
        int width,
        int height,
        Vec2 jitterUv,
        bool forceCut = false)
    {
        _frameToken++;
        DidSwitchCameraThisFrame = _activeCameraId != cameraId;
        _activeCameraId = cameraId;
        var cam = GetOrCreateCamera(cameraId);
        _activeCamera = cam;
        AdvanceInstanceCycle(cameraId);

        bool isOrtho = MathF.Abs(nonJitteredProjection.M44 - 1f) < 1e-4f && MathF.Abs(nonJitteredProjection.M34) < 1e-4f;
        var currentVp = view * jitteredProjection;
        var currentNonJitteredVp = view * nonJitteredProjection;
        var currentInvVp = Mat4.Invert(currentVp, out var inv) ? inv : Mat4.Identity;

        bool resized = cam.Width != width || cam.Height != height;
        bool projChanged = cam.HasValidHistory
            && HasProjectionDiscontinuity(in cam.CurrentNonJitteredProjection, in nonJitteredProjection, cam.WasOrtho, isOrtho);
        bool explicitTeleport = cam.HasValidHistory
            && float.IsFinite(CameraCutDistanceSquared)
            && Vec3.DistanceSquared(eye, cam.CurrentEye) > CameraCutDistanceSquared;
        bool frustumsDisjoint = cam.HasValidHistory
            && AreCameraFrustumsDisjoint(cam.CurrentEye, in cam.CurrentNonJitteredProjection, cam.WasOrtho, eye, in nonJitteredProjection, isOrtho);
        bool teleported = explicitTeleport || frustumsDisjoint;
        bool cut = forceCut || !cam.HasValidHistory || resized || projChanged || teleported;

        if (cut)
        {
            cam.PreviousView = view;
            cam.PreviousProjection = jitteredProjection;
            cam.PreviousNonJitteredProjection = nonJitteredProjection;
            cam.PreviousViewProj = currentVp;
            cam.PreviousInvViewProj = currentInvVp;
            cam.PreviousNonJitteredViewProj = currentNonJitteredVp;
            cam.PreviousEye = eye;
            cam.PreviousJitterUv = jitterUv;
            cam.FramesSinceReset = 0;
            cam.WasCutThisFrame = true;
        }
        else
        {
            cam.PreviousView = cam.CurrentView;
            cam.PreviousProjection = cam.CurrentProjection;
            cam.PreviousNonJitteredProjection = cam.CurrentNonJitteredProjection;
            cam.PreviousViewProj = cam.CurrentViewProj;
            cam.PreviousInvViewProj = cam.CurrentInvViewProj;
            cam.PreviousNonJitteredViewProj = cam.CurrentNonJitteredViewProj;
            cam.PreviousEye = cam.CurrentEye;
            cam.PreviousJitterUv = cam.CurrentJitterUv;
            cam.FramesSinceReset++;
            cam.WasCutThisFrame = false;
        }

        cam.CurrentFrameToken = _frameToken;
        cam.Width = width;
        cam.Height = height;
        cam.WasOrtho = isOrtho;
        cam.CurrentView = view;
        cam.CurrentProjection = jitteredProjection;
        cam.CurrentNonJitteredProjection = nonJitteredProjection;
        cam.CurrentViewProj = currentVp;
        cam.CurrentInvViewProj = currentInvVp;
        cam.CurrentNonJitteredViewProj = currentNonJitteredVp;
        cam.CurrentEye = eye;
        cam.CurrentJitterUv = jitterUv;
        cam.HasValidHistory = true;

        return cam;
    }

    public void ResolveInstancePreviousMatrices(
        ulong instanceKey,
        in Mat4 currentModel,
        in Mat4 currentInverseModel,
        out Mat4 previousModel,
        out Mat4 previousInverseModel)
    {
        if (instanceKey == 0)
        {
            previousModel = currentModel;
            previousInverseModel = currentInverseModel;
            return;
        }

        bool cameraCut = _activeCamera.WasCutThisFrame;
        if (_currentInstances.TryGetValue(instanceKey, out var cur) && cur.LastSceneGeneration == _sceneGeneration)
        {
            if (cameraCut)
            {
                previousModel = currentModel;
                previousInverseModel = currentInverseModel;
                return;
            }
            previousModel = cur.PreviousModel;
            previousInverseModel = cur.PreviousInverseModel;
            return;
        }

        if (!cameraCut
            && _previousInstances.TryGetValue(instanceKey, out var prev)
            && prev.LastSceneGeneration == _sceneGeneration)
        {
            var rec = new InstanceMotionRecord
            {
                CurrentModel = currentModel,
                CurrentInverseModel = currentInverseModel,
                PreviousModel = prev.CurrentModel,
                PreviousInverseModel = prev.CurrentInverseModel,
                LastUpdatedFrameToken = _frameToken,
                LastSceneGeneration = _sceneGeneration
            };
            _currentInstances[instanceKey] = rec;
            previousModel = rec.PreviousModel;
            previousInverseModel = rec.PreviousInverseModel;
            return;
        }

        _currentInstances[instanceKey] = new InstanceMotionRecord
        {
            CurrentModel = currentModel,
            CurrentInverseModel = currentInverseModel,
            PreviousModel = currentModel,
            PreviousInverseModel = currentInverseModel,
            LastUpdatedFrameToken = _frameToken,
            LastSceneGeneration = _sceneGeneration
        };
        previousModel = currentModel;
        previousInverseModel = currentInverseModel;
    }

    public void NotifyCameraCut(int? cameraId = null)
    {
        if (cameraId.HasValue)
        {
            if (_cameras.TryGetValue(cameraId.Value, out var cam))
            {
                cam.Reset();
            }
            if (_cameras.Count <= 1)
            {
                _currentInstances.Clear();
                _previousInstances.Clear();
                _activeCycleCameras.Clear();
            }
            return;
        }

        foreach (var cam in _cameras.Values)
        {
            cam.Reset();
        }
        _currentInstances.Clear();
        _previousInstances.Clear();
        _activeCycleCameras.Clear();
    }

    public void NotifySceneSwap()
    {
        _sceneGeneration++;
        _currentInstances.Clear();
        _previousInstances.Clear();
        _activeCycleCameras.Clear();
        _activeCameraId = 0;
        DidSwitchCameraThisFrame = false;
        NotifyCameraCut(cameraId: null);
    }

    public void NotifyViewportResize(int cameraId, int width, int height) =>
        NotifyViewportResize(cameraId, 0, 0, width, height);

    public void NotifyViewportResize(int cameraId, int x, int y, int width, int height)
    {
        if (cameraId < 0)
        {
            foreach (var c in _cameras.Values)
            {
                if (c.ViewportX != x || c.ViewportY != y || c.Width != width || c.Height != height)
                {
                    c.Reset();
                    c.ViewportX = x;
                    c.ViewportY = y;
                }
            }
            return;
        }
        var cam = GetOrCreateCamera(cameraId);
        if (cam.ViewportX != x || cam.ViewportY != y || cam.Width != width || cam.Height != height)
        {
            cam.Reset();
            cam.ViewportX = x;
            cam.ViewportY = y;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong ComputeStableInstanceKey(string? sourceFileName, long gameObjectPathId, int fallbackItemIndex)
    {
        ulong h = 14695981039346656037UL;
        if (gameObjectPathId != 0)
        {
            if (!string.IsNullOrEmpty(sourceFileName))
            {
                for (int i = 0; i < sourceFileName.Length; i++)
                {
                    h = (h ^ sourceFileName[i]) * 1099511628211UL;
                }
            }
            h = (h ^ 1UL) * 1099511628211UL;
            h = (h ^ (ulong)gameObjectPathId) * 1099511628211UL;
        }
        else
        {
            h = (h ^ 2UL) * 1099511628211UL;
            h = (h ^ (uint)fallbackItemIndex) * 1099511628211UL;
        }
        return h == 0 ? 1UL : h;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong ComputeInstanceKey(int meshIndex, long gameObjectPathId, int subMeshOrItemIndex)
    {
        ulong h = 14695981039346656037UL;
        h = (h ^ (uint)meshIndex) * 1099511628211UL;
        h = (h ^ (ulong)gameObjectPathId) * 1099511628211UL;
        h = (h ^ (uint)subMeshOrItemIndex) * 1099511628211UL;
        return h == 0 ? 1UL : h;
    }
}
