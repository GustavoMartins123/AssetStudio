#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace AssetStudio.Avalonia.Services;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Quaternion = System.Numerics.Quaternion;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

public enum Scene3DWalkAvatarMode
{
    Character = 0,
    Capsule = 1,
    CustomGlb = 2
}

public enum WalkCharacterShadingMode
{
    Toon = 0,
    Pbr = 1
}

public enum WalkCharacterMaterialRegion
{
    Default = 0,
    FaceSkin = 1,
    Eyes = 2,
    Hair = 3
}

public readonly record struct WalkCharacterDrawBatch(
    int IndexOffset,
    int IndexCount,
    int MaterialIndex);

public readonly record struct WalkCharacterMaterial(
    string Name,
    Vector4 BaseColorFactor,
    float MetallicFactor,
    float RoughnessFactor,
    int BaseColorImageIndex,
    int MetallicRoughnessImageIndex,
    int NormalImageIndex,
    bool DoubleSided,
    WalkCharacterMaterialRegion Region = WalkCharacterMaterialRegion.Default,
    int AlphaMode = 0,
    float AlphaCutoff = 0.5f);

public sealed class WalkCharacterImageData
{
    public WalkCharacterImageData(string name, string mimeType, byte[] encodedBytes)
    {
        Name = name;
        MimeType = mimeType;
        EncodedBytes = encodedBytes;
    }

    public string Name { get; }
    public string MimeType { get; }
    public byte[] EncodedBytes { get; private set; }

    public void ReleaseEncodedBytes()
    {
        EncodedBytes = Array.Empty<byte>();
    }
}

public sealed class WalkCharacterJointTrack
{
    public WalkCharacterJointTrack(
        int jointIndex,
        float[]? translationTimes,
        Vector3[]? translations,
        float[]? rotationTimes,
        Quaternion[]? rotations,
        float[]? scaleTimes,
        Vector3[]? scales)
    {
        JointIndex = jointIndex;
        TranslationTimes = translationTimes;
        Translations = translations;
        RotationTimes = rotationTimes;
        Rotations = rotations;
        ScaleTimes = scaleTimes;
        Scales = scales;
    }

    public int JointIndex { get; }
    public float[]? TranslationTimes { get; }
    public Vector3[]? Translations { get; }
    public float[]? RotationTimes { get; }
    public Quaternion[]? Rotations { get; }
    public float[]? ScaleTimes { get; }
    public Vector3[]? Scales { get; }
}

public readonly record struct WalkCharacterMorphDelta(
    uint VertexIndex,
    Vector3 PositionDelta,
    Vector3 NormalDelta);

public sealed class WalkCharacterMorphTarget
{
    public WalkCharacterMorphTarget(string name, int meshIndex, WalkCharacterMorphDelta[] deltas)
    {
        Name = name;
        MeshIndex = meshIndex;
        Deltas = deltas;
    }

    public string Name { get; }
    public int MeshIndex { get; }
    public WalkCharacterMorphDelta[] Deltas { get; }
}

public sealed class WalkCharacterMorphWeightTrack
{
    public WalkCharacterMorphWeightTrack(int targetOffset, int targetCount, float[] times, float[] weightsFlat)
    {
        TargetOffset = targetOffset;
        TargetCount = targetCount;
        Times = times;
        WeightsFlat = weightsFlat;
    }

    public int TargetOffset { get; }
    public int TargetCount { get; }
    public float[] Times { get; }
    public float[] WeightsFlat { get; }
}

public sealed class WalkCharacterAnimationClip
{
    public WalkCharacterAnimationClip(
        string name,
        float durationSeconds,
        WalkCharacterJointTrack?[] tracksByJoint,
        WalkCharacterMorphWeightTrack[]? morphWeightTracks = null)
    {
        Name = name;
        DurationSeconds = durationSeconds;
        TracksByJoint = tracksByJoint;
        MorphWeightTracks = morphWeightTracks ?? Array.Empty<WalkCharacterMorphWeightTrack>();
    }

    public string Name { get; }
    public float DurationSeconds { get; }
    public WalkCharacterJointTrack?[] TracksByJoint { get; }
    public WalkCharacterMorphWeightTrack[] MorphWeightTracks { get; }
}

public readonly record struct WalkCharacterHumanoidRig(
    int RootJoint,
    int PelvisJoint,
    int SpineJoint,
    int LeftThighJoint,
    int LeftShinJoint,
    int LeftFootJoint,
    int LeftToeJoint,
    int RightThighJoint,
    int RightShinJoint,
    int RightFootJoint,
    int RightToeJoint,
    float LeftThighLength,
    float LeftShinLength,
    float RightThighLength,
    float RightShinLength,
    float LeftFootRestAnkleHeight,
    float RightFootRestAnkleHeight,
    float CharacterHeight)
{
    public bool HasValidLegs =>
        PelvisJoint >= 0
        && LeftThighJoint >= 0 && LeftShinJoint >= 0 && LeftFootJoint >= 0
        && RightThighJoint >= 0 && RightShinJoint >= 0 && RightFootJoint >= 0
        && LeftThighLength > 0.05f && LeftShinLength > 0.05f
        && RightThighLength > 0.05f && RightShinLength > 0.05f;
}

/// <summary>
/// Memory-less streaming glTF 2.0 (.glb) skinned character loader for Scene 3D Walk Mode.
/// Loads vertex/index/image data lazily on demand and releases CPU geometry and encoded textures
/// immediately after GPU upload, retaining only the lightweight skeleton and keyframe tracks while active.
/// </summary>
public sealed class Scene3DWalkCharacterAsset : IDisposable
{
    /// <summary>
    /// Interleaved GPU vertex stride in floats:
    /// pos(3) + normal(3) + uv(2) + joints(4) + weights(4) + smoothNormal(3) = 19 floats (76 bytes).
    /// </summary>
    public const int VertexFloatStride = 19;

    private float[] _interleavedVertices;
    private uint[] _indices;
    private WalkCharacterDrawBatch[] _batches;
    private Vector3[] _batchLocalCentroids;
    private WalkCharacterMaterial[] _materials;
    private WalkCharacterImageData[] _images;

    private string[] _jointNames;
    private int[] _jointParents;
    private int[] _jointEvaluationOrder;
    private Vector3[] _restTranslations;
    private Quaternion[] _restRotations;
    private Vector3[] _restScales;
    private Matrix4x4[] _inverseBindMatrices;
    private int[] _skinSourceJoints;
    private WalkCharacterMorphTarget[] _morphTargets;
    private float[] _defaultMorphWeights;
    private Vector3[] _morphBasePositions;
    private Vector3[] _morphBaseNormals;
    private Vector3[] _morphBaseSmoothNormals;
    private Dictionary<string, WalkCharacterAnimationClip> _animations;
    private bool _disposed;

    public string SourcePath { get; }
    public bool IsSkinned { get; }
    public int SkinCount { get; }
    public int VertexCount { get; private set; }
    public int IndexCount { get; private set; }
    public int JointCount { get; private set; }
    public int SkinMatrixCount { get; private set; }
    public int MorphTargetCount => _morphTargets.Length;
    public bool HasMorphTargets => _morphTargets.Length > 0 && _morphBasePositions.Length > 0;
    public Vector3 BoundsMin { get; }
    public Vector3 BoundsMax { get; }
    public float NormalizationScale { get; private set; } = 1f;
    public float GroundShiftY { get; private set; }
    public Vector3 NormalizedBoundsMin { get; private set; }
    public Vector3 NormalizedBoundsMax { get; private set; }
    public Matrix4x4 LocalNormalizationMatrix { get; private set; } = Matrix4x4.Identity;
    public WalkCharacterHumanoidRig HumanoidRig { get; }
    public bool HasCpuGeometry => !_disposed && _interleavedVertices.Length > 0 && _indices.Length > 0;
    public bool IsDisposed => _disposed;

    public ReadOnlySpan<float> InterleavedVertices => _interleavedVertices;
    public ReadOnlySpan<uint> Indices => _indices;
    public ReadOnlySpan<WalkCharacterDrawBatch> DrawBatches => _batches;
    public ReadOnlySpan<Vector3> BatchLocalCentroids => _batchLocalCentroids;
    public ReadOnlySpan<WalkCharacterMaterial> Materials => _materials;
    public IReadOnlyList<WalkCharacterImageData> Images => _images;

    public ReadOnlySpan<string> JointNames => _jointNames;
    public ReadOnlySpan<int> JointParents => _jointParents;
    public ReadOnlySpan<int> JointEvaluationOrder => _jointEvaluationOrder;
    public ReadOnlySpan<Vector3> RestTranslations => _restTranslations;
    public ReadOnlySpan<Quaternion> RestRotations => _restRotations;
    public ReadOnlySpan<Vector3> RestScales => _restScales;
    public ReadOnlySpan<Matrix4x4> InverseBindMatrices => _inverseBindMatrices;
    public ReadOnlySpan<int> SkinSourceJoints => _skinSourceJoints;
    public IReadOnlyList<WalkCharacterMorphTarget> MorphTargets => _morphTargets;
    public ReadOnlySpan<float> DefaultMorphWeights => _defaultMorphWeights;
    public IReadOnlyDictionary<string, WalkCharacterAnimationClip> Animations => _animations;

    public long EstimatedRetainedCpuBytes
    {
        get
        {
            if (_disposed)
            {
                return 0L;
            }

            long total = (long)_interleavedVertices.Length * sizeof(float)
                + (long)_indices.Length * sizeof(uint)
                + (long)_batchLocalCentroids.Length * 12
                + (long)_jointParents.Length * (sizeof(int) * 2 + 12 + 16 + 12)
                + (long)_inverseBindMatrices.Length * (64 + sizeof(int))
                + (long)_morphBasePositions.Length * 36
                + (long)_defaultMorphWeights.Length * sizeof(float);

            for (int i = 0; i < _morphTargets.Length; i++)
            {
                total += (long)_morphTargets[i].Deltas.Length * (sizeof(uint) + 24);
            }

            for (int i = 0; i < _images.Length; i++)
            {
                total += _images[i].EncodedBytes.Length;
            }

            foreach (var clip in _animations.Values)
            {
                var tracks = clip.TracksByJoint;
                for (int j = 0; j < tracks.Length; j++)
                {
                    var tr = tracks[j];
                    if (tr == null) continue;
                    if (tr.TranslationTimes != null) total += (long)tr.TranslationTimes.Length * sizeof(float);
                    if (tr.Translations != null) total += (long)tr.Translations.Length * 12;
                    if (tr.RotationTimes != null) total += (long)tr.RotationTimes.Length * sizeof(float);
                    if (tr.Rotations != null) total += (long)tr.Rotations.Length * 16;
                    if (tr.ScaleTimes != null) total += (long)tr.ScaleTimes.Length * sizeof(float);
                    if (tr.Scales != null) total += (long)tr.Scales.Length * 12;
                }
                for (int m = 0; m < clip.MorphWeightTracks.Length; m++)
                {
                    var mt = clip.MorphWeightTracks[m];
                    total += (long)mt.Times.Length * sizeof(float) + (long)mt.WeightsFlat.Length * sizeof(float);
                }
            }

            return total;
        }
    }

    private Scene3DWalkCharacterAsset(
        string sourcePath,
        bool isSkinned,
        int skinCount,
        float[] interleavedVertices,
        uint[] indices,
        WalkCharacterDrawBatch[] batches,
        Vector3[] batchLocalCentroids,
        WalkCharacterMaterial[] materials,
        WalkCharacterImageData[] images,
        string[] jointNames,
        int[] jointParents,
        int[] jointEvaluationOrder,
        Vector3[] restTranslations,
        Quaternion[] restRotations,
        Vector3[] restScales,
        Matrix4x4[] inverseBindMatrices,
        int[] skinSourceJoints,
        WalkCharacterMorphTarget[] morphTargets,
        float[] defaultMorphWeights,
        Vector3[] morphBasePositions,
        Vector3[] morphBaseNormals,
        Vector3[] morphBaseSmoothNormals,
        Dictionary<string, WalkCharacterAnimationClip> animations,
        Vector3 boundsMin,
        Vector3 boundsMax,
        WalkCharacterHumanoidRig humanoidRig)
    {
        SourcePath = sourcePath;
        IsSkinned = isSkinned;
        SkinCount = skinCount;
        _interleavedVertices = interleavedVertices;
        _indices = indices;
        _batches = batches;
        _batchLocalCentroids = batchLocalCentroids;
        _materials = materials;
        _images = images;
        _jointNames = jointNames;
        _jointParents = jointParents;
        _jointEvaluationOrder = jointEvaluationOrder;
        _restTranslations = restTranslations;
        _restRotations = restRotations;
        _restScales = restScales;
        _inverseBindMatrices = inverseBindMatrices;
        _skinSourceJoints = skinSourceJoints;
        _morphTargets = morphTargets;
        _defaultMorphWeights = defaultMorphWeights;
        _morphBasePositions = morphBasePositions;
        _morphBaseNormals = morphBaseNormals;
        _morphBaseSmoothNormals = morphBaseSmoothNormals;
        _animations = animations;
        VertexCount = interleavedVertices.Length / VertexFloatStride;
        IndexCount = indices.Length;
        JointCount = jointNames.Length;
        SkinMatrixCount = inverseBindMatrices.Length;
        BoundsMin = boundsMin;
        BoundsMax = boundsMax;
        NormalizedBoundsMin = boundsMin;
        NormalizedBoundsMax = boundsMax;
        HumanoidRig = humanoidRig;
    }

