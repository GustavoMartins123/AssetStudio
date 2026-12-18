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
    bool DoubleSided);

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

public sealed class WalkCharacterAnimationClip
{
    public WalkCharacterAnimationClip(string name, float durationSeconds, WalkCharacterJointTrack?[] tracksByJoint)
    {
        Name = name;
        DurationSeconds = durationSeconds;
        TracksByJoint = tracksByJoint;
    }

    public string Name { get; }
    public float DurationSeconds { get; }
    public WalkCharacterJointTrack?[] TracksByJoint { get; }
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
    /// pos(3) + normal(3) + uv(2) + joints(4) + weights(4) = 16 floats (64 bytes).
    /// </summary>
    public const int VertexFloatStride = 16;
    public const int MaxSupportedJoints = 65;

    private float[] _interleavedVertices;
    private uint[] _indices;
    private WalkCharacterDrawBatch[] _batches;
    private WalkCharacterMaterial[] _materials;
    private WalkCharacterImageData[] _images;

    private string[] _jointNames;
    private int[] _jointParents;
    private int[] _jointEvaluationOrder;
    private Vector3[] _restTranslations;
    private Quaternion[] _restRotations;
    private Vector3[] _restScales;
    private Matrix4x4[] _inverseBindMatrices;
    private Dictionary<string, WalkCharacterAnimationClip> _animations;
    private bool _disposed;

    public string SourcePath { get; }
    public int VertexCount { get; private set; }
    public int IndexCount { get; private set; }
    public int JointCount { get; private set; }
    public Vector3 BoundsMin { get; }
    public Vector3 BoundsMax { get; }
    public WalkCharacterHumanoidRig HumanoidRig { get; }
    public bool HasCpuGeometry => !_disposed && _interleavedVertices.Length > 0 && _indices.Length > 0;
    public bool IsDisposed => _disposed;

    public ReadOnlySpan<float> InterleavedVertices => _interleavedVertices;
    public ReadOnlySpan<uint> Indices => _indices;
    public ReadOnlySpan<WalkCharacterDrawBatch> DrawBatches => _batches;
    public ReadOnlySpan<WalkCharacterMaterial> Materials => _materials;
    public IReadOnlyList<WalkCharacterImageData> Images => _images;

