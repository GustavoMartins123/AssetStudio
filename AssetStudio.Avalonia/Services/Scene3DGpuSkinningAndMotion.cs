#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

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
    private bool _disposed;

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

    public void EvaluateAndUpload(
        ReadOnlySpan<Mat4> boneMatrices,
        ReadOnlySpan<float> morphedPositions,
        ReadOnlySpan<float> morphedNormals,
        ReadOnlySpan<float> morphedTangents,
        Span<float> outPositions,
        Span<float> outNormals,
        Span<float> outTangents,
        bool resetHistory = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        int activeBones = boneMatrices.Length;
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

        if (!resetHistory && _hasPreviousPose)
        {
            _currentBonePoses.AsSpan().CopyTo(_previousBonePoses);
        }

        if (activeBones > 0)
        {
            boneMatrices.CopyTo(_currentBonePoses);
        }

        if (resetHistory || !_hasPreviousPose)
        {
            _currentBonePoses.AsSpan().CopyTo(_previousBonePoses);
        }

        int vertexCount = _weightTable.VertexCount;
        var spans = _weightTable.Spans;
        var influences = _weightTable.Influences;
        bool hasMorphedPos = morphedPositions.Length >= vertexCount * 3;
        bool hasMorphedNorm = morphedNormals.Length >= vertexCount * 3;
        bool hasMorphedTang = morphedTangents.Length >= vertexCount * 4;
        bool writePos = outPositions.Length >= vertexCount * 3;
        bool writeNorm = outNormals.Length >= vertexCount * 3;
        bool writeTang = outTangents.Length >= vertexCount * 4;

        for (int v = 0; v < vertexCount; v++)
        {
            int pOff = v * 3;
            int tOff = v * 4;
            ref readonly var rest = ref _restVertices[v];

            Vec3 srcPos = hasMorphedPos
                ? new Vec3(morphedPositions[pOff], morphedPositions[pOff + 1], morphedPositions[pOff + 2])
                : rest.Position;
            Vec3 srcNorm = hasMorphedNorm
                ? new Vec3(morphedNormals[pOff], morphedNormals[pOff + 1], morphedNormals[pOff + 2])
                : rest.Normal;
            Vec4 srcTang = hasMorphedTang
                ? new Vec4(morphedTangents[tOff], morphedTangents[tOff + 1], morphedTangents[tOff + 2], morphedTangents[tOff + 3])
                : rest.Tangent;

            Vec3 pos = srcPos;
            Vec3 norm = srcNorm;
            Vec3 tangXyz = new Vec3(srcTang.X, srcTang.Y, srcTang.Z);
            float handedness = float.IsFinite(srcTang.W) && srcTang.W < 0f ? -1f : 1f;

            var span = spans[v];
            if (span.Count > 0 && activeBones > 0)
            {
                Vec3 accPos = Vec3.Zero;
                Vec3 accNorm = Vec3.Zero;
                Vec3 accTang = Vec3.Zero;
                float weightSum = 0f;
                int start = (int)span.Offset;
                int end = start + (int)span.Count;
                for (int i = start; i < end; i++)
                {
                    ref readonly var inf = ref influences[i];
                    if (inf.BoneIndex >= (uint)activeBones)
                    {
                        continue;
                    }

                    ref readonly var boneMat = ref _currentBonePoses[(int)inf.BoneIndex];
                    float w = inf.Weight;
                    accPos += Vec3.Transform(srcPos, boneMat) * w;
                    accNorm += Vec3.TransformNormal(srcNorm, boneMat) * w;
                    accTang += Vec3.TransformNormal(tangXyz, boneMat) * w;
                    weightSum += w;
                }

                if (weightSum > 1e-6f)
                {
                    float invW = 1f / weightSum;
                    pos = accPos * invW;
                    norm = accNorm;
                    tangXyz = accTang;
                }
            }

            Vec3 unitNorm = norm;
            float nLenSq = norm.LengthSquared();
            if (float.IsFinite(nLenSq) && nLenSq > 1e-12f)
            {
                unitNorm = norm * (1f / MathF.Sqrt(nLenSq));
            }
            else
            {
                unitNorm = Vec3.UnitY;
            }
            Vec3 outputNorm = activeBones > 0 ? unitNorm : norm;

            // Gram-Schmidt re-orthogonalization against deformed unit normal preserving tangent.W handedness.
            tangXyz -= unitNorm * Vec3.Dot(unitNorm, tangXyz);
            float tLenSq = tangXyz.LengthSquared();
            if (float.IsFinite(tLenSq) && tLenSq > 1e-10f)
            {
                tangXyz *= 1f / MathF.Sqrt(tLenSq);
            }
            else
            {
                Scene3DBlendShapes.BuildFallbackOrthogonalTangent(unitNorm.X, unitNorm.Y, unitNorm.Z, out float tx, out float ty, out float tz);
                tangXyz = new Vec3(tx, ty, tz);
            }

            Vec3 prevPos = (!resetHistory && _hasPreviousPose) ? _previousPositions[v] : pos;
            _previousPositions[v] = pos;
            var finalTang = new Vec4(tangXyz, handedness);
            _deformedVertices[v] = new Scene3DGpuDeformedVertex
            {
                Position = pos,
                Normal = unitNorm,
                Tangent = finalTang,
                PreviousPosition = prevPos
            };

            if (writePos)
            {
                outPositions[pOff] = pos.X;
                outPositions[pOff + 1] = pos.Y;
                outPositions[pOff + 2] = pos.Z;
            }
            if (writeNorm)
            {
                outNormals[pOff] = outputNorm.X;
                outNormals[pOff + 1] = outputNorm.Y;
                outNormals[pOff + 2] = outputNorm.Z;
            }
            if (writeTang)
            {
                outTangents[tOff] = finalTang.X;
                outTangents[tOff + 1] = finalTang.Y;
                outTangents[tOff + 2] = finalTang.Z;
                outTangents[tOff + 3] = finalTang.W;
            }
        }

        _hasPreviousPose = true;

        if (_device != null && _deformedVertexBuffer.IsValid)
        {
            _device.UpdateBuffer<Mat4>(_currentBonePoseBuffer, _currentBonePoses);
            _device.UpdateBuffer<Mat4>(_previousBonePoseBuffer, _previousBonePoses);
            _device.UpdateBuffer<Scene3DGpuDeformedVertex>(_deformedVertexBuffer, _deformedVertices);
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

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        ReleaseGpuBuffers();
        _disposed = true;
    }
}