    public void ApplyMorphWeightsToPositionsAndNormals(
        ReadOnlySpan<float> weights,
        Span<Vector3> outPositions,
        Span<Vector3> outNormals,
        Span<Vector3> outSmoothNormals)
    {
        int count = _morphBasePositions.Length;
        if (count == 0 || outPositions.Length < count || outNormals.Length < count || outSmoothNormals.Length < count)
        {
            return;
        }

        _morphBasePositions.AsSpan(0, count).CopyTo(outPositions);
        _morphBaseNormals.AsSpan(0, count).CopyTo(outNormals);
        _morphBaseSmoothNormals.AsSpan(0, count).CopyTo(outSmoothNormals);

        int targetCount = Math.Min(weights.Length, _morphTargets.Length);
        for (int t = 0; t < targetCount; t++)
        {
            float w = weights[t];
            if (!float.IsFinite(w) || MathF.Abs(w) <= 1e-6f)
            {
                continue;
            }
            var deltas = _morphTargets[t].Deltas;
            for (int d = 0; d < deltas.Length; d++)
            {
                ref readonly var delta = ref deltas[d];
                int vi = (int)delta.VertexIndex;
                if ((uint)vi >= (uint)count)
                {
                    continue;
                }
                outPositions[vi] += delta.PositionDelta * w;
                outNormals[vi] += delta.NormalDelta * w;
                outSmoothNormals[vi] += delta.NormalDelta * w;
            }
        }
    }

    internal void ApplyMorphWeightsToWalkAvatarVertices(
        ReadOnlySpan<float> weights,
        Span<WalkAvatarVertex> vertices,
        bool mirrorX)
    {
        int count = _morphBasePositions.Length;
        if (count == 0 || vertices.Length < count)
        {
            return;
        }

        float sx = mirrorX ? -1f : 1f;
        for (int i = 0; i < count; i++)
        {
            var p = _morphBasePositions[i];
            var n = _morphBaseNormals[i];
            var sn = _morphBaseSmoothNormals[i];
            var v = vertices[i];
            vertices[i] = v with
            {
                Position = new Vector4(p.X * sx, p.Y, p.Z, 1f),
                Normal = new Vector4(n.X * sx, n.Y, n.Z, 0f),
                SmoothNormal = new Vector4(sn.X * sx, sn.Y, sn.Z, 1f)
            };
        }

        int targetCount = Math.Min(weights.Length, _morphTargets.Length);
        for (int t = 0; t < targetCount; t++)
        {
            float w = weights[t];
            if (!float.IsFinite(w) || MathF.Abs(w) <= 1e-6f)
            {
                continue;
            }
            var deltas = _morphTargets[t].Deltas;
            for (int d = 0; d < deltas.Length; d++)
            {
                ref readonly var delta = ref deltas[d];
                int vi = (int)delta.VertexIndex;
                if ((uint)vi >= (uint)count)
                {
                    continue;
                }
                var v = vertices[vi];
                var dp = delta.PositionDelta * w;
                var dn = delta.NormalDelta * w;
                vertices[vi] = v with
                {
                    Position = new Vector4(v.Position.X + dp.X * sx, v.Position.Y + dp.Y, v.Position.Z + dp.Z, 1f),
                    Normal = new Vector4(v.Normal.X + dn.X * sx, v.Normal.Y + dn.Y, v.Normal.Z + dn.Z, 0f),
                    SmoothNormal = new Vector4(v.SmoothNormal.X + dn.X * sx, v.SmoothNormal.Y + dn.Y, v.SmoothNormal.Z + dn.Z, 1f)
                };
            }
        }

        for (int i = 0; i < count; i++)
        {
            var v = vertices[i];
            var n = new Vector3(v.Normal.X, v.Normal.Y, v.Normal.Z);
            float nLen = n.LengthSquared();
            n = nLen > 1e-10f ? n / MathF.Sqrt(nLen) : Vector3.UnitY;
            var sn = new Vector3(v.SmoothNormal.X, v.SmoothNormal.Y, v.SmoothNormal.Z);
            float snLen = sn.LengthSquared();
            sn = snLen > 1e-10f ? sn / MathF.Sqrt(snLen) : n;
            vertices[i] = v with
            {
                Normal = new Vector4(n, 0f),
                SmoothNormal = new Vector4(sn, 1f)
            };
        }
    }

    /// <summary>
    /// Normalizes the asset's bounding height to <paramref name="targetHeight"/> and shifts
    /// local <see cref="BoundsMin"/>.Y to 0 so arbitrary custom .glb avatars stand flush on the ground.
    /// </summary>
    public void NormalizeToHeight(float targetHeight)
    {
        float minY = float.IsFinite(BoundsMin.Y) ? BoundsMin.Y : 0f;
        float maxY = float.IsFinite(BoundsMax.Y) ? BoundsMax.Y : minY;
        float sourceHeight = maxY - minY;
        float scale = (float.IsFinite(sourceHeight) && sourceHeight > 1e-4f
            && float.IsFinite(targetHeight) && targetHeight > 0.05f)
            ? (targetHeight / sourceHeight)
            : 1f;
        float shiftY = -minY;

        NormalizationScale = scale;
        GroundShiftY = shiftY;
        LocalNormalizationMatrix = Matrix4x4.CreateTranslation(0f, shiftY, 0f) * Matrix4x4.CreateScale(scale);
        NormalizedBoundsMin = Vector3.Transform(BoundsMin, LocalNormalizationMatrix);
        NormalizedBoundsMax = Vector3.Transform(BoundsMax, LocalNormalizationMatrix);
    }