    public ReadOnlySpan<string> JointNames => _jointNames;
    public ReadOnlySpan<int> JointParents => _jointParents;
    public ReadOnlySpan<int> JointEvaluationOrder => _jointEvaluationOrder;
    public ReadOnlySpan<Vector3> RestTranslations => _restTranslations;
    public ReadOnlySpan<Quaternion> RestRotations => _restRotations;
    public ReadOnlySpan<Vector3> RestScales => _restScales;
    public ReadOnlySpan<Matrix4x4> InverseBindMatrices => _inverseBindMatrices;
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
                + (long)_jointParents.Length * (sizeof(int) * 2 + 12 + 16 + 12 + 64);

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
            }

            return total;
        }
    }

    private Scene3DWalkCharacterAsset(
        string sourcePath,
        float[] interleavedVertices,
        uint[] indices,
        WalkCharacterDrawBatch[] batches,
        WalkCharacterMaterial[] materials,
        WalkCharacterImageData[] images,
        string[] jointNames,
        int[] jointParents,
        int[] jointEvaluationOrder,
        Vector3[] restTranslations,
        Quaternion[] restRotations,
        Vector3[] restScales,
        Matrix4x4[] inverseBindMatrices,
        Dictionary<string, WalkCharacterAnimationClip> animations,
        Vector3 boundsMin,
        Vector3 boundsMax,
        WalkCharacterHumanoidRig humanoidRig)
    {
        SourcePath = sourcePath;
        _interleavedVertices = interleavedVertices;
        _indices = indices;
        _batches = batches;
        _materials = materials;
        _images = images;
        _jointNames = jointNames;
        _jointParents = jointParents;
        _jointEvaluationOrder = jointEvaluationOrder;
        _restTranslations = restTranslations;
        _restRotations = restRotations;
        _restScales = restScales;
        _inverseBindMatrices = inverseBindMatrices;
        _animations = animations;
        VertexCount = interleavedVertices.Length / VertexFloatStride;
        IndexCount = indices.Length;
        JointCount = jointNames.Length;
        BoundsMin = boundsMin;
        BoundsMax = boundsMax;
        HumanoidRig = humanoidRig;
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
        _materials = Array.Empty<WalkCharacterMaterial>();
        _images = Array.Empty<WalkCharacterImageData>();
        _jointNames = Array.Empty<string>();
        _jointParents = Array.Empty<int>();
        _jointEvaluationOrder = Array.Empty<int>();
        _restTranslations = Array.Empty<Vector3>();
        _restRotations = Array.Empty<Quaternion>();
        _restScales = Array.Empty<Vector3>();
        _inverseBindMatrices = Array.Empty<Matrix4x4>();
        _animations.Clear();
        VertexCount = 0;
        IndexCount = 0;
        JointCount = 0;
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

    public static Scene3DWalkCharacterAsset LoadFromGlbFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            throw new FileNotFoundException("Walk character GLB asset not found.", filePath);
        }

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return LoadFromGlbStream(fs, filePath);
    }

    public static Scene3DWalkCharacterAsset LoadFromGlbStream(Stream stream, string sourcePath = "<stream>")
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

        var bufferViews = ParseBufferViews(root);
        var accessors = ParseAccessors(root);
        var nodes = ParseNodes(root);
        var textures = ParseTextures(root);
        var images = ParseImages(root, bufferViews, binChunk);
        var materials = ParseMaterials(root, textures);

        // Parse primary skin & joint hierarchy
        if (!root.TryGetProperty("skins", out var skinsEl) || skinsEl.GetArrayLength() == 0)
        {
            throw new InvalidDataException("Walk character GLB has no skin definition.");
        }

        var skin0 = skinsEl[0];
        var jointsEl = skin0.GetProperty("joints");
        int jointCount = jointsEl.GetArrayLength();
        if (jointCount <= 0 || jointCount > MaxSupportedJoints)
        {
            throw new InvalidDataException($"Walk character skin joint count {jointCount} is outside [1..{MaxSupportedJoints}].");
        }

        var jointNodeIndices = new int[jointCount];
        var nodeToJoint = new Dictionary<int, int>(jointCount);
        for (int i = 0; i < jointCount; i++)
        {
            int nid = jointsEl[i].GetInt32();
            jointNodeIndices[i] = nid;
            nodeToJoint[nid] = i;
        }

        var jointNames = new string[jointCount];
        var jointParents = new int[jointCount];
        Array.Fill(jointParents, -1);
        var restTranslations = new Vector3[jointCount];
        var restRotations = new Quaternion[jointCount];
        var restScales = new Vector3[jointCount];

        for (int j = 0; j < jointCount; j++)
        {
            var n = nodes[jointNodeIndices[j]];
            jointNames[j] = n.Name;
            restTranslations[j] = n.Translation;
            restRotations[j] = n.Rotation;
            restScales[j] = n.Scale;
            for (int c = 0; c < n.Children.Length; c++)
            {
                if (nodeToJoint.TryGetValue(n.Children[c], out int childJoint))
                {
                    jointParents[childJoint] = j;
                }
            }
        }

        var evalOrder = BuildTopologicalJointOrder(jointParents);
        var inverseBindMatrices = new Matrix4x4[jointCount];
        if (skin0.TryGetProperty("inverseBindMatrices", out var ibmEl))
        {
            ReadMat4Accessor(accessors[ibmEl.GetInt32()], bufferViews, binChunk, inverseBindMatrices);
        }
        else
        {
            Array.Fill(inverseBindMatrices, Matrix4x4.Identity);
        }

        // Parse all meshes/primitives into a single interleaved vertex & index buffer with draw batches
        if (!root.TryGetProperty("meshes", out var meshesEl) || meshesEl.GetArrayLength() == 0)
        {
            throw new InvalidDataException("Walk character GLB has no meshes.");
        }

        int totalVertices = 0;
        int totalIndices = 0;
        int batchCount = 0;
        foreach (var meshEl in meshesEl.EnumerateArray())
        {
            foreach (var primEl in meshEl.GetProperty("primitives").EnumerateArray())
            {
                var attrs = primEl.GetProperty("attributes");
                int posAccIdx = attrs.GetProperty("POSITION").GetInt32();
                int vc = accessors[posAccIdx].Count;
                int ic = primEl.TryGetProperty("indices", out var idxProp)
                    ? accessors[idxProp.GetInt32()].Count
                    : vc;
                totalVertices += vc;
                totalIndices += ic;
                batchCount++;
            }
        }

        var interleaved = new float[totalVertices * VertexFloatStride];
        var indices = new uint[totalIndices];
        var batches = new WalkCharacterDrawBatch[batchCount];

        var bMin = new Vector3(float.PositiveInfinity);
        var bMax = new Vector3(float.NegativeInfinity);

        int vCursor = 0;
        int iCursor = 0;
        int bCursor = 0;

        foreach (var meshEl in meshesEl.EnumerateArray())
        {
            foreach (var primEl in meshEl.GetProperty("primitives").EnumerateArray())
            {
                var attrs = primEl.GetProperty("attributes");
                int posAccIdx = attrs.GetProperty("POSITION").GetInt32();
                int nrmAccIdx = attrs.TryGetProperty("NORMAL", out var nProp) ? nProp.GetInt32() : -1;
                int uvAccIdx = attrs.TryGetProperty("TEXCOORD_0", out var uProp) ? uProp.GetInt32() : -1;
                int jntAccIdx = attrs.TryGetProperty("JOINTS_0", out var jProp) ? jProp.GetInt32() : -1;
                int wgtAccIdx = attrs.TryGetProperty("WEIGHTS_0", out var wProp) ? wProp.GetInt32() : -1;

                int vc = accessors[posAccIdx].Count;
                int baseVertex = vCursor;

                var posAcc = accessors[posAccIdx];
                var nrmAcc = nrmAccIdx >= 0 ? accessors[nrmAccIdx] : default;
                var uvAcc = uvAccIdx >= 0 ? accessors[uvAccIdx] : default;
                var jntAcc = jntAccIdx >= 0 ? accessors[jntAccIdx] : default;
                var wgtAcc = wgtAccIdx >= 0 ? accessors[wgtAccIdx] : default;

                for (int v = 0; v < vc; v++)
                {
                    var p = ReadVec3(posAcc, bufferViews, binChunk, v);
                    var n = nrmAccIdx >= 0 ? ReadVec3(nrmAcc, bufferViews, binChunk, v) : Vector3.UnitY;
                    var uv = uvAccIdx >= 0 ? ReadVec2(uvAcc, bufferViews, binChunk, v) : Vector2.Zero;
                    var j = jntAccIdx >= 0 ? ReadJointVec4(jntAcc, bufferViews, binChunk, v) : Vector4.Zero;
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

                batches[bCursor++] = new WalkCharacterDrawBatch(idxOffset, ic, matIdx);
                vCursor += vc;
            }
        }

        var animations = ParseAnimations(root, nodeToJoint, jointCount, accessors, bufferViews, binChunk);
        var humanoidRig = ResolveHumanoidRig(jointNames, jointParents, evalOrder, restTranslations, restRotations, restScales, bMin, bMax);

        return new Scene3DWalkCharacterAsset(
            sourcePath,
            interleaved,
            indices,
            batches,
            materials,
            images,
            jointNames,
            jointParents,
            evalOrder,
            restTranslations,
            restRotations,
            restScales,
            inverseBindMatrices,
            animations,
            bMin,
            bMax,
            humanoidRig);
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
    private readonly record struct GlbAccessor(int BufferView, int ByteOffset, int ComponentType, int Count, string Type);
    private readonly record struct GlbNode(string Name, Vector3 Translation, Quaternion Rotation, Vector3 Scale, int[] Children);

    private static GlbBufferView[] ParseBufferViews(JsonElement root)
    {
        var arr = root.GetProperty("bufferViews");
        var list = new GlbBufferView[arr.GetArrayLength()];
        int idx = 0;
        foreach (var el in arr.EnumerateArray())
        {
            int off = el.TryGetProperty("byteOffset", out var o) ? o.GetInt32() : 0;
            int len = el.GetProperty("byteLength").GetInt32();
            int stride = el.TryGetProperty("byteStride", out var s) ? s.GetInt32() : 0;
            list[idx++] = new GlbBufferView(off, len, stride);
        }
        return list;
    }

    private static GlbAccessor[] ParseAccessors(JsonElement root)
    {
        var arr = root.GetProperty("accessors");
        var list = new GlbAccessor[arr.GetArrayLength()];
        int idx = 0;
        foreach (var el in arr.EnumerateArray())
        {
            int bv = el.TryGetProperty("bufferView", out var b) ? b.GetInt32() : -1;
            int off = el.TryGetProperty("byteOffset", out var o) ? o.GetInt32() : 0;
            int ctype = el.GetProperty("componentType").GetInt32();
            int count = el.GetProperty("count").GetInt32();
            string type = el.GetProperty("type").GetString() ?? "SCALAR";
            list[idx++] = new GlbAccessor(bv, off, ctype, count, type);
        }
        return list;
    }

    private static GlbNode[] ParseNodes(JsonElement root)
    {
        var arr = root.GetProperty("nodes");
        var list = new GlbNode[arr.GetArrayLength()];
        int idx = 0;
        foreach (var el in arr.EnumerateArray())
        {
            string name = el.TryGetProperty("name", out var n) ? (n.GetString() ?? $"Node_{idx}") : $"Node_{idx}";
            var t = Vector3.Zero;
            if (el.TryGetProperty("translation", out var tp) && tp.GetArrayLength() == 3)
            {
                t = new Vector3(tp[0].GetSingle(), tp[1].GetSingle(), tp[2].GetSingle());
            }

            var r = Quaternion.Identity;
            if (el.TryGetProperty("rotation", out var rp) && rp.GetArrayLength() == 4)
            {
                r = Quaternion.Normalize(new Quaternion(rp[0].GetSingle(), rp[1].GetSingle(), rp[2].GetSingle(), rp[3].GetSingle()));
            }

            var s = Vector3.One;
            if (el.TryGetProperty("scale", out var sp) && sp.GetArrayLength() == 3)
            {
                s = new Vector3(sp[0].GetSingle(), sp[1].GetSingle(), sp[2].GetSingle());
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

            list[idx++] = new GlbNode(name, t, r, s, children);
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
                var bv = bufferViews[bvProp.GetInt32()];
                if (bv.ByteOffset >= 0 && bv.ByteLength > 0 && bv.ByteOffset + bv.ByteLength <= binChunk.Length)
                {
                    bytes = new byte[bv.ByteLength];
                    Buffer.BlockCopy(binChunk, bv.ByteOffset, bytes, 0, bv.ByteLength);
                }
            }

            list[idx++] = new WalkCharacterImageData(name, mime, bytes);
        }
        return list;
    }

    private static WalkCharacterMaterial[] ParseMaterials(JsonElement root, int[] textureToImage)
    {
        if (!root.TryGetProperty("materials", out var arr) || arr.GetArrayLength() == 0)
        {
            return [new WalkCharacterMaterial("Default", Vector4.One, 0f, 0.75f, -1, -1, -1, true)];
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

            list[idx++] = new WalkCharacterMaterial(name, bcf, metallic, roughness, bcImg, mrImg, normImg, ds);
        }
        return list;
    }

    private static Dictionary<string, WalkCharacterAnimationClip> ParseAnimations(
        JsonElement root,
        Dictionary<int, int> nodeToJoint,
        int jointCount,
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
                samplerIn[si] = sEl.GetProperty("input").GetInt32();
                samplerOut[si] = sEl.GetProperty("output").GetInt32();
                si++;
            }

            var tTimes = new float[]?[jointCount];
            var tVals = new Vector3[]?[jointCount];
            var rTimes = new float[]?[jointCount];
            var rVals = new Quaternion[]?[jointCount];
            var sTimes = new float[]?[jointCount];
            var sVals = new Vector3[]?[jointCount];

            float maxDuration = 0f;

            foreach (var chEl in animEl.GetProperty("channels").EnumerateArray())
            {
                var target = chEl.GetProperty("target");
                if (!target.TryGetProperty("node", out var nodeProp)) continue;
                int nid = nodeProp.GetInt32();
                if (!nodeToJoint.TryGetValue(nid, out int jointIdx)) continue;

                string path = target.GetProperty("path").GetString() ?? string.Empty;
                int sIdx = chEl.GetProperty("sampler").GetInt32();
                int inAccIdx = samplerIn[sIdx];
                int outAccIdx = samplerOut[sIdx];

                if (!timeCache.TryGetValue(inAccIdx, out var times))
                {
                    var inAcc = accessors[inAccIdx];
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

            clips[name] = new WalkCharacterAnimationClip(name, maxDuration, tracks);
        }

        return clips;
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
        var bv = bvs[acc.BufferView];
        int elemSize = ComponentByteSize(acc.ComponentType) * components;
        int stride = bv.ByteStride > 0 ? bv.ByteStride : elemSize;
        return bv.ByteOffset + acc.ByteOffset + elemIndex * stride;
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