internal sealed class Scene3DCameraMotionState
{
    public int CameraId;
    public long CurrentFrameToken;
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
        Width = 0;
        Height = 0;
        CurrentJitterUv = Vec2.Zero;
        PreviousJitterUv = Vec2.Zero;
    }
}

internal sealed class Scene3DMotionHistoryTracker
{
    private const float DefaultCameraCutDistanceSquared = 10_000f; // 100 units teleport threshold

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
    private readonly Dictionary<ulong, InstanceMotionRecord> _instances = new();
    private long _frameToken;
    private int _sceneGeneration = 1;
    private int _activeCameraId;
    private Scene3DCameraMotionState _activeCamera;

    public Scene3DMotionHistoryTracker()
    {
        _activeCamera = new Scene3DCameraMotionState { CameraId = 0 };
        _cameras[0] = _activeCamera;
    }

    public float CameraCutDistanceSquared { get; set; } = DefaultCameraCutDistanceSquared;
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
        _activeCameraId = cameraId;
        var cam = GetOrCreateCamera(cameraId);
        _activeCamera = cam;

        bool isOrtho = MathF.Abs(nonJitteredProjection.M44 - 1f) < 1e-4f && MathF.Abs(nonJitteredProjection.M34) < 1e-4f;
        var currentVp = view * jitteredProjection;
        var currentNonJitteredVp = view * nonJitteredProjection;
        var currentInvVp = Mat4.Invert(currentVp, out var inv) ? inv : Mat4.Identity;

        bool resized = cam.Width != width || cam.Height != height;
        bool projChanged = cam.WasOrtho != isOrtho;
        bool teleported = cam.HasValidHistory && Vec3.DistanceSquared(eye, cam.CurrentEye) > CameraCutDistanceSquared;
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
        ref var rec = ref CollectionsMarshal.GetValueRefOrAddDefault(_instances, instanceKey, out bool existed);
        if (!existed || rec.LastSceneGeneration != _sceneGeneration || cameraCut)
        {
            rec.CurrentModel = currentModel;
            rec.CurrentInverseModel = currentInverseModel;
            rec.PreviousModel = currentModel;
            rec.PreviousInverseModel = currentInverseModel;
            rec.LastUpdatedFrameToken = _frameToken;
            rec.LastSceneGeneration = _sceneGeneration;
            previousModel = currentModel;
            previousInverseModel = currentInverseModel;
            return;
        }

        if (rec.LastUpdatedFrameToken != _frameToken)
        {
            // First access for this instance in this frame: advance history once.
            rec.PreviousModel = rec.CurrentModel;
            rec.PreviousInverseModel = rec.CurrentInverseModel;
            rec.CurrentModel = currentModel;
            rec.CurrentInverseModel = currentInverseModel;
            rec.LastUpdatedFrameToken = _frameToken;
        }

        previousModel = rec.PreviousModel;
        previousInverseModel = rec.PreviousInverseModel;
    }

    public void NotifyCameraCut(int? cameraId = null)
    {
        if (cameraId.HasValue)
        {
            if (_cameras.TryGetValue(cameraId.Value, out var cam))
            {
                cam.Reset();
            }
            return;
        }

        foreach (var cam in _cameras.Values)
        {
            cam.Reset();
        }
    }

    public void NotifySceneSwap()
    {
        _sceneGeneration++;
        _instances.Clear();
        NotifyCameraCut(cameraId: null);
    }

    public void NotifyViewportResize(int cameraId, int width, int height)
    {
        var cam = GetOrCreateCamera(cameraId);
        if (cam.Width != width || cam.Height != height)
        {
            cam.Reset();
        }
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