    /// <summary>
    /// Releases large CPU vertex/index buffers and encoded PNG/JPEG image payloads immediately after GPU upload.
    /// Skeleton joints, draw batch ranges, material metadata, and keyframe animation clips remain available.
    /// </summary>
    public void ReleaseCpuGeometryAndImageData()
    {
        _interleavedVertices = Array.Empty<float>();
        _indices = Array.Empty<uint>();
        for (int i = 0; i < _images.Length; i++)
        {
            _images[i].ReleaseEncodedBytes();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ReleaseCpuGeometryAndImageData();
        _batches = Array.Empty<WalkCharacterDrawBatch>();
        _batchLocalCentroids = Array.Empty<Vector3>();
        _materials = Array.Empty<WalkCharacterMaterial>();
        _images = Array.Empty<WalkCharacterImageData>();
        _jointNames = Array.Empty<string>();
        _jointParents = Array.Empty<int>();
        _jointEvaluationOrder = Array.Empty<int>();
        _restTranslations = Array.Empty<Vector3>();
        _restRotations = Array.Empty<Quaternion>();
        _restScales = Array.Empty<Vector3>();
        _inverseBindMatrices = Array.Empty<Matrix4x4>();
        _skinSourceJoints = Array.Empty<int>();
        _morphTargets = Array.Empty<WalkCharacterMorphTarget>();
        _defaultMorphWeights = Array.Empty<float>();
        _morphBasePositions = Array.Empty<Vector3>();
        _morphBaseNormals = Array.Empty<Vector3>();
        _morphBaseSmoothNormals = Array.Empty<Vector3>();
        _animations.Clear();
        VertexCount = 0;
        IndexCount = 0;
        JointCount = 0;
        SkinMatrixCount = 0;
    }

    public static string? TryResolveDefaultAssetPath()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "Assets", "WalkAvatar.glb"),
            Path.Combine(baseDir, "WalkAvatar.glb")
        ];

        for (int i = 0; i < candidates.Length; i++)
        {
            if (File.Exists(candidates[i]))
            {
                return candidates[i];
            }
        }

        // Dev/test fallback: walk upward looking for AssetStudio.Avalonia/Assets/WalkAvatar.glb
        try
        {
            var dir = new DirectoryInfo(baseDir);
            for (int depth = 0; depth < 8 && dir != null; depth++, dir = dir.Parent)
            {
                string devAsset = Path.Combine(dir.FullName, "AssetStudio.Avalonia", "Assets", "WalkAvatar.glb");
                if (File.Exists(devAsset))
                {
                    return devAsset;
                }
            }
        }
        catch
        {
            // Ignore filesystem traversal failures and fall back cleanly.
        }

        return null;
    }

    public static Scene3DWalkCharacterAsset LoadFromGlbFile(string filePath, float? normalizeToHeight = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            throw new FileNotFoundException("Walk character GLB asset not found.", filePath);
        }

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return LoadFromGlbStream(fs, filePath, normalizeToHeight);
    }

    public static Scene3DWalkCharacterAsset LoadFromGlbStream(Stream stream, string sourcePath = "<stream>", float? normalizeToHeight = null)
    {
        ArgumentNullException.ThrowIfNull(stream);

        Span<byte> header = stackalloc byte[12];
        ReadExact(stream, header);
        if (header[0] != (byte)'g' || header[1] != (byte)'l' || header[2] != (byte)'T' || header[3] != (byte)'F')
        {
            throw new InvalidDataException("Invalid GLB magic header.");
        }

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
        if (version != 2)
        {
            throw new InvalidDataException($"Unsupported glTF version {version}.");
        }

        Span<byte> chunkHeader = stackalloc byte[8];
        byte[]? jsonChunk = null;
        byte[]? binChunk = null;

        while (stream.Position + 8 <= stream.Length)
        {
            ReadExact(stream, chunkHeader);
            uint chunkLen = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader[0..4]);
            uint chunkType = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader[4..8]);
            if (chunkLen > stream.Length - stream.Position)
            {
                throw new InvalidDataException("GLB chunk length exceeds stream bounds.");
            }

            if (chunkType == 0x4E4F534Au) // JSON
            {
                jsonChunk = new byte[chunkLen];
                ReadExact(stream, jsonChunk);
            }
            else if (chunkType == 0x004E4942u) // BIN
            {
                binChunk = new byte[chunkLen];
                ReadExact(stream, binChunk);
            }
            else
            {
                stream.Seek(chunkLen, SeekOrigin.Current);
            }
        }

        if (jsonChunk == null || binChunk == null)
        {
            throw new InvalidDataException("GLB is missing required JSON or BIN chunk.");
        }

        using var doc = JsonDocument.Parse(jsonChunk);
        var root = doc.RootElement;

        var bufferViews = ParseBufferViews(root, binChunk.Length);
        var accessors = ParseAccessors(root);
        var nodes = ParseNodes(root);
        var textures = ParseTextures(root);
        var images = ParseImages(root, bufferViews, binChunk);
        var materials = ParseMaterials(root, textures, images);

        // Merge all skins and joint hierarchies into a unified skeleton and skin palette so multi-rig
        // clothes, hair, and accessories animate together with zero joint count limit.
        bool isSkinned = false;
        int skinCount = 0;
        int jointCount;
        Dictionary<int, int> nodeToJoint;
        string[] jointNames;
        int[] jointParents;
        int[] evalOrder;
        Vector3[] restTranslations;
        Quaternion[] restRotations;
        Vector3[] restScales;
        Matrix4x4[] inverseBindMatrices;
        int[] skinSourceJoints;
        int[][] skinJointRemaps = Array.Empty<int[]>();

        if (root.TryGetProperty("skins", out var skinsEl)
            && skinsEl.ValueKind == JsonValueKind.Array
            && skinsEl.GetArrayLength() > 0)
        {
            skinCount = skinsEl.GetArrayLength();
            nodeToJoint = new Dictionary<int, int>();
            var jointNodeList = new List<int>();
            var ibmList = new List<Matrix4x4>();
            var skinSourceList = new List<int>();
            var slotsByJoint = new List<List<int>>();
            skinJointRemaps = new int[skinCount][];

            for (int s = 0; s < skinCount; s++)
            {
                var skinEl = skinsEl[s];
                if (!skinEl.TryGetProperty("joints", out var jointsEl)
                    || jointsEl.ValueKind != JsonValueKind.Array
                    || jointsEl.GetArrayLength() == 0)
                {
                    skinJointRemaps[s] = Array.Empty<int>();
                    continue;
                }

                isSkinned = true;
                int localJointCount = jointsEl.GetArrayLength();
                var localIbms = new Matrix4x4[localJointCount];
                if (skinEl.TryGetProperty("inverseBindMatrices", out var ibmEl))
                {
                    int ibmIdx = ValidateAccessorIndex(ibmEl.GetInt32(), accessors.Length);
                    ReadMat4Accessor(accessors[ibmIdx], bufferViews, binChunk, localIbms);
                }
                else
                {
                    Array.Fill(localIbms, Matrix4x4.Identity);
                }

                var remap = new int[localJointCount];
                for (int lj = 0; lj < localJointCount; lj++)
                {
                    int nid = jointsEl[lj].GetInt32();
                    if ((uint)nid >= (uint)nodes.Length)
                    {
                        throw new InvalidDataException($"GLB skin {s} joint node index {nid} is out of range.");
                    }

                    if (!nodeToJoint.TryGetValue(nid, out int unifiedJointIdx))
                    {
                        unifiedJointIdx = jointNodeList.Count;
                        nodeToJoint[nid] = unifiedJointIdx;
                        jointNodeList.Add(nid);
                        slotsByJoint.Add(new List<int>(1));
                    }

                    var ibm = localIbms[lj];
                    var existingSlots = slotsByJoint[unifiedJointIdx];
                    int matchedSlot = -1;
                    for (int es = 0; es < existingSlots.Count; es++)
                    {
                        int slotIdx = existingSlots[es];
                        var existingIbm = ibmList[slotIdx];
                        if (MatricesApproximatelyEqual(in existingIbm, in ibm))
                        {
                            matchedSlot = slotIdx;
                            break;
                        }
                    }

                    if (matchedSlot < 0)
                    {
                        matchedSlot = ibmList.Count;
                        ibmList.Add(ibm);
                        skinSourceList.Add(unifiedJointIdx);
                        existingSlots.Add(matchedSlot);
                    }

                    remap[lj] = matchedSlot;
                }

                skinJointRemaps[s] = remap;
            }

            if (isSkinned)
            {
                jointCount = jointNodeList.Count;
                var nodeParents = new int[nodes.Length];
                Array.Fill(nodeParents, -1);
                for (int ni = 0; ni < nodes.Length; ni++)
                {
                    var children = nodes[ni].Children;
                    for (int c = 0; c < children.Length; c++)
                    {
                        int childIdx = children[c];
                        if ((uint)childIdx < (uint)nodes.Length)
                        {
                            nodeParents[childIdx] = ni;
                        }
                    }
                }

                jointNames = new string[jointCount];
                jointParents = new int[jointCount];
                Array.Fill(jointParents, -1);
                restTranslations = new Vector3[jointCount];
                restRotations = new Quaternion[jointCount];
                restScales = new Vector3[jointCount];

                for (int j = 0; j < jointCount; j++)
                {
                    int nid = jointNodeList[j];
                    var n = nodes[nid];
                    jointNames[j] = n.Name;
                    restTranslations[j] = n.Translation;
                    restRotations[j] = n.Rotation;
                    restScales[j] = n.Scale;

                    int ancestor = nodeParents[nid];
                    int safety = nodes.Length;
                    while (ancestor >= 0 && safety-- > 0)
                    {
                        if (nodeToJoint.TryGetValue(ancestor, out int parentJoint))
                        {
                            jointParents[j] = parentJoint;
                            break;
                        }
                        ancestor = nodeParents[ancestor];
                    }
                }

                evalOrder = BuildTopologicalJointOrder(jointParents);
                inverseBindMatrices = ibmList.ToArray();
                skinSourceJoints = skinSourceList.ToArray();
            }
            else
            {
                jointCount = 1;
                nodeToJoint = new Dictionary<int, int>();
                jointNames = ["Root"];
                jointParents = [-1];
                evalOrder = [0];
                restTranslations = [Vector3.Zero];
                restRotations = [Quaternion.Identity];
                restScales = [Vector3.One];
                inverseBindMatrices = [Matrix4x4.Identity];
                skinSourceJoints = [0];
            }
        }
        else
        {
            jointCount = 1;
            nodeToJoint = new Dictionary<int, int>();
            jointNames = ["Root"];
            jointParents = [-1];
            evalOrder = [0];
            restTranslations = [Vector3.Zero];
            restRotations = [Quaternion.Identity];
            restScales = [Vector3.One];
            inverseBindMatrices = [Matrix4x4.Identity];
            skinSourceJoints = [0];
        }

        // Parse all meshes/primitives into a single interleaved vertex & index buffer with draw batches
        if (!root.TryGetProperty("meshes", out var meshesEl) || meshesEl.ValueKind != JsonValueKind.Array || meshesEl.GetArrayLength() == 0)
        {
            throw new InvalidDataException("Walk character GLB has no meshes.");
        }

        int meshCount = meshesEl.GetArrayLength();
        var meshToSkinIndex = new int[meshCount];
        Array.Fill(meshToSkinIndex, -1);
        var meshToNodeIndices = new List<int>[meshCount];
        for (int m = 0; m < meshCount; m++) meshToNodeIndices[m] = new List<int>(1);
        for (int ni = 0; ni < nodes.Length; ni++)
        {
            int mi = nodes[ni].MeshIndex;
            if ((uint)mi < (uint)meshCount)
            {
                meshToNodeIndices[mi].Add(ni);
                if (meshToSkinIndex[mi] < 0 && nodes[ni].SkinIndex >= 0 && nodes[ni].SkinIndex < skinCount)
                {
                    meshToSkinIndex[mi] = nodes[ni].SkinIndex;
                }
            }
        }
        var staticMeshTransforms = isSkinned ? null : ResolveStaticMeshWorldMatrices(nodes, meshCount);

        int totalVertices = 0;
        int totalIndices = 0;
        int batchCount = 0;
        foreach (var meshEl in meshesEl.EnumerateArray())
        {
            if (!meshEl.TryGetProperty("primitives", out var primsEl) || primsEl.ValueKind != JsonValueKind.Array)
            {
                continue;
            }
            foreach (var primEl in primsEl.EnumerateArray())
            {
                var attrs = primEl.GetProperty("attributes");
                int posAccIdx = attrs.GetProperty("POSITION").GetInt32();
                if ((uint)posAccIdx >= (uint)accessors.Length)
                {
                    throw new InvalidDataException($"GLB POSITION accessor {posAccIdx} is out of range.");
                }
                int vc = accessors[posAccIdx].Count;
                int ic = primEl.TryGetProperty("indices", out var idxProp)
                    ? accessors[ValidateAccessorIndex(idxProp.GetInt32(), accessors.Length)].Count
                    : vc;
                checked
                {
                    totalVertices += vc;
                    totalIndices += ic;
                }
                batchCount++;
            }
        }

        if (totalVertices <= 0 || totalIndices <= 0 || batchCount <= 0)
        {
            throw new InvalidDataException("Walk character GLB contains no drawable primitives.");
        }

        var interleaved = new float[totalVertices * VertexFloatStride];
        var indices = new uint[totalIndices];
        var batches = new WalkCharacterDrawBatch[batchCount];
        var batchLocalCentroids = new Vector3[batchCount];
        var morphTargetListsByMesh = new List<List<WalkCharacterMorphDelta>>?[meshCount];
        var morphTargetNamesByMesh = new string[]?[meshCount];
        var defaultWeightsByMesh = new float[]?[meshCount];

        var bMin = new Vector3(float.PositiveInfinity);
        var bMax = new Vector3(float.NegativeInfinity);
        var matMin = new Vector3[materials.Length];
        var matMax = new Vector3[materials.Length];
        var matHasVerts = new bool[materials.Length];
        Array.Fill(matMin, new Vector3(float.PositiveInfinity));
        Array.Fill(matMax, new Vector3(float.NegativeInfinity));

        int vCursor = 0;
        int iCursor = 0;
        int bCursor = 0;
        int meshIndex = 0;

        foreach (var meshEl in meshesEl.EnumerateArray())
        {
            int skinIdxForMesh = meshToSkinIndex[meshIndex];
            int[]? jointRemap = (isSkinned && skinIdxForMesh >= 0 && skinIdxForMesh < skinJointRemaps.Length)
                ? skinJointRemaps[skinIdxForMesh]
                : (isSkinned && skinJointRemaps.Length > 0 ? skinJointRemaps[0] : null);

            if (meshEl.TryGetProperty("weights", out var weightsEl) && weightsEl.ValueKind == JsonValueKind.Array)
            {
                var wArr = new float[weightsEl.GetArrayLength()];
                int wi = 0;
                foreach (var wVal in weightsEl.EnumerateArray())
                {
                    wArr[wi++] = wVal.GetSingle();
                }
                defaultWeightsByMesh[meshIndex] = wArr;
            }
            if (meshEl.TryGetProperty("extras", out var extrasEl)
                && extrasEl.ValueKind == JsonValueKind.Object
                && extrasEl.TryGetProperty("targetNames", out var tnEl)
                && tnEl.ValueKind == JsonValueKind.Array)
            {
                var tnArr = new string[tnEl.GetArrayLength()];
                int ti = 0;
                foreach (var tVal in tnEl.EnumerateArray())
                {
                    tnArr[ti++] = tVal.GetString() ?? $"Target_{ti}";
                }
                morphTargetNamesByMesh[meshIndex] = tnArr;
            }

            Matrix4x4 staticWorld = (!isSkinned && staticMeshTransforms != null && meshIndex < staticMeshTransforms.Length)
                ? staticMeshTransforms[meshIndex]
                : Matrix4x4.Identity;
            bool applyStaticTransform = !isSkinned && staticWorld != Matrix4x4.Identity;
            Matrix4x4 staticNormalMat = Matrix4x4.Identity;
            if (applyStaticTransform)
            {
                if (Matrix4x4.Invert(staticWorld, out var invStatic))
                {
                    staticNormalMat = Matrix4x4.Transpose(invStatic);
                }
                else
                {
                    staticNormalMat = staticWorld;
                }
            }

            if (meshEl.TryGetProperty("primitives", out var primsEl) && primsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var primEl in primsEl.EnumerateArray())
                {
                    var attrs = primEl.GetProperty("attributes");
                    int posAccIdx = attrs.GetProperty("POSITION").GetInt32();
                    int nrmAccIdx = attrs.TryGetProperty("NORMAL", out var nProp) ? ValidateAccessorIndex(nProp.GetInt32(), accessors.Length) : -1;
                    int uvAccIdx = attrs.TryGetProperty("TEXCOORD_0", out var uProp) ? ValidateAccessorIndex(uProp.GetInt32(), accessors.Length) : -1;
                    int jntAccIdx = isSkinned && attrs.TryGetProperty("JOINTS_0", out var jProp) ? ValidateAccessorIndex(jProp.GetInt32(), accessors.Length) : -1;
                    int wgtAccIdx = isSkinned && attrs.TryGetProperty("WEIGHTS_0", out var wProp) ? ValidateAccessorIndex(wProp.GetInt32(), accessors.Length) : -1;

                    int vc = accessors[posAccIdx].Count;
                    int baseVertex = vCursor;

                    var posAcc = accessors[posAccIdx];
                    var nrmAcc = nrmAccIdx >= 0 ? accessors[nrmAccIdx] : default;
                    var uvAcc = uvAccIdx >= 0 ? accessors[uvAccIdx] : default;
                    var jntAcc = jntAccIdx >= 0 ? accessors[jntAccIdx] : default;
                    var wgtAcc = wgtAccIdx >= 0 ? accessors[wgtAccIdx] : default;

                    var primMin = new Vector3(float.PositiveInfinity);
                    var primMax = new Vector3(float.NegativeInfinity);

                    for (int v = 0; v < vc; v++)
                    {
                        var p = ReadVec3(posAcc, bufferViews, binChunk, v);
                        var n = nrmAccIdx >= 0 ? ReadVec3(nrmAcc, bufferViews, binChunk, v) : Vector3.UnitY;
                        if (applyStaticTransform)
                        {
                            p = Vector3.Transform(p, staticWorld);
                            n = Vector3.TransformNormal(n, staticNormalMat);
                            float nLenSq = n.LengthSquared();
                            n = nLenSq > 1e-10f ? n / MathF.Sqrt(nLenSq) : Vector3.UnitY;
                        }

                        var uv = uvAccIdx >= 0 ? ReadVec2(uvAcc, bufferViews, binChunk, v) : Vector2.Zero;
                        var j = jntAccIdx >= 0 ? ReadJointVec4(jntAcc, bufferViews, binChunk, v) : Vector4.Zero;
                        if (jointRemap != null && jointRemap.Length > 0 && jntAccIdx >= 0)
                        {
                            j = new Vector4(
                                RemapJointIndex(j.X, jointRemap),
                                RemapJointIndex(j.Y, jointRemap),
                                RemapJointIndex(j.Z, jointRemap),
                                RemapJointIndex(j.W, jointRemap));
                        }
                        var w = wgtAccIdx >= 0 ? ReadWeightVec4(wgtAcc, bufferViews, binChunk, v) : new Vector4(1f, 0f, 0f, 0f);

                        float wSum = w.X + w.Y + w.Z + w.W;
                        if (wSum > 1e-6f)
                        {
                            float invW = 1f / wSum;
                            w *= invW;
                        }
                        else
                        {
                            w = new Vector4(1f, 0f, 0f, 0f);
                        }

                        bMin = Vector3.Min(bMin, p);
                        bMax = Vector3.Max(bMax, p);
                        primMin = Vector3.Min(primMin, p);
                        primMax = Vector3.Max(primMax, p);

                        int dst = (baseVertex + v) * VertexFloatStride;
                        interleaved[dst + 0] = p.X;
                        interleaved[dst + 1] = p.Y;
                        interleaved[dst + 2] = p.Z;
                        interleaved[dst + 3] = n.X;
                        interleaved[dst + 4] = n.Y;
                        interleaved[dst + 5] = n.Z;
                        interleaved[dst + 6] = uv.X;
                        interleaved[dst + 7] = uv.Y;
                        interleaved[dst + 8] = j.X;
                        interleaved[dst + 9] = j.Y;
                        interleaved[dst + 10] = j.Z;
                        interleaved[dst + 11] = j.W;
                        interleaved[dst + 12] = w.X;
                        interleaved[dst + 13] = w.Y;
                        interleaved[dst + 14] = w.Z;
                        interleaved[dst + 15] = w.W;
                        interleaved[dst + 16] = n.X;
                        interleaved[dst + 17] = n.Y;
                        interleaved[dst + 18] = n.Z;
                    }

                    if (primEl.TryGetProperty("targets", out var targetsEl) && targetsEl.ValueKind == JsonValueKind.Array && targetsEl.GetArrayLength() > 0)
                    {
                        var perMeshTargets = morphTargetListsByMesh[meshIndex] ??= new List<List<WalkCharacterMorphDelta>>();
                        int tIdx = 0;
                        foreach (var targetEl in targetsEl.EnumerateArray())
                        {
                            while (perMeshTargets.Count <= tIdx) perMeshTargets.Add(new List<WalkCharacterMorphDelta>());
                            var targetDeltas = perMeshTargets[tIdx];

                            int dpAccIdx = targetEl.TryGetProperty("POSITION", out var dpProp) ? ValidateAccessorIndex(dpProp.GetInt32(), accessors.Length) : -1;
                            int dnAccIdx = targetEl.TryGetProperty("NORMAL", out var dnProp) ? ValidateAccessorIndex(dnProp.GetInt32(), accessors.Length) : -1;
                            if (dpAccIdx >= 0 || dnAccIdx >= 0)
                            {
                                var dpBuf = dpAccIdx >= 0 ? ReadVec3AccessorDenseOrSparse(accessors[dpAccIdx], bufferViews, binChunk, vc) : null;
                                var dnBuf = dnAccIdx >= 0 ? ReadVec3AccessorDenseOrSparse(accessors[dnAccIdx], bufferViews, binChunk, vc) : null;
                                int deltaCount = Math.Min(vc, Math.Max(dpBuf?.Length ?? 0, dnBuf?.Length ?? 0));
                                for (int v = 0; v < deltaCount; v++)
                                {
                                    var dp = dpBuf != null && v < dpBuf.Length ? dpBuf[v] : Vector3.Zero;
                                    var dn = dnBuf != null && v < dnBuf.Length ? dnBuf[v] : Vector3.Zero;
                                    if (applyStaticTransform)
                                    {
                                        dp = Vector3.TransformNormal(dp, staticWorld);
                                        dn = Vector3.TransformNormal(dn, staticNormalMat);
                                    }
                                    if (dp.LengthSquared() > 1e-12f || dn.LengthSquared() > 1e-12f)
                                    {
                                        targetDeltas.Add(new WalkCharacterMorphDelta((uint)(baseVertex + v), dp, dn));
                                    }
                                }
                            }
                            tIdx++;
                        }
                    }

                    int idxOffset = iCursor;
                    int ic;
                    if (primEl.TryGetProperty("indices", out var idxProp))
                    {
                        var idxAcc = accessors[idxProp.GetInt32()];
                        ic = idxAcc.Count;
                        for (int k = 0; k < ic; k++)
                        {
                            indices[iCursor++] = (uint)baseVertex + ReadIndex(idxAcc, bufferViews, binChunk, k);
                        }
                    }
                    else
                    {
                        ic = vc;
                        for (int k = 0; k < ic; k++)
                        {
                            indices[iCursor++] = (uint)(baseVertex + k);
                        }
                    }

                    int matIdx = primEl.TryGetProperty("material", out var mProp) ? mProp.GetInt32() : 0;
                    if ((uint)matIdx >= (uint)materials.Length)
                    {
                        matIdx = 0;
                    }

                    if (vc > 0)
                    {
                        matMin[matIdx] = Vector3.Min(matMin[matIdx], primMin);
                        matMax[matIdx] = Vector3.Max(matMax[matIdx], primMax);
                        matHasVerts[matIdx] = true;
                        batchLocalCentroids[bCursor] = (primMin + primMax) * 0.5f;
                    }

                    batches[bCursor++] = new WalkCharacterDrawBatch(idxOffset, ic, matIdx);
                    vCursor += vc;
                }
            }

            meshIndex++;
        }

        // Promote color-named iris batches nested inside the eyeball bounds to the Eyes region.
        RefineSpatialEyeMaterialRegions(materials, matHasVerts, matMin, matMax, bMin, bMax);

        // Compute welded smooth normals across coincident vertices so the inverted-hull Toon outline
        // extrudes continuously without cracks across UV seams or hard low-poly edges.
        ComputeWeldedSmoothNormals(interleaved, totalVertices);

        // Flatten morph targets across meshes and retain rest arrays only when morph targets exist.
        var morphTargetList = new List<WalkCharacterMorphTarget>();
        var defaultWeightsList = new List<float>();
        var nodeToMorphRange = new Dictionary<int, (int Offset, int Count)>();
        for (int mi = 0; mi < meshCount; mi++)
        {
            var perMeshTargets = morphTargetListsByMesh[mi];
            if (perMeshTargets == null || perMeshTargets.Count == 0)
            {
                continue;
            }
            int offset = morphTargetList.Count;
            var tNames = morphTargetNamesByMesh[mi];
            var defW = defaultWeightsByMesh[mi];
            for (int t = 0; t < perMeshTargets.Count; t++)
            {
                string tName = (tNames != null && t < tNames.Length) ? tNames[t] : $"Morph_{mi}_{t}";
                morphTargetList.Add(new WalkCharacterMorphTarget(tName, mi, perMeshTargets[t].ToArray()));
                defaultWeightsList.Add(defW != null && t < defW.Length ? defW[t] : 0f);
            }
            var nodeIndices = meshToNodeIndices[mi];
            for (int nIdx = 0; nIdx < nodeIndices.Count; nIdx++)
            {
                nodeToMorphRange[nodeIndices[nIdx]] = (offset, perMeshTargets.Count);
            }
        }

        WalkCharacterMorphTarget[] morphTargets = morphTargetList.Count > 0 ? morphTargetList.ToArray() : Array.Empty<WalkCharacterMorphTarget>();
        float[] defaultMorphWeights = defaultWeightsList.Count > 0 ? defaultWeightsList.ToArray() : Array.Empty<float>();
        Vector3[] morphBasePos = Array.Empty<Vector3>();
        Vector3[] morphBaseNrm = Array.Empty<Vector3>();
        Vector3[] morphBaseSmooth = Array.Empty<Vector3>();
        if (morphTargets.Length > 0)
        {
            morphBasePos = new Vector3[totalVertices];
            morphBaseNrm = new Vector3[totalVertices];
            morphBaseSmooth = new Vector3[totalVertices];
            for (int v = 0; v < totalVertices; v++)
            {
                int o = v * VertexFloatStride;
                morphBasePos[v] = new Vector3(interleaved[o + 0], interleaved[o + 1], interleaved[o + 2]);
                morphBaseNrm[v] = new Vector3(interleaved[o + 3], interleaved[o + 4], interleaved[o + 5]);
                morphBaseSmooth[v] = new Vector3(interleaved[o + 16], interleaved[o + 17], interleaved[o + 18]);
            }
        }

        var animations = (isSkinned || morphTargets.Length > 0)
            ? ParseAnimations(root, nodeToJoint, jointCount, nodeToMorphRange, accessors, bufferViews, binChunk)
            : new Dictionary<string, WalkCharacterAnimationClip>(StringComparer.OrdinalIgnoreCase);
        var humanoidRig = ResolveHumanoidRig(jointNames, jointParents, evalOrder, restTranslations, restRotations, restScales, bMin, bMax);

        var asset = new Scene3DWalkCharacterAsset(
            sourcePath,
            isSkinned,
            skinCount,
            interleaved,
            indices,
            batches,
            batchLocalCentroids,
            materials,
            images,
            jointNames,
            jointParents,
            evalOrder,
            restTranslations,
            restRotations,
            restScales,
            inverseBindMatrices,
            skinSourceJoints,
            morphTargets,
            defaultMorphWeights,
            morphBasePos,
            morphBaseNrm,
            morphBaseSmooth,
            animations,
            bMin,
            bMax,
            humanoidRig);

        if (normalizeToHeight.HasValue)
        {
            asset.NormalizeToHeight(normalizeToHeight.Value);
        }

        return asset;
    }

    private static void ComputeWeldedSmoothNormals(float[] interleaved, int vertexCount)
    {
        if (vertexCount <= 0)
        {
            return;
        }

        var sumByPos = new Dictionary<(int X, int Y, int Z), Vector3>(vertexCount);
        for (int v = 0; v < vertexCount; v++)
        {
            int o = v * VertexFloatStride;
            var key = (
                (int)MathF.Round(interleaved[o + 0] * 2000f),
                (int)MathF.Round(interleaved[o + 1] * 2000f),
                (int)MathF.Round(interleaved[o + 2] * 2000f));
            var n = new Vector3(interleaved[o + 3], interleaved[o + 4], interleaved[o + 5]);
            if (sumByPos.TryGetValue(key, out var acc))
            {
                sumByPos[key] = acc + n;
            }
            else
            {
                sumByPos[key] = n;
            }
        }

        for (int v = 0; v < vertexCount; v++)
        {
            int o = v * VertexFloatStride;
            var key = (
                (int)MathF.Round(interleaved[o + 0] * 2000f),
                (int)MathF.Round(interleaved[o + 1] * 2000f),
                (int)MathF.Round(interleaved[o + 2] * 2000f));
            var sn = sumByPos[key];
            float lenSq = sn.LengthSquared();
            if (lenSq > 1e-10f)
            {
                sn /= MathF.Sqrt(lenSq);
            }
            else
            {
                sn = new Vector3(interleaved[o + 3], interleaved[o + 4], interleaved[o + 5]);
                float nLenSq = sn.LengthSquared();
                sn = nLenSq > 1e-10f ? sn / MathF.Sqrt(nLenSq) : Vector3.UnitY;
            }

            interleaved[o + 16] = sn.X;
            interleaved[o + 17] = sn.Y;
            interleaved[o + 18] = sn.Z;
        }
    }

    private static int ValidateAccessorIndex(int idx, int accessorCount)
    {
        if ((uint)idx >= (uint)accessorCount)
        {
            throw new InvalidDataException($"GLB accessor index {idx} is out of range.");
        }
        return idx;
    }

    private static Matrix4x4[] ResolveStaticMeshWorldMatrices(GlbNode[] nodes, int meshCount)
    {
        var result = new Matrix4x4[meshCount];
        Array.Fill(result, Matrix4x4.Identity);
        if (nodes.Length == 0)
        {
            return result;
        }

        var parents = new int[nodes.Length];
        Array.Fill(parents, -1);
        for (int i = 0; i < nodes.Length; i++)
        {
            var children = nodes[i].Children;
            for (int c = 0; c < children.Length; c++)
            {
                int childIdx = children[c];
                if ((uint)childIdx < (uint)nodes.Length)
                {
                    parents[childIdx] = i;
                }
            }
        }

        var order = BuildTopologicalJointOrder(parents);
        var worldMats = new Matrix4x4[nodes.Length];
        for (int k = 0; k < order.Length; k++)
        {
            int idx = order[k];
            var n = nodes[idx];
            var local = n.HasMatrix
                ? n.Matrix
                : Matrix4x4.CreateScale(n.Scale)
                    * Matrix4x4.CreateFromQuaternion(n.Rotation)
                    * Matrix4x4.CreateTranslation(n.Translation);
            int p = parents[idx];
            worldMats[idx] = p >= 0 ? local * worldMats[p] : local;
        }

        var assigned = new bool[meshCount];
        for (int i = 0; i < nodes.Length; i++)
        {
            int m = nodes[i].MeshIndex;
            if ((uint)m < (uint)meshCount && !assigned[m])
            {
                result[m] = worldMats[i];
                assigned[m] = true;
            }
        }

        return result;
    }

    private static WalkCharacterHumanoidRig ResolveHumanoidRig(
        string[] jointNames,
        int[] jointParents,
        int[] evalOrder,
        Vector3[] restT,
        Quaternion[] restR,
        Vector3[] restS,
        Vector3 bMin,
        Vector3 bMax)
    {
        int Find(params string[] names)
        {
            for (int n = 0; n < names.Length; n++)
            {
                for (int i = 0; i < jointNames.Length; i++)
                {
                    if (string.Equals(jointNames[i], names[n], StringComparison.OrdinalIgnoreCase))
                    {
                        return i;
                    }
                }
            }
            return -1;
        }

        int rootJ = Find("Root");
        int pelvisJ = Find("Pelvis", "Hips");
        int spineJ = Find("Spine");
        int lThigh = Find("Thigh.L", "LeftUpLeg", "UpperLeg.L");
        int lShin = Find("Shin.L", "LeftLeg", "LowerLeg.L");
        int lFoot = Find("Foot.L", "LeftFoot");
        int lToe = Find("Toe.L", "LeftToeBase");
        int rThigh = Find("Thigh.R", "RightUpLeg", "UpperLeg.R");
        int rShin = Find("Shin.R", "RightLeg", "LowerLeg.R");
        int rFoot = Find("Foot.R", "RightFoot");
        int rToe = Find("Toe.R", "RightToeBase");

        // Compute rest world positions to get exact rest bone lengths and ankle-to-sole height
        var restWorld = new Matrix4x4[jointNames.Length];
        for (int k = 0; k < evalOrder.Length; k++)
        {
            int j = evalOrder[k];
            var local = Matrix4x4.CreateScale(restS[j])
                * Matrix4x4.CreateFromQuaternion(restR[j])
                * Matrix4x4.CreateTranslation(restT[j]);
            int p = jointParents[j];
            restWorld[j] = p >= 0 ? local * restWorld[p] : local;
        }

        Vector3 Pos(int idx) => idx >= 0 ? restWorld[idx].Translation : Vector3.Zero;

        float lThighLen = (lThigh >= 0 && lShin >= 0) ? Vector3.Distance(Pos(lThigh), Pos(lShin)) : 0f;
        float lShinLen = (lShin >= 0 && lFoot >= 0) ? Vector3.Distance(Pos(lShin), Pos(lFoot)) : 0f;
        float rThighLen = (rThigh >= 0 && rShin >= 0) ? Vector3.Distance(Pos(rThigh), Pos(rShin)) : 0f;
        float rShinLen = (rShin >= 0 && rFoot >= 0) ? Vector3.Distance(Pos(rShin), Pos(rFoot)) : 0f;

        float floorY = float.IsFinite(bMin.Y) ? bMin.Y : 0f;
        float lAnkleH = lFoot >= 0 ? MathF.Max(0.02f, Pos(lFoot).Y - floorY) : 0.115f;
        float rAnkleH = rFoot >= 0 ? MathF.Max(0.02f, Pos(rFoot).Y - floorY) : 0.115f;
        float charH = (float.IsFinite(bMax.Y) && float.IsFinite(bMin.Y) && bMax.Y > bMin.Y)
            ? (bMax.Y - bMin.Y)
            : 1.70f;

        return new WalkCharacterHumanoidRig(
            RootJoint: rootJ,
            PelvisJoint: pelvisJ,
            SpineJoint: spineJ,
            LeftThighJoint: lThigh,
            LeftShinJoint: lShin,
            LeftFootJoint: lFoot,
            LeftToeJoint: lToe,
            RightThighJoint: rThigh,
            RightShinJoint: rShin,
            RightFootJoint: rFoot,
            RightToeJoint: rToe,
            LeftThighLength: lThighLen,
            LeftShinLength: lShinLen,
            RightThighLength: rThighLen,
            RightShinLength: rShinLen,
            LeftFootRestAnkleHeight: lAnkleH,
            RightFootRestAnkleHeight: rAnkleH,
            CharacterHeight: charH);
    }

    private static int[] BuildTopologicalJointOrder(int[] parents)
    {
        int n = parents.Length;
        var order = new int[n];
        var visited = new bool[n];
        int cursor = 0;

        void Visit(int j)
        {
            if (visited[j]) return;
            visited[j] = true;
            int p = parents[j];
            if (p >= 0 && !visited[p])
            {
                Visit(p);
            }
            order[cursor++] = j;
        }

        for (int i = 0; i < n; i++)
        {
            Visit(i);
        }

        return order;
    }

    private readonly record struct GlbBufferView(int ByteOffset, int ByteLength, int ByteStride);
    private readonly record struct GlbSparseAccessor(int Count, int IndicesBufferView, int IndicesByteOffset, int IndicesComponentType, int ValuesBufferView, int ValuesByteOffset);
    private readonly record struct GlbAccessor(int BufferView, int ByteOffset, int ComponentType, int Count, string Type, GlbSparseAccessor? Sparse = null);
    private readonly record struct GlbNode(string Name, Vector3 Translation, Quaternion Rotation, Vector3 Scale, int[] Children, int MeshIndex, int SkinIndex, bool HasMatrix, Matrix4x4 Matrix);

    private static bool MatricesApproximatelyEqual(in Matrix4x4 a, in Matrix4x4 b)
    {
        const float eps = 1e-5f;
        return MathF.Abs(a.M11 - b.M11) <= eps && MathF.Abs(a.M12 - b.M12) <= eps && MathF.Abs(a.M13 - b.M13) <= eps && MathF.Abs(a.M14 - b.M14) <= eps
            && MathF.Abs(a.M21 - b.M21) <= eps && MathF.Abs(a.M22 - b.M22) <= eps && MathF.Abs(a.M23 - b.M23) <= eps && MathF.Abs(a.M24 - b.M24) <= eps
            && MathF.Abs(a.M31 - b.M31) <= eps && MathF.Abs(a.M32 - b.M32) <= eps && MathF.Abs(a.M33 - b.M33) <= eps && MathF.Abs(a.M34 - b.M34) <= eps
            && MathF.Abs(a.M41 - b.M41) <= eps && MathF.Abs(a.M42 - b.M42) <= eps && MathF.Abs(a.M43 - b.M43) <= eps && MathF.Abs(a.M44 - b.M44) <= eps;
    }

    private static float RemapJointIndex(float localIndex, int[] remap)
    {
        int li = (int)MathF.Round(localIndex);
        if ((uint)li < (uint)remap.Length)
        {
            return remap[li];
        }
        return 0f;
    }

    private static Vector3[] ReadVec3AccessorDenseOrSparse(in GlbAccessor acc, GlbBufferView[] bvs, byte[] bin, int expectedVertexCount)
    {
        if (expectedVertexCount < 0 || acc.Count != expectedVertexCount)
        {
            throw new InvalidDataException($"GLB morph target accessor count {acc.Count} does not match primitive vertex count {expectedVertexCount}.");
        }
        if (acc.ComponentType != 5126 || !string.Equals(acc.Type, "VEC3", StringComparison.Ordinal))
        {
            throw new InvalidDataException($"GLB morph target accessor must be FLOAT VEC3 (componentType={acc.ComponentType}, type={acc.Type}).");
        }
        var result = new Vector3[acc.Count];
        if (acc.BufferView >= 0)
        {
            if ((uint)acc.BufferView >= (uint)bvs.Length)
            {
                throw new InvalidDataException($"GLB accessor references invalid bufferView {acc.BufferView}.");
            }
            for (int i = 0; i < acc.Count; i++)
            {
                result[i] = ReadVec3(in acc, bvs, bin, i);
            }
        }
        if (acc.Sparse is { Count: > 0 } sp)
        {
            if (sp.Count > acc.Count
                || (uint)sp.IndicesBufferView >= (uint)bvs.Length
                || (uint)sp.ValuesBufferView >= (uint)bvs.Length)
            {
                throw new InvalidDataException("GLB sparse accessor references invalid count or bufferView.");
            }
            if (sp.IndicesComponentType is not (5121 or 5123 or 5125))
            {
                throw new InvalidDataException($"GLB sparse accessor has unsupported index componentType {sp.IndicesComponentType}.");
            }
            var idxAcc = new GlbAccessor(sp.IndicesBufferView, sp.IndicesByteOffset, sp.IndicesComponentType, sp.Count, "SCALAR");
            var valAcc = new GlbAccessor(sp.ValuesBufferView, sp.ValuesByteOffset, acc.ComponentType, sp.Count, "VEC3");
            for (int i = 0; i < sp.Count; i++)
            {
                uint targetVertex = ReadIndex(in idxAcc, bvs, bin, i);
                if (targetVertex >= (uint)result.Length)
                {
                    throw new InvalidDataException($"GLB sparse accessor index {targetVertex} exceeds accessor count {result.Length}.");
                }
                result[targetVertex] = ReadVec3(in valAcc, bvs, bin, i);
            }
        }
        return result;
    }

    private static GlbBufferView[] ParseBufferViews(JsonElement root, int binLength)
    {
        if (!root.TryGetProperty("bufferViews", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<GlbBufferView>();
        }
        var list = new GlbBufferView[arr.GetArrayLength()];
        int idx = 0;
        foreach (var el in arr.EnumerateArray())
        {
            int off = el.TryGetProperty("byteOffset", out var o) ? o.GetInt32() : 0;
            int len = el.GetProperty("byteLength").GetInt32();
            int stride = el.TryGetProperty("byteStride", out var s) ? s.GetInt32() : 0;
            if (off < 0 || len < 0 || stride < 0 || (long)off + len > binLength)
            {
                throw new InvalidDataException($"GLB bufferView {idx} exceeds BIN chunk bounds (offset={off}, length={len}, stride={stride}, binLength={binLength}).");
            }
            list[idx++] = new GlbBufferView(off, len, stride);
        }
        return list;
    }

    private static GlbAccessor[] ParseAccessors(JsonElement root)
    {
        if (!root.TryGetProperty("accessors", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<GlbAccessor>();
        }
        var list = new GlbAccessor[arr.GetArrayLength()];
        int idx = 0;
        foreach (var el in arr.EnumerateArray())
        {
            int bv = el.TryGetProperty("bufferView", out var b) ? b.GetInt32() : -1;
            int off = el.TryGetProperty("byteOffset", out var o) ? o.GetInt32() : 0;
            int ctype = el.GetProperty("componentType").GetInt32();
            int count = el.GetProperty("count").GetInt32();
            string type = el.GetProperty("type").GetString() ?? "SCALAR";
            if (bv < -1 || off < 0 || count < 0)
            {
                throw new InvalidDataException($"GLB accessor {idx} has invalid bufferView/byteOffset/count.");
            }
            GlbSparseAccessor? sparse = null;
            if (el.TryGetProperty("sparse", out var spEl) && spEl.ValueKind == JsonValueKind.Object)
            {
                int spCount = spEl.GetProperty("count").GetInt32();
                var spIdx = spEl.GetProperty("indices");
                var spVal = spEl.GetProperty("values");
                int spIdxBv = spIdx.GetProperty("bufferView").GetInt32();
                int spIdxOff = spIdx.TryGetProperty("byteOffset", out var sio) ? sio.GetInt32() : 0;
                int spIdxComp = spIdx.GetProperty("componentType").GetInt32();
                int spValBv = spVal.GetProperty("bufferView").GetInt32();
                int spValOff = spVal.TryGetProperty("byteOffset", out var svo) ? svo.GetInt32() : 0;
                if (spCount < 0 || spIdxOff < 0 || spValOff < 0 || spIdxBv < 0 || spValBv < 0
                    || spIdxComp is not (5121 or 5123 or 5125))
                {
                    throw new InvalidDataException($"GLB sparse accessor {idx} has invalid bounds or index componentType.");
                }
                sparse = new GlbSparseAccessor(spCount, spIdxBv, spIdxOff, spIdxComp, spValBv, spValOff);
            }
            list[idx++] = new GlbAccessor(bv, off, ctype, count, type, sparse);
        }
        return list;
    }

    private static GlbNode[] ParseNodes(JsonElement root)
    {
        if (!root.TryGetProperty("nodes", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<GlbNode>();
        }
        var list = new GlbNode[arr.GetArrayLength()];
        int idx = 0;
        foreach (var el in arr.EnumerateArray())
        {
            string name = el.TryGetProperty("name", out var n) ? (n.GetString() ?? $"Node_{idx}") : $"Node_{idx}";
            var t = Vector3.Zero;
            var r = Quaternion.Identity;
            var s = Vector3.One;
            bool hasMatrix = false;
            var matrix = Matrix4x4.Identity;

            if (el.TryGetProperty("matrix", out var mp) && mp.ValueKind == JsonValueKind.Array && mp.GetArrayLength() == 16)
            {
                hasMatrix = true;
                matrix = new Matrix4x4(
                    mp[0].GetSingle(), mp[1].GetSingle(), mp[2].GetSingle(), mp[3].GetSingle(),
                    mp[4].GetSingle(), mp[5].GetSingle(), mp[6].GetSingle(), mp[7].GetSingle(),
                    mp[8].GetSingle(), mp[9].GetSingle(), mp[10].GetSingle(), mp[11].GetSingle(),
                    mp[12].GetSingle(), mp[13].GetSingle(), mp[14].GetSingle(), mp[15].GetSingle());
                if (Matrix4x4.Decompose(matrix, out var decS, out var decR, out var decT))
                {
                    t = decT;
                    r = Quaternion.Normalize(decR);
                    s = decS;
                }
            }
            else
            {
                if (el.TryGetProperty("translation", out var tp) && tp.GetArrayLength() == 3)
                {
                    t = new Vector3(tp[0].GetSingle(), tp[1].GetSingle(), tp[2].GetSingle());
                }

                if (el.TryGetProperty("rotation", out var rp) && rp.GetArrayLength() == 4)
                {
                    r = Quaternion.Normalize(new Quaternion(rp[0].GetSingle(), rp[1].GetSingle(), rp[2].GetSingle(), rp[3].GetSingle()));
                }

                if (el.TryGetProperty("scale", out var sp) && sp.GetArrayLength() == 3)
                {
                    s = new Vector3(sp[0].GetSingle(), sp[1].GetSingle(), sp[2].GetSingle());
                }
            }

            int[] children = Array.Empty<int>();
            if (el.TryGetProperty("children", out var cp) && cp.GetArrayLength() > 0)
            {
                children = new int[cp.GetArrayLength()];
                int cIdx = 0;
                foreach (var cEl in cp.EnumerateArray())
                {
                    children[cIdx++] = cEl.GetInt32();
                }
            }

            int meshIdx = el.TryGetProperty("mesh", out var meshProp) ? meshProp.GetInt32() : -1;
            int skinIdx = el.TryGetProperty("skin", out var skinProp) ? skinProp.GetInt32() : -1;
            list[idx++] = new GlbNode(name, t, r, s, children, meshIdx, skinIdx, hasMatrix, matrix);
        }
        return list;
    }

    private static int[] ParseTextures(JsonElement root)
    {
        if (!root.TryGetProperty("textures", out var arr))
        {
            return Array.Empty<int>();
        }

        var map = new int[arr.GetArrayLength()];
        int idx = 0;
        foreach (var el in arr.EnumerateArray())
        {
            map[idx++] = el.TryGetProperty("source", out var s) ? s.GetInt32() : -1;
        }
        return map;
    }

    private static WalkCharacterImageData[] ParseImages(JsonElement root, GlbBufferView[] bufferViews, byte[] binChunk)
    {
        if (!root.TryGetProperty("images", out var arr))
        {
            return Array.Empty<WalkCharacterImageData>();
        }

        var list = new WalkCharacterImageData[arr.GetArrayLength()];
        int idx = 0;
        foreach (var el in arr.EnumerateArray())
        {
            string name = el.TryGetProperty("name", out var n) ? (n.GetString() ?? $"Image_{idx}") : $"Image_{idx}";
            string mime = el.TryGetProperty("mimeType", out var m) ? (m.GetString() ?? "image/png") : "image/png";
            byte[] bytes = Array.Empty<byte>();
            if (el.TryGetProperty("bufferView", out var bvProp))
            {
                int bvIdx = bvProp.GetInt32();
                if ((uint)bvIdx >= (uint)bufferViews.Length)
                {
                    throw new InvalidDataException($"GLB image {idx} references invalid bufferView {bvIdx}.");
                }
                var bv = bufferViews[bvIdx];
                if (bv.ByteOffset >= 0 && bv.ByteLength > 0 && (long)bv.ByteOffset + bv.ByteLength <= binChunk.Length)
                {
                    bytes = new byte[bv.ByteLength];
                    Buffer.BlockCopy(binChunk, bv.ByteOffset, bytes, 0, bv.ByteLength);
                }
            }

            list[idx++] = new WalkCharacterImageData(name, mime, bytes);
        }
        return list;
    }

    /// <summary>
    /// Deterministically classifies a glTF material into a character shading region
    /// using tokenized material and referenced image names (generic across custom avatars).
    /// </summary>
    public static WalkCharacterMaterialRegion ClassifyMaterialRegion(
        string? materialName,
        string? baseColorImageName = null,
        string? normalImageName = null)
    {
        bool hasHair = false;
        bool hasEyes = false;
        bool hasFaceSkin = false;

        ScanMaterialRegionTokens(materialName, ref hasHair, ref hasEyes, ref hasFaceSkin);
        ScanMaterialRegionTokens(baseColorImageName, ref hasHair, ref hasEyes, ref hasFaceSkin);
        ScanMaterialRegionTokens(normalImageName, ref hasHair, ref hasEyes, ref hasFaceSkin);

        if (hasHair) return WalkCharacterMaterialRegion.Hair;
        if (hasEyes) return WalkCharacterMaterialRegion.Eyes;
        if (hasFaceSkin) return WalkCharacterMaterialRegion.FaceSkin;
        return WalkCharacterMaterialRegion.Default;
    }

    private static void ScanMaterialRegionTokens(
        string? text,
        ref bool hasHair,
        ref bool hasEyes,
        ref bool hasFaceSkin)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        ReadOnlySpan<char> span = text.AsSpan();
        int len = span.Length;
        int i = 0;
        while (i < len)
        {
            while (i < len && !char.IsLetterOrDigit(span[i]))
            {
                i++;
            }
            if (i >= len)
            {
                break;
            }

            int start = i;
            i++;
            while (i < len && char.IsLetterOrDigit(span[i]))
            {
                // Split CamelCase boundaries (e.g. FacialTone -> Facial + Tone, EyeIris -> Eye + Iris)
                if (char.IsUpper(span[i]) && char.IsLower(span[i - 1]))
                {
                    break;
                }
                i++;
            }

            ReadOnlySpan<char> token = span.Slice(start, i - start);
            ClassifyRegionToken(token, ref hasHair, ref hasEyes, ref hasFaceSkin);
        }
    }

    private static void ClassifyRegionToken(
        ReadOnlySpan<char> token,
        ref bool hasHair,
        ref bool hasEyes,
        ref bool hasFaceSkin)
    {
        if (token.Length < 3)
        {
            return;
        }

        if (token.Equals("hair", StringComparison.OrdinalIgnoreCase)
            || token.Equals("bang", StringComparison.OrdinalIgnoreCase)
            || token.Equals("bangs", StringComparison.OrdinalIgnoreCase)
            || token.Equals("ponytail", StringComparison.OrdinalIgnoreCase)
            || token.Equals("strand", StringComparison.OrdinalIgnoreCase)
            || token.Equals("strands", StringComparison.OrdinalIgnoreCase)
            || token.Equals("hairstrand", StringComparison.OrdinalIgnoreCase)
            || token.Equals("hairstrands", StringComparison.OrdinalIgnoreCase)
            || token.Equals("haircap", StringComparison.OrdinalIgnoreCase)
            || token.Equals("braid", StringComparison.OrdinalIgnoreCase)
            || token.Equals("braids", StringComparison.OrdinalIgnoreCase)
            || token.Equals("ahoge", StringComparison.OrdinalIgnoreCase)
            || token.Equals("twintail", StringComparison.OrdinalIgnoreCase)
            || token.Equals("twintails", StringComparison.OrdinalIgnoreCase)
            || token.Equals("scalp", StringComparison.OrdinalIgnoreCase)
            || token.Equals("fringe", StringComparison.OrdinalIgnoreCase))
        {
            hasHair = true;
            return;
        }

        if (token.Equals("eye", StringComparison.OrdinalIgnoreCase)
            || token.Equals("eyes", StringComparison.OrdinalIgnoreCase)
            || token.Equals("iris", StringComparison.OrdinalIgnoreCase)
            || token.Equals("sclera", StringComparison.OrdinalIgnoreCase)
            || token.Equals("cornea", StringComparison.OrdinalIgnoreCase)
            || token.Equals("pupil", StringComparison.OrdinalIgnoreCase)
            || token.Equals("pupils", StringComparison.OrdinalIgnoreCase)
            || token.Equals("lash", StringComparison.OrdinalIgnoreCase)
            || token.Equals("lashes", StringComparison.OrdinalIgnoreCase)
            || token.Equals("eyelash", StringComparison.OrdinalIgnoreCase)
            || token.Equals("eyelashes", StringComparison.OrdinalIgnoreCase)
            || token.Equals("eyeball", StringComparison.OrdinalIgnoreCase)
            || token.Equals("eyeballs", StringComparison.OrdinalIgnoreCase)
            || token.Equals("eyewhite", StringComparison.OrdinalIgnoreCase)
            || token.Equals("ocular", StringComparison.OrdinalIgnoreCase))
        {
            hasEyes = true;
            return;
        }

        if (token.Equals("face", StringComparison.OrdinalIgnoreCase)
            || token.Equals("facial", StringComparison.OrdinalIgnoreCase)
            || token.Equals("faceskin", StringComparison.OrdinalIgnoreCase)
            || token.Equals("head", StringComparison.OrdinalIgnoreCase)
            || token.Equals("headskin", StringComparison.OrdinalIgnoreCase)
            || token.Equals("skin", StringComparison.OrdinalIgnoreCase)
            || token.Equals("brow", StringComparison.OrdinalIgnoreCase)
            || token.Equals("brows", StringComparison.OrdinalIgnoreCase)
            || token.Equals("eyebrow", StringComparison.OrdinalIgnoreCase)
            || token.Equals("eyebrows", StringComparison.OrdinalIgnoreCase)
            || token.Equals("eyelid", StringComparison.OrdinalIgnoreCase)
            || token.Equals("eyelids", StringComparison.OrdinalIgnoreCase)
            || token.Equals("lip", StringComparison.OrdinalIgnoreCase)
            || token.Equals("lips", StringComparison.OrdinalIgnoreCase)
            || token.Equals("mouth", StringComparison.OrdinalIgnoreCase)
            || token.Equals("cheek", StringComparison.OrdinalIgnoreCase)
            || token.Equals("cheeks", StringComparison.OrdinalIgnoreCase)
            || token.Equals("nose", StringComparison.OrdinalIgnoreCase)
            || token.Equals("chin", StringComparison.OrdinalIgnoreCase)
            || token.Equals("ear", StringComparison.OrdinalIgnoreCase)
            || token.Equals("ears", StringComparison.OrdinalIgnoreCase)
            || token.Equals("pinna", StringComparison.OrdinalIgnoreCase)
            || token.Equals("palate", StringComparison.OrdinalIgnoreCase)
            || token.Equals("tongue", StringComparison.OrdinalIgnoreCase)
            || token.Equals("teeth", StringComparison.OrdinalIgnoreCase)
            || token.Equals("tooth", StringComparison.OrdinalIgnoreCase)
            || token.Equals("enamel", StringComparison.OrdinalIgnoreCase)
            || token.Equals("gum", StringComparison.OrdinalIgnoreCase)
            || token.Equals("gums", StringComparison.OrdinalIgnoreCase)
            || token.Equals("freckle", StringComparison.OrdinalIgnoreCase)
            || token.Equals("freckles", StringComparison.OrdinalIgnoreCase)
            || token.Equals("blush", StringComparison.OrdinalIgnoreCase)
            || token.Equals("porcelain", StringComparison.OrdinalIgnoreCase))
        {
            hasFaceSkin = true;
        }
    }

    private static void RefineSpatialEyeMaterialRegions(
        WalkCharacterMaterial[] materials,
        bool[] matHasVerts,
        Vector3[] matMin,
        Vector3[] matMax,
        Vector3 totalMin,
        Vector3 totalMax)
    {
        float charHeight = (float.IsFinite(totalMax.Y) && float.IsFinite(totalMin.Y) && totalMax.Y > totalMin.Y)
            ? (totalMax.Y - totalMin.Y)
            : 1.70f;

        var eyesMin = new Vector3(float.PositiveInfinity);
        var eyesMax = new Vector3(float.NegativeInfinity);
        bool hasEyeBounds = false;

        for (int i = 0; i < materials.Length; i++)
        {
            if (materials[i].Region == WalkCharacterMaterialRegion.Eyes && matHasVerts[i])
            {
                eyesMin = Vector3.Min(eyesMin, matMin[i]);
                eyesMax = Vector3.Max(eyesMax, matMax[i]);
                hasEyeBounds = true;
            }
        }

        if (!hasEyeBounds)
        {
            return;
        }

        float eyeHeight = eyesMax.Y - eyesMin.Y;
        if (eyeHeight <= 0f || eyeHeight > charHeight * 0.25f)
        {
            return;
        }

        float pad = MathF.Max(0.006f, charHeight * 0.008f);
        var paddedMin = eyesMin - new Vector3(pad);
        var paddedMax = eyesMax + new Vector3(pad);

        for (int i = 0; i < materials.Length; i++)
        {
            if (materials[i].Region != WalkCharacterMaterialRegion.Default || !matHasVerts[i])
            {
                continue;
            }

            var mn = matMin[i];
            var mx = matMax[i];
            if (mn.X >= paddedMin.X && mx.X <= paddedMax.X
                && mn.Y >= paddedMin.Y && mx.Y <= paddedMax.Y
                && mn.Z >= paddedMin.Z && mx.Z <= paddedMax.Z)
            {
                materials[i] = materials[i] with { Region = WalkCharacterMaterialRegion.Eyes };
            }
        }
    }

    private static WalkCharacterMaterial[] ParseMaterials(JsonElement root, int[] textureToImage, WalkCharacterImageData[] images)
    {
        if (!root.TryGetProperty("materials", out var arr) || arr.GetArrayLength() == 0)
        {
            return [new WalkCharacterMaterial("Default", Vector4.One, 0f, 0.75f, -1, -1, -1, true, WalkCharacterMaterialRegion.Default)];
        }

        int ResolveTexImg(JsonElement parent, string propName)
        {
            if (parent.TryGetProperty(propName, out var texObj)
                && texObj.TryGetProperty("index", out var idxProp))
            {
                int ti = idxProp.GetInt32();
                if ((uint)ti < (uint)textureToImage.Length)
                {
                    return textureToImage[ti];
                }
            }
            return -1;
        }

        var list = new WalkCharacterMaterial[arr.GetArrayLength()];
        int idx = 0;
        foreach (var el in arr.EnumerateArray())
        {
            string name = el.TryGetProperty("name", out var n) ? (n.GetString() ?? $"Mat_{idx}") : $"Mat_{idx}";
            var bcf = Vector4.One;
            float metallic = 1f;
            float roughness = 1f;
            int bcImg = -1;
            int mrImg = -1;

            if (el.TryGetProperty("pbrMetallicRoughness", out var pbr))
            {
                if (pbr.TryGetProperty("baseColorFactor", out var cf) && cf.GetArrayLength() == 4)
                {
                    bcf = new Vector4(cf[0].GetSingle(), cf[1].GetSingle(), cf[2].GetSingle(), cf[3].GetSingle());
                }
                if (pbr.TryGetProperty("metallicFactor", out var mf))
                {
                    metallic = mf.GetSingle();
                }
                if (pbr.TryGetProperty("roughnessFactor", out var rf))
                {
                    roughness = rf.GetSingle();
                }
                bcImg = ResolveTexImg(pbr, "baseColorTexture");
                mrImg = ResolveTexImg(pbr, "metallicRoughnessTexture");
            }

            int normImg = ResolveTexImg(el, "normalTexture");
            bool ds = el.TryGetProperty("doubleSided", out var dsProp) && dsProp.GetBoolean();
            int alphaMode = el.TryGetProperty("alphaMode", out var alphaModeProp)
                ? alphaModeProp.GetString() switch { "MASK" => 1, "BLEND" => 2, _ => 0 }
                : 0;
            float alphaCutoff = el.TryGetProperty("alphaCutoff", out var alphaCutoffProp)
                ? Math.Clamp(alphaCutoffProp.GetSingle(), 0f, 1f)
                : 0.5f;
            string? bcImgName = (uint)bcImg < (uint)images.Length ? images[bcImg].Name : null;
            string? normImgName = (uint)normImg < (uint)images.Length ? images[normImg].Name : null;
            var region = ClassifyMaterialRegion(name, bcImgName, normImgName);

            list[idx++] = new WalkCharacterMaterial(name, bcf, metallic, roughness, bcImg, mrImg, normImg, ds, region, alphaMode, alphaCutoff);
        }
        return list;
    }

    private static Dictionary<string, WalkCharacterAnimationClip> ParseAnimations(
        JsonElement root,
        Dictionary<int, int> nodeToJoint,
        int jointCount,
        Dictionary<int, (int Offset, int Count)> nodeToMorphRange,
        GlbAccessor[] accessors,
        GlbBufferView[] bufferViews,
        byte[] binChunk)
    {
        var clips = new Dictionary<string, WalkCharacterAnimationClip>(StringComparer.OrdinalIgnoreCase);
        if (!root.TryGetProperty("animations", out var animsEl))
        {
            return clips;
        }

        // Cache time arrays by input accessor index so shared time buffers aren't duplicated
        var timeCache = new Dictionary<int, float[]>();

        foreach (var animEl in animsEl.EnumerateArray())
        {
            string name = animEl.TryGetProperty("name", out var n) ? (n.GetString() ?? $"Anim_{clips.Count}") : $"Anim_{clips.Count}";
            var samplersEl = animEl.GetProperty("samplers");
            int samplerCount = samplersEl.GetArrayLength();
            var samplerIn = new int[samplerCount];
            var samplerOut = new int[samplerCount];
            int si = 0;
            foreach (var sEl in samplersEl.EnumerateArray())
            {
                samplerIn[si] = ValidateAccessorIndex(sEl.GetProperty("input").GetInt32(), accessors.Length);
                samplerOut[si] = ValidateAccessorIndex(sEl.GetProperty("output").GetInt32(), accessors.Length);
                si++;
            }

            var tTimes = new float[]?[jointCount];
            var tVals = new Vector3[]?[jointCount];
            var rTimes = new float[]?[jointCount];
            var rVals = new Quaternion[]?[jointCount];
            var sTimes = new float[]?[jointCount];
            var sVals = new Vector3[]?[jointCount];
            List<WalkCharacterMorphWeightTrack>? morphTracks = null;

            float maxDuration = 0f;

            foreach (var chEl in animEl.GetProperty("channels").EnumerateArray())
            {
                var target = chEl.GetProperty("target");
                if (!target.TryGetProperty("node", out var nodeProp)) continue;
                int nid = nodeProp.GetInt32();
                string path = target.GetProperty("path").GetString() ?? string.Empty;
                int sIdx = chEl.GetProperty("sampler").GetInt32();
                if ((uint)sIdx >= (uint)samplerCount)
                {
                    throw new InvalidDataException($"GLB animation '{name}' channel references invalid sampler {sIdx}.");
                }
                int inAccIdx = samplerIn[sIdx];
                int outAccIdx = samplerOut[sIdx];

                bool isWeights = string.Equals(path, "weights", StringComparison.Ordinal);
                if (isWeights)
                {
                    if (!nodeToMorphRange.TryGetValue(nid, out var range) || range.Count <= 0) continue;
                    if (!timeCache.TryGetValue(inAccIdx, out var wTimes))
                    {
                        var inAcc = accessors[inAccIdx];
                        ValidateFloatAccessorBounds(in inAcc, bufferViews, "SCALAR", 1, name, "input", inAccIdx);
                        wTimes = new float[inAcc.Count];
                        for (int k = 0; k < inAcc.Count; k++)
                        {
                            wTimes[k] = ReadScalarFloat(inAcc, bufferViews, binChunk, k);
                        }
                        timeCache[inAccIdx] = wTimes;
                    }
                    if (wTimes.Length > 0 && wTimes[^1] > maxDuration)
                    {
                        maxDuration = wTimes[^1];
                    }
                    var wOutAcc = accessors[outAccIdx];
                    ValidateFloatAccessorBounds(in wOutAcc, bufferViews, "SCALAR", 1, name, "weights output", outAccIdx);
                    if (wTimes.Length > 0 && (long)wOutAcc.Count < (long)range.Count * wTimes.Length)
                    {
                        throw new InvalidDataException($"GLB animation '{name}' weights output accessor {outAccIdx} count {wOutAcc.Count} is smaller than required {(long)range.Count * wTimes.Length}.");
                    }
                    var wArr = new float[wOutAcc.Count];
                    for (int k = 0; k < wOutAcc.Count; k++)
                    {
                        wArr[k] = ReadScalarFloat(wOutAcc, bufferViews, binChunk, k);
                    }
                    morphTracks ??= new List<WalkCharacterMorphWeightTrack>();
                    morphTracks.Add(new WalkCharacterMorphWeightTrack(range.Offset, range.Count, wTimes, wArr));
                    continue;
                }

                if (!nodeToJoint.TryGetValue(nid, out int jointIdx)) continue;

                if (!timeCache.TryGetValue(inAccIdx, out var times))
                {
                    var inAcc = accessors[inAccIdx];
                    ValidateFloatAccessorBounds(in inAcc, bufferViews, "SCALAR", 1, name, "input", inAccIdx);
                    times = new float[inAcc.Count];
                    for (int k = 0; k < inAcc.Count; k++)
                    {
                        times[k] = ReadScalarFloat(inAcc, bufferViews, binChunk, k);
                    }
                    timeCache[inAccIdx] = times;
                }

                if (times.Length > 0 && times[^1] > maxDuration)
                {
                    maxDuration = times[^1];
                }

                var outAcc = accessors[outAccIdx];
                if (string.Equals(path, "translation", StringComparison.Ordinal))
                {
                    ValidateFloatAccessorBounds(in outAcc, bufferViews, "VEC3", 3, name, "translation output", outAccIdx);
                    if (times.Length > 0 && outAcc.Count < times.Length)
                    {
                        throw new InvalidDataException($"GLB animation '{name}' translation output accessor {outAccIdx} count {outAcc.Count} is smaller than input count {times.Length}.");
                    }
                    var arr = new Vector3[outAcc.Count];
                    for (int k = 0; k < outAcc.Count; k++)
                    {
                        arr[k] = ReadVec3(outAcc, bufferViews, binChunk, k);
                    }
                    tTimes[jointIdx] = times;
                    tVals[jointIdx] = arr;
                }
                else if (string.Equals(path, "rotation", StringComparison.Ordinal))
                {
                    ValidateFloatAccessorBounds(in outAcc, bufferViews, "VEC4", 4, name, "rotation output", outAccIdx);
                    if (times.Length > 0 && outAcc.Count < times.Length)
                    {
                        throw new InvalidDataException($"GLB animation '{name}' rotation output accessor {outAccIdx} count {outAcc.Count} is smaller than input count {times.Length}.");
                    }
                    var arr = new Quaternion[outAcc.Count];
                    for (int k = 0; k < outAcc.Count; k++)
                    {
                        arr[k] = Quaternion.Normalize(ReadQuat(outAcc, bufferViews, binChunk, k));
                    }
                    rTimes[jointIdx] = times;
                    rVals[jointIdx] = arr;
                }
                else if (string.Equals(path, "scale", StringComparison.Ordinal))
                {
                    ValidateFloatAccessorBounds(in outAcc, bufferViews, "VEC3", 3, name, "scale output", outAccIdx);
                    if (times.Length > 0 && outAcc.Count < times.Length)
                    {
                        throw new InvalidDataException($"GLB animation '{name}' scale output accessor {outAccIdx} count {outAcc.Count} is smaller than input count {times.Length}.");
                    }
                    var arr = new Vector3[outAcc.Count];
                    for (int k = 0; k < outAcc.Count; k++)
                    {
                        arr[k] = ReadVec3(outAcc, bufferViews, binChunk, k);
                    }
                    sTimes[jointIdx] = times;
                    sVals[jointIdx] = arr;
                }
            }

            var tracks = new WalkCharacterJointTrack?[jointCount];
            for (int j = 0; j < jointCount; j++)
            {
                if (tVals[j] != null || rVals[j] != null || sVals[j] != null)
                {
                    tracks[j] = new WalkCharacterJointTrack(j, tTimes[j], tVals[j], rTimes[j], rVals[j], sTimes[j], sVals[j]);
                }
            }

            clips[name] = new WalkCharacterAnimationClip(name, maxDuration, tracks, morphTracks?.ToArray());
        }

        return clips;
    }

    private static void ValidateFloatAccessorBounds(
        in GlbAccessor acc,
        GlbBufferView[] bvs,
        string expectedType,
        int components,
        string animName,
        string role,
        int accIdx)
    {
        if (acc.ComponentType != 5126 || !string.Equals(acc.Type, expectedType, StringComparison.Ordinal) || acc.Count < 0)
        {
            throw new InvalidDataException($"GLB animation '{animName}' {role} accessor {accIdx} must be non-negative FLOAT {expectedType} (componentType={acc.ComponentType}, type={acc.Type}, count={acc.Count}).");
        }
        if (acc.Count == 0)
        {
            return;
        }
        if ((uint)acc.BufferView >= (uint)bvs.Length)
        {
            throw new InvalidDataException($"GLB animation '{animName}' {role} accessor {accIdx} references invalid bufferView {acc.BufferView}.");
        }
        var bv = bvs[acc.BufferView];
        if (acc.ByteOffset < 0 || bv.ByteOffset < 0 || bv.ByteLength < 0 || bv.ByteStride < 0)
        {
            throw new InvalidDataException($"GLB animation '{animName}' {role} accessor {accIdx} has invalid bufferView bounds.");
        }
        int elemSize = ComponentByteSize(acc.ComponentType) * components;
        int stride = bv.ByteStride > 0 ? bv.ByteStride : elemSize;
        long lastEnd = (long)acc.ByteOffset + (long)(acc.Count - 1) * stride + elemSize;
        if (lastEnd < 0 || lastEnd > bv.ByteLength)
        {
            throw new InvalidDataException($"GLB animation '{animName}' {role} accessor {accIdx} exceeds bufferView byteLength ({lastEnd} > {bv.ByteLength}).");
        }
    }

    private static void ReadExact(Stream stream, Span<byte> buffer)
    {
        int readTotal = 0;
        while (readTotal < buffer.Length)
        {
            int n = stream.Read(buffer[readTotal..]);
            if (n <= 0)
            {
                throw new EndOfStreamException("Unexpected end of GLB stream.");
            }
            readTotal += n;
        }
    }

    private static int ComponentByteSize(int componentType) => componentType switch
    {
        5120 or 5121 => 1,
        5122 or 5123 => 2,
        5125 or 5126 => 4,
        _ => throw new InvalidDataException($"Unsupported glTF componentType {componentType}.")
    };

    private static int ElementOffset(in GlbAccessor acc, GlbBufferView[] bvs, int elemIndex, int components)
    {
        if ((uint)acc.BufferView >= (uint)bvs.Length)
        {
            throw new InvalidDataException($"GLB accessor references invalid bufferView {acc.BufferView}.");
        }
        if (acc.ByteOffset < 0 || elemIndex < 0)
        {
            throw new InvalidDataException("GLB accessor offset or element index is negative.");
        }
        var bv = bvs[acc.BufferView];
        if (bv.ByteOffset < 0 || bv.ByteLength < 0 || bv.ByteStride < 0)
        {
            throw new InvalidDataException("GLB bufferView bounds are invalid.");
        }
        int elemSize = ComponentByteSize(acc.ComponentType) * components;
        int stride = bv.ByteStride > 0 ? bv.ByteStride : elemSize;
        long offset = (long)bv.ByteOffset + acc.ByteOffset + (long)elemIndex * stride;
        long bvEnd = (long)bv.ByteOffset + bv.ByteLength;
        if (offset < 0 || offset + elemSize > bvEnd || offset > int.MaxValue)
        {
            throw new InvalidDataException("GLB accessor element offset exceeds bufferView bounds.");
        }
        return (int)offset;
    }

    private static float ReadScalarFloat(in GlbAccessor acc, GlbBufferView[] bvs, byte[] bin, int index)
    {
        int off = ElementOffset(in acc, bvs, index, 1);
        return BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(off, 4));
    }

    private static Vector2 ReadVec2(in GlbAccessor acc, GlbBufferView[] bvs, byte[] bin, int index)
    {
        int off = ElementOffset(in acc, bvs, index, 2);
        var span = bin.AsSpan(off, 8);
        return new Vector2(
            BinaryPrimitives.ReadSingleLittleEndian(span[0..4]),
            BinaryPrimitives.ReadSingleLittleEndian(span[4..8]));
    }

    private static Vector3 ReadVec3(in GlbAccessor acc, GlbBufferView[] bvs, byte[] bin, int index)
    {
        int off = ElementOffset(in acc, bvs, index, 3);
        var span = bin.AsSpan(off, 12);
        return new Vector3(
            BinaryPrimitives.ReadSingleLittleEndian(span[0..4]),
            BinaryPrimitives.ReadSingleLittleEndian(span[4..8]),
            BinaryPrimitives.ReadSingleLittleEndian(span[8..12]));
    }

    private static Quaternion ReadQuat(in GlbAccessor acc, GlbBufferView[] bvs, byte[] bin, int index)
    {
        int off = ElementOffset(in acc, bvs, index, 4);
        var span = bin.AsSpan(off, 16);
        return new Quaternion(
            BinaryPrimitives.ReadSingleLittleEndian(span[0..4]),
            BinaryPrimitives.ReadSingleLittleEndian(span[4..8]),
            BinaryPrimitives.ReadSingleLittleEndian(span[8..12]),
            BinaryPrimitives.ReadSingleLittleEndian(span[12..16]));
    }

    private static Vector4 ReadJointVec4(in GlbAccessor acc, GlbBufferView[] bvs, byte[] bin, int index)
    {
        int off = ElementOffset(in acc, bvs, index, 4);
        return acc.ComponentType switch
        {
            5121 => new Vector4(bin[off], bin[off + 1], bin[off + 2], bin[off + 3]),
            5123 => new Vector4(
                BinaryPrimitives.ReadUInt16LittleEndian(bin.AsSpan(off, 2)),
                BinaryPrimitives.ReadUInt16LittleEndian(bin.AsSpan(off + 2, 2)),
                BinaryPrimitives.ReadUInt16LittleEndian(bin.AsSpan(off + 4, 2)),
                BinaryPrimitives.ReadUInt16LittleEndian(bin.AsSpan(off + 6, 2))),
            _ => throw new InvalidDataException($"Unsupported JOINTS_0 componentType {acc.ComponentType}.")
        };
    }

    private static Vector4 ReadWeightVec4(in GlbAccessor acc, GlbBufferView[] bvs, byte[] bin, int index)
    {
        int off = ElementOffset(in acc, bvs, index, 4);
        return acc.ComponentType switch
        {
            5126 => new Vector4(
                BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(off, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(off + 4, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(off + 8, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(off + 12, 4))),
            5121 => new Vector4(bin[off] / 255f, bin[off + 1] / 255f, bin[off + 2] / 255f, bin[off + 3] / 255f),
            5123 => new Vector4(
                BinaryPrimitives.ReadUInt16LittleEndian(bin.AsSpan(off, 2)) / 65535f,
                BinaryPrimitives.ReadUInt16LittleEndian(bin.AsSpan(off + 2, 2)) / 65535f,
                BinaryPrimitives.ReadUInt16LittleEndian(bin.AsSpan(off + 4, 2)) / 65535f,
                BinaryPrimitives.ReadUInt16LittleEndian(bin.AsSpan(off + 6, 2)) / 65535f),
            _ => throw new InvalidDataException($"Unsupported WEIGHTS_0 componentType {acc.ComponentType}.")
        };
    }

    private static uint ReadIndex(in GlbAccessor acc, GlbBufferView[] bvs, byte[] bin, int index)
    {
        int off = ElementOffset(in acc, bvs, index, 1);
        return acc.ComponentType switch
        {
            5121 => bin[off],
            5123 => BinaryPrimitives.ReadUInt16LittleEndian(bin.AsSpan(off, 2)),
            5125 => BinaryPrimitives.ReadUInt32LittleEndian(bin.AsSpan(off, 4)),
            _ => throw new InvalidDataException($"Unsupported index componentType {acc.ComponentType}.")
        };
    }

    private static void ReadMat4Accessor(in GlbAccessor acc, GlbBufferView[] bvs, byte[] bin, Matrix4x4[] dst)
    {
        int count = Math.Min(acc.Count, dst.Length);
        for (int i = 0; i < count; i++)
        {
            int off = ElementOffset(in acc, bvs, i, 16);
            var s = bin.AsSpan(off, 64);
            // glTF column-major floats [0..15] have translation in [12..14], which maps directly
            // to System.Numerics.Matrix4x4 row-vector layout (M41..M43).
            dst[i] = new Matrix4x4(
                BinaryPrimitives.ReadSingleLittleEndian(s[0..4]),
                BinaryPrimitives.ReadSingleLittleEndian(s[4..8]),
                BinaryPrimitives.ReadSingleLittleEndian(s[8..12]),
                BinaryPrimitives.ReadSingleLittleEndian(s[12..16]),
                BinaryPrimitives.ReadSingleLittleEndian(s[16..20]),
                BinaryPrimitives.ReadSingleLittleEndian(s[20..24]),
                BinaryPrimitives.ReadSingleLittleEndian(s[24..28]),
                BinaryPrimitives.ReadSingleLittleEndian(s[28..32]),
                BinaryPrimitives.ReadSingleLittleEndian(s[32..36]),
                BinaryPrimitives.ReadSingleLittleEndian(s[36..40]),
                BinaryPrimitives.ReadSingleLittleEndian(s[40..44]),
                BinaryPrimitives.ReadSingleLittleEndian(s[44..48]),
                BinaryPrimitives.ReadSingleLittleEndian(s[48..52]),
                BinaryPrimitives.ReadSingleLittleEndian(s[52..56]),
                BinaryPrimitives.ReadSingleLittleEndian(s[56..60]),
                BinaryPrimitives.ReadSingleLittleEndian(s[60..64]));
        }
    }
}
