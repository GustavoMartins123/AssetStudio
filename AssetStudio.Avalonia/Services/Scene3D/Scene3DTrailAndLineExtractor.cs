#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using SkiaSharp;
using AsObject = AssetStudio.Object;
using AsRenderer = AssetStudio.Renderer;
using NumMat4 = System.Numerics.Matrix4x4;
using NumQuat = System.Numerics.Quaternion;
using NumVec2 = System.Numerics.Vector2;
using NumVec3 = System.Numerics.Vector3;
using NumVec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Scene3D;

public enum Scene3DLineAlignment
{
    View = 0,
    TransformZ = 1
}

public enum Scene3DLineTextureMode
{
    Stretch = 0,
    Tile = 1,
    DistributePerSegment = 2,
    RepeatPerSegment = 3,
    Static = 4
}

public sealed class Scene3DTrailOrLineData
{
    public ClassIDType SourceType { get; init; }
    public long PathId { get; init; }
    public long GameObjectPathId { get; init; }
    public string Name { get; init; } = string.Empty;
    public bool Enabled { get; init; } = true;
    public bool UseWorldSpace { get; init; } = true;
    public bool Loop { get; init; }
    public bool GenerateLightingData { get; init; }
    public uint SortingLayerID { get; init; }
    public int SortingOrder { get; init; }
    public int RenderQueue { get; init; } = 3000;
    public ParticleMaskInteraction MaskInteraction { get; init; } = ParticleMaskInteraction.None;
    public int MaterialFileId { get; init; }
    public long MaterialPathId { get; init; }
    public string MaterialName { get; init; } = string.Empty;
    public string ShaderName { get; init; } = string.Empty;
    public ParticleBlendMode BlendMode { get; init; } = ParticleBlendMode.AlphaBlend;
    public NumVec4 MaterialTint { get; init; } = NumVec4.One;
    public string? TextureKey { get; init; }
    public NumVec2 TextureScale { get; init; } = NumVec2.One;
    public NumVec2 TextureOffset { get; init; } = NumVec2.Zero;
    public bool IsLitMaterial { get; init; }
    public NumVec3[] Positions { get; init; } = Array.Empty<NumVec3>();
    public float WidthMultiplier { get; init; } = 1f;
    public ParticleKeyframe[] WidthCurve { get; init; } = Array.Empty<ParticleKeyframe>();
    public ParticleGradient ColorGradient { get; init; } = new();
    public Scene3DLineAlignment Alignment { get; init; } = Scene3DLineAlignment.View;
    public Scene3DLineTextureMode TextureMode { get; init; } = Scene3DLineTextureMode.Stretch;
    public NumVec2 LineTextureScale { get; init; } = NumVec2.One;
    public float ShadowBias { get; init; }
    public int NumCornerVertices { get; init; }
    public int NumCapVertices { get; init; }
    public float Time { get; init; } = 5f;
    public float MinVertexDistance { get; init; } = 0.1f;
    public bool Emitting { get; init; } = true;
    public bool Autodestruct { get; init; }
    public NumMat4 WorldMatrix { get; init; } = NumMat4.Identity;
}

public static class Scene3DTrailAndLineExtractor
{
    private sealed class RendererBaseReader : AsRenderer
    {
        public RendererBaseReader(ObjectReader reader) : base(reader)
        {
        }
    }

    public static bool CanExtract(AsObject? obj)
    {
        return obj != null && (obj.type == ClassIDType.TrailRenderer || obj.type == ClassIDType.LineRenderer);
    }

    public static bool TryExtract(
        AsObject obj,
        ParticleAssetResolver? resolver,
        out Scene3DTrailOrLineData? data,
        Dictionary<string, SKBitmap>? textures = null)
    {
        data = null;
        if (!CanExtract(obj))
        {
            return false;
        }

        var fields = ReadFieldsWithFallback(obj, resolver);
        if (fields != null)
        {
            data = ExtractFromDictionary(obj, fields, resolver, textures);
            return data != null;
        }

        return TryExtractBinary(obj, resolver, textures, out data);
    }

    public static void BuildRibbonGeometry(
        Scene3DTrailOrLineData data,
        in NumMat4 worldMatrix,
        NumVec3 cameraEye,
        NumVec3 cameraForward,
        List<Scene3DParticleGpuVertex> outVertices,
        List<int> outIndices,
        float softInvFade = 0f,
        float distortionStrength = 0f,
        float litWeight = 0f)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(outVertices);
        ArgumentNullException.ThrowIfNull(outIndices);

        var rawPositions = data.Positions;
        if (rawPositions == null || rawPositions.Length < 2)
        {
            return;
        }

        bool isClosed = data.Loop && rawPositions.Length >= 3;
        var worldPoints = new List<NumVec3>(rawPositions.Length + data.NumCornerVertices * rawPositions.Length + 1);
        for (int i = 0; i < rawPositions.Length; i++)
        {
            var pt = data.UseWorldSpace ? rawPositions[i] : NumVec3.Transform(rawPositions[i], worldMatrix);
            worldPoints.Add(pt);
        }

        if (data.NumCornerVertices > 0 && worldPoints.Count >= 3)
        {
            worldPoints = SubdivideCorners(worldPoints, isClosed, data.NumCornerVertices);
        }

        int pointCount = worldPoints.Count;
        if (pointCount < 2)
        {
            return;
        }

        int segmentCount = isClosed ? pointCount : pointCount - 1;
        var arcLengths = new float[segmentCount + 1];
        for (int i = 1; i <= segmentCount; i++)
        {
            var a = worldPoints[i - 1];
            var b = worldPoints[i % pointCount];
            arcLengths[i] = arcLengths[i - 1] + (b - a).Length();
        }
        float totalArc = arcLengths[segmentCount];

        NumVec3 transformForward = NumVec3.TransformNormal(NumVec3.UnitZ, worldMatrix);
        transformForward = SafeNormalize(transformForward, NumVec3.UnitZ);

        int emittedRings = isClosed ? pointCount + 1 : pointCount;
        int baseVertex = outVertices.Count;
        float uScale = data.LineTextureScale.X * data.TextureScale.X;
        float vScale = data.LineTextureScale.Y * data.TextureScale.Y;
        if (!float.IsFinite(uScale) || MathF.Abs(uScale) <= 1e-6f) uScale = 1f;
        if (!float.IsFinite(vScale) || MathF.Abs(vScale) <= 1e-6f) vScale = 1f;

        NumVec3 prevSide = NumVec3.UnitX;

        for (int r = 0; r < emittedRings; r++)
        {
            int idx = r % pointCount;
            var pos = worldPoints[idx];
            NumVec3 tangent;
            if (!isClosed && r == 0)
            {
                tangent = worldPoints[1] - worldPoints[0];
            }
            else if (!isClosed && r == pointCount - 1)
            {
                tangent = worldPoints[pointCount - 1] - worldPoints[pointCount - 2];
            }
            else
            {
                int prevIdx = (idx - 1 + pointCount) % pointCount;
                int nextIdx = (idx + 1) % pointCount;
                tangent = worldPoints[nextIdx] - worldPoints[prevIdx];
            }
            tangent = SafeNormalize(tangent, NumVec3.UnitZ);

            NumVec3 faceNormal = data.Alignment == Scene3DLineAlignment.TransformZ
                ? -transformForward
                : SafeNormalize(cameraEye - pos, -cameraForward);

            var side = NumVec3.Cross(faceNormal, tangent);
            side = SafeNormalize(side, prevSide);
            prevSide = side;

            float normT = totalArc > 1e-6f
                ? Math.Clamp(arcLengths[r] / totalArc, 0f, 1f)
                : (emittedRings > 1 ? r / (float)(emittedRings - 1) : 0f);

            float widthMult = MathF.Max(0f, data.WidthMultiplier);
            float curveWidth = data.WidthCurve.Length > 0
                ? MathF.Max(0f, ParticleMinMaxCurve.EvaluateCurve(data.WidthCurve, normT))
                : 1f;
            float halfWidth = (widthMult * curveWidth) * 0.5f;

            var color = EvaluateGradientOrWhite(data.ColorGradient, normT) * data.MaterialTint;

            float uCoord = data.TextureMode switch
            {
                Scene3DLineTextureMode.Tile => (arcLengths[r] / MathF.Max(1e-4f, widthMult * curveWidth)) * uScale,
                Scene3DLineTextureMode.DistributePerSegment => (r / (float)Math.Max(1, segmentCount)) * uScale,
                Scene3DLineTextureMode.RepeatPerSegment => r * uScale,
                Scene3DLineTextureMode.Static => normT * uScale,
                _ => normT * uScale
            };
            uCoord += data.TextureOffset.X;
            float v0 = data.TextureOffset.Y;
            float v1 = vScale + data.TextureOffset.Y;

            outVertices.Add(new Scene3DParticleGpuVertex
            {
                Position = pos - side * halfWidth,
                Normal = faceNormal,
                Color = color,
                Uv0 = new NumVec2(uCoord, v0),
                Uv1 = new NumVec2(uCoord, v0),
                FrameBlend = 0f,
                SoftInvFade = softInvFade,
                DistortionStr = distortionStrength,
                LitWeight = litWeight
            });
            outVertices.Add(new Scene3DParticleGpuVertex
            {
                Position = pos + side * halfWidth,
                Normal = faceNormal,
                Color = color,
                Uv0 = new NumVec2(uCoord, v1),
                Uv1 = new NumVec2(uCoord, v1),
                FrameBlend = 0f,
                SoftInvFade = softInvFade,
                DistortionStr = distortionStrength,
                LitWeight = litWeight
            });

            if (r > 0)
            {
                int prev = baseVertex + (r - 1) * 2;
                int curr = baseVertex + r * 2;
                outIndices.Add(prev);
                outIndices.Add(prev + 1);
                outIndices.Add(curr);

                outIndices.Add(curr);
                outIndices.Add(prev + 1);
                outIndices.Add(curr + 1);
            }
        }

        if (!isClosed && data.NumCapVertices > 0)
        {
            AppendEndCap(
                worldPoints[0],
                SafeNormalize(worldPoints[0] - worldPoints[1], -NumVec3.UnitZ),
                data.Alignment == Scene3DLineAlignment.TransformZ ? -transformForward : SafeNormalize(cameraEye - worldPoints[0], -cameraForward),
                data.WidthMultiplier * (data.WidthCurve.Length > 0 ? ParticleMinMaxCurve.EvaluateCurve(data.WidthCurve, 0f) : 1f) * 0.5f,
                EvaluateGradientOrWhite(data.ColorGradient, 0f) * data.MaterialTint,
                data.NumCapVertices,
                new NumVec2(data.TextureOffset.X, 0.5f * vScale + data.TextureOffset.Y),
                outVertices,
                outIndices,
                softInvFade,
                distortionStrength,
                litWeight);

            AppendEndCap(
                worldPoints[pointCount - 1],
                SafeNormalize(worldPoints[pointCount - 1] - worldPoints[pointCount - 2], NumVec3.UnitZ),
                data.Alignment == Scene3DLineAlignment.TransformZ ? -transformForward : SafeNormalize(cameraEye - worldPoints[pointCount - 1], -cameraForward),
                data.WidthMultiplier * (data.WidthCurve.Length > 0 ? ParticleMinMaxCurve.EvaluateCurve(data.WidthCurve, 1f) : 1f) * 0.5f,
                EvaluateGradientOrWhite(data.ColorGradient, 1f) * data.MaterialTint,
                data.NumCapVertices,
                new NumVec2(uScale + data.TextureOffset.X, 0.5f * vScale + data.TextureOffset.Y),
                outVertices,
                outIndices,
                softInvFade,
                distortionStrength,
                litWeight);
        }
    }

    private static List<NumVec3> SubdivideCorners(List<NumVec3> pts, bool closed, int cornerVerts)
    {
        int n = pts.Count;
        var result = new List<NumVec3>(n + cornerVerts * n);
        for (int i = 0; i < n; i++)
        {
            if (!closed && (i == 0 || i == n - 1))
            {
                result.Add(pts[i]);
                continue;
            }
            var prev = pts[(i - 1 + n) % n];
            var curr = pts[i];
            var next = pts[(i + 1) % n];
            var dIn = prev - curr;
            var dOut = next - curr;
            float lenIn = dIn.Length();
            float lenOut = dOut.Length();
            float bevel = MathF.Min(lenIn, lenOut) * 0.25f;
            if (bevel <= 1e-4f)
            {
                result.Add(curr);
                continue;
            }
            var pA = curr + (dIn / lenIn) * bevel;
            var pB = curr + (dOut / lenOut) * bevel;
            for (int k = 0; k <= cornerVerts; k++)
            {
                float t = k / (float)cornerVerts;
                float u = 1f - t;
                result.Add(u * u * pA + 2f * u * t * curr + t * t * pB);
            }
        }
        return result;
    }

    private static void AppendEndCap(
        NumVec3 center,
        NumVec3 outwardDir,
        NumVec3 faceNormal,
        float radius,
        NumVec4 color,
        int capVerts,
        NumVec2 centerUv,
        List<Scene3DParticleGpuVertex> outVertices,
        List<int> outIndices,
        float softInvFade,
        float distortionStrength,
        float litWeight)
    {
        if (radius <= 1e-5f || capVerts < 1)
        {
            return;
        }
        var side = SafeNormalize(NumVec3.Cross(faceNormal, outwardDir), NumVec3.UnitX);
        int centerIdx = outVertices.Count;
        outVertices.Add(new Scene3DParticleGpuVertex
        {
            Position = center,
            Normal = faceNormal,
            Color = color,
            Uv0 = centerUv,
            Uv1 = centerUv,
            FrameBlend = 0f,
            SoftInvFade = softInvFade,
            DistortionStr = distortionStrength,
            LitWeight = litWeight
        });

        int segments = capVerts + 1;
        for (int s = 0; s <= segments; s++)
        {
            float angle = -MathF.PI * 0.5f + (MathF.PI * s) / segments;
            var offset = side * (MathF.Sin(angle) * radius) + outwardDir * (MathF.Cos(angle) * radius);
            outVertices.Add(new Scene3DParticleGpuVertex
            {
                Position = center + offset,
                Normal = faceNormal,
                Color = color,
                Uv0 = centerUv,
                Uv1 = centerUv,
                FrameBlend = 0f,
                SoftInvFade = softInvFade,
                DistortionStr = distortionStrength,
                LitWeight = litWeight
            });
            if (s > 0)
            {
                outIndices.Add(centerIdx);
                outIndices.Add(centerIdx + s);
                outIndices.Add(centerIdx + s + 1);
            }
        }
    }

    private static Scene3DTrailOrLineData? ExtractFromDictionary(
        AsObject obj,
        OrderedDictionary fields,
        ParticleAssetResolver? resolver,
        Dictionary<string, SKBitmap>? textures)
    {
        bool enabled = ReadBool(fields, "m_Enabled", true);
        uint sortingLayerId = ReadUInt(fields, "m_SortingLayerID", 0u);
        int sortingOrder = ReadInt(fields, "m_SortingOrder", 0);
        int maskRaw = ReadInt(fields, "m_MaskInteraction", 0);
        var maskInteraction = Enum.IsDefined(typeof(ParticleMaskInteraction), maskRaw)
            ? (ParticleMaskInteraction)maskRaw
            : ParticleMaskInteraction.None;

        int matFid = 0;
        long matPid = 0;
        if (TryGetValue(fields, "m_Materials", out var matsObj) && matsObj is IList mats && mats.Count > 0)
        {
            TryReadPPtr(mats[0], out matFid, out matPid);
        }

        long goPid = 0;
        if (TryGetValue(fields, "m_GameObject", out var goObj))
        {
            TryReadPPtr(goObj, out _, out goPid);
        }

        var paramsDict = GetDict(fields, "m_Parameters");
        float widthMult = paramsDict != null ? ReadFloat(paramsDict, "widthMultiplier", 1f) : ReadFloat(fields, "m_StartWidth", 1f);
        var widthCurve = paramsDict != null
            ? ParseAnimationCurve(GetDict(paramsDict, "widthCurve"))
            : Array.Empty<ParticleKeyframe>();
        var colorGrad = paramsDict != null
            ? ParseGradient(GetDict(paramsDict, "colorGradient"))
            : new ParticleGradient();
        int numCorners = paramsDict != null ? Math.Max(0, ReadInt(paramsDict, "numCornerVertices", 0)) : 0;
        int numCaps = paramsDict != null ? Math.Max(0, ReadInt(paramsDict, "numCapVertices", 0)) : 0;
        int alignRaw = paramsDict != null ? ReadInt(paramsDict, "alignment", 0) : 0;
        int texModeRaw = paramsDict != null ? ReadInt(paramsDict, "textureMode", 0) : 0;
        var lineTexScale = paramsDict != null ? ReadVec2(paramsDict, "textureScale", NumVec2.One) : NumVec2.One;
        float shadowBias = paramsDict != null ? ReadFloat(paramsDict, "shadowBias", 0f) : 0f;
        bool genLighting = paramsDict != null && ReadBool(paramsDict, "generateLightingData", false);

        var positions = Array.Empty<NumVec3>();
        if (TryGetValue(fields, "m_Positions", out var posObj) && posObj is IList posList && posList.Count > 0)
        {
            positions = new NumVec3[posList.Count];
            for (int i = 0; i < posList.Count; i++)
            {
                if (posList[i] is IDictionary pDict)
                {
                    positions[i] = new NumVec3(
                        ReadFloat(pDict, "x", 0f),
                        ReadFloat(pDict, "y", 0f),
                        ReadFloat(pDict, "z", 0f));
                }
            }
        }

        bool useWorldSpace = ReadBool(fields, "m_UseWorldSpace", true);
        bool loop = ReadBool(fields, "m_Loop", false);
        float time = ReadFloat(fields, "m_Time", 5f);
        float minVertexDist = ReadFloat(fields, "m_MinVertexDistance", 0.1f);
        bool emitting = ReadBool(fields, "m_Emitting", true);
        bool autodestruct = ReadBool(fields, "m_Autodestruct", false);

        string name = ResolveObjectName(obj, goPid, resolver);
        var worldMatrix = ResolveWorldMatrix(obj, goPid, resolver);
        ResolveMaterialInfo(
            obj.assetsFile, matFid, matPid, resolver, textures,
            out string matName, out string shaderName, out var blendMode,
            out var tint, out string? texKey, out var texScale, out var texOffset, out bool isLit, out int queue);

        return new Scene3DTrailOrLineData
        {
            SourceType = obj.type,
            PathId = obj.m_PathID,
            GameObjectPathId = goPid,
            Name = name,
            WorldMatrix = worldMatrix,
            Enabled = enabled,
            UseWorldSpace = useWorldSpace,
            Loop = loop,
            GenerateLightingData = genLighting,
            SortingLayerID = sortingLayerId,
            SortingOrder = sortingOrder,
            RenderQueue = queue,
            MaskInteraction = maskInteraction,
            MaterialFileId = matFid,
            MaterialPathId = matPid,
            MaterialName = matName,
            ShaderName = shaderName,
            BlendMode = blendMode,
            MaterialTint = tint,
            TextureKey = texKey,
            TextureScale = texScale,
            TextureOffset = texOffset,
            IsLitMaterial = isLit,
            Positions = positions,
            WidthMultiplier = MathF.Max(0f, SanitizeFinite(widthMult, 1f)),
            WidthCurve = widthCurve,
            ColorGradient = colorGrad,
            Alignment = Enum.IsDefined(typeof(Scene3DLineAlignment), alignRaw) ? (Scene3DLineAlignment)alignRaw : Scene3DLineAlignment.View,
            TextureMode = Enum.IsDefined(typeof(Scene3DLineTextureMode), texModeRaw) ? (Scene3DLineTextureMode)texModeRaw : Scene3DLineTextureMode.Stretch,
            LineTextureScale = lineTexScale,
            ShadowBias = SanitizeFinite(shadowBias, 0f),
            NumCornerVertices = numCorners,
            NumCapVertices = numCaps,
            Time = MathF.Max(0f, SanitizeFinite(time, 5f)),
            MinVertexDistance = MathF.Max(0f, SanitizeFinite(minVertexDist, 0.1f)),
            Emitting = emitting,
            Autodestruct = autodestruct
        };
    }

    private static bool TryExtractBinary(
        AsObject obj,
        ParticleAssetResolver? resolver,
        Dictionary<string, SKBitmap>? textures,
        out Scene3DTrailOrLineData? data)
    {
        data = null;
        try
        {
            var sf = obj.assetsFile;
            if (sf?.reader == null || sf.ObjectInfoDic == null || !sf.ObjectInfoDic.TryGetValue(obj.m_PathID, out var info) || info == null)
            {
                return false;
            }

            using var cloned = sf.reader.Clone();
            var reader = new ObjectReader(cloned, sf, info);
            reader.Reset();

            var baseRenderer = new RendererBaseReader(reader);
            long afterBasePos = reader.Position;
            var ver = reader.version;

            uint sortingLayerId = 0u;
            if (VersionAtLeast(ver, 4, 4))
            {
                long offset = afterBasePos - (VersionAtLeast(ver, 6000, 3) ? 12L : 8L);
                if (offset >= reader.byteStart && offset + 4 <= afterBasePos)
                {
                    reader.Position = offset;
                    sortingLayerId = reader.ReadUInt32();
                    reader.Position = afterBasePos;
                }
            }

            int matFid = 0;
            long matPid = 0;
            if (baseRenderer.m_Materials is { Length: > 0 } mats && mats[0] is { IsNull: false } mp0)
            {
                matFid = mp0.m_FileID;
                matPid = mp0.m_PathID;
            }

            NumVec3[] positions = Array.Empty<NumVec3>();
            float widthMult = 1f;
            ParticleKeyframe[] widthCurve = Array.Empty<ParticleKeyframe>();
            ParticleGradient colorGrad = new();
            int numCorners = 0;
            int numCaps = 0;
            int alignRaw = 0;
            int texModeRaw = 0;
            NumVec2 lineTexScale = NumVec2.One;
            float shadowBias = 0f;
            bool genLighting = false;
            bool useWorldSpace = true;
            bool loop = false;
            float time = 5f;
            float minVertDist = 0.1f;
            bool emitting = true;
            bool autodestruct = false;
            int maskInteractionRaw = baseRenderer.m_MaskInteraction;

            if (obj.type == ClassIDType.LineRenderer)
            {
                if (VersionAtLeast(ver, 5, 5))
                {
                    positions = ReadVec3Vector(reader);
                    ReadLineParameters(reader, ver, out widthMult, out widthCurve, out colorGrad, out numCorners, out numCaps, out alignRaw, out texModeRaw, out lineTexScale, out shadowBias, out genLighting);
                    if (reader.RemainingBytes >= 1) useWorldSpace = reader.ReadBoolean();
                    if (VersionAtLeast(ver, 5, 6) && reader.RemainingBytes >= 1) loop = reader.ReadBoolean();
                    if (VersionAtLeast(ver, 2022, 2) && reader.RemainingBytes >= 1) _ = reader.ReadBoolean(); // m_ApplyActiveColorSpace
                    reader.AlignStream();
                    if (VersionAtLeast(ver, 2022, 2) && !VersionAtLeast(ver, 6000, 3) && reader.RemainingBytes >= 4)
                    {
                        maskInteractionRaw = reader.ReadInt32();
                    }
                }
                else
                {
                    positions = ReadVec3Vector(reader);
                    if (reader.RemainingBytes >= 16)
                    {
                        float startW = reader.ReadSingle();
                        float endW = reader.ReadSingle();
                        widthMult = 1f;
                        widthCurve = new[]
                        {
                            new ParticleKeyframe(0f, SanitizeFinite(startW, 1f), 0f, 0f),
                            new ParticleKeyframe(1f, SanitizeFinite(endW, 1f), 0f, 0f)
                        };
                        var cStart = ReadColorRgba32(reader);
                        var cEnd = ReadColorRgba32(reader);
                        colorGrad = new ParticleGradient
                        {
                            ColorKeys = new[] { new ParticleColorKey(0f, cStart), new ParticleColorKey(1f, cEnd) },
                            AlphaKeys = new[] { new ParticleAlphaKey(0f, cStart.W), new ParticleAlphaKey(1f, cEnd.W) }
                        };
                    }
                    if (reader.RemainingBytes >= 1) useWorldSpace = reader.ReadBoolean();
                }
            }
            else
            {
                if (reader.RemainingBytes >= 4) time = reader.ReadSingle();
                if (VersionAtLeast(ver, 5, 5))
                {
                    ReadLineParameters(reader, ver, out widthMult, out widthCurve, out colorGrad, out numCorners, out numCaps, out alignRaw, out texModeRaw, out lineTexScale, out shadowBias, out genLighting);
                    if (reader.RemainingBytes >= 4) minVertDist = reader.ReadSingle();
                    if (VersionAtLeast(ver, 2022, 2) && !VersionAtLeast(ver, 6000, 3) && reader.RemainingBytes == 8)
                    {
                        maskInteractionRaw = reader.ReadInt32();
                    }
                    if (reader.RemainingBytes >= 1) autodestruct = reader.ReadBoolean();
                    if (VersionAtLeast(ver, 2018, 2) && reader.RemainingBytes >= 1) emitting = reader.ReadBoolean();
                    if (VersionAtLeast(ver, 2022, 2) && reader.RemainingBytes >= 1) _ = reader.ReadBoolean(); // m_ApplyActiveColorSpace
                    reader.AlignStream();
                }
                else
                {
                    if (reader.RemainingBytes >= 8)
                    {
                        float startW = reader.ReadSingle();
                        float endW = reader.ReadSingle();
                        widthMult = 1f;
                        widthCurve = new[]
                        {
                            new ParticleKeyframe(0f, SanitizeFinite(startW, 1f), 0f, 0f),
                            new ParticleKeyframe(1f, SanitizeFinite(endW, 1f), 0f, 0f)
                        };
                    }
                    if (reader.RemainingBytes >= 20)
                    {
                        var keys = new NumVec4[5];
                        for (int i = 0; i < 5; i++) keys[i] = ReadColorRgba32(reader);
                        colorGrad = new ParticleGradient
                        {
                            ColorKeys = new[]
                            {
                                new ParticleColorKey(0f, keys[0]),
                                new ParticleColorKey(0.25f, keys[1]),
                                new ParticleColorKey(0.5f, keys[2]),
                                new ParticleColorKey(0.75f, keys[3]),
                                new ParticleColorKey(1f, keys[4])
                            },
                            AlphaKeys = new[]
                            {
                                new ParticleAlphaKey(0f, keys[0].W),
                                new ParticleAlphaKey(0.25f, keys[1].W),
                                new ParticleAlphaKey(0.5f, keys[2].W),
                                new ParticleAlphaKey(0.75f, keys[3].W),
                                new ParticleAlphaKey(1f, keys[4].W)
                            }
                        };
                    }
                    if (reader.RemainingBytes >= 4) minVertDist = reader.ReadSingle();
                    if (reader.RemainingBytes >= 1) autodestruct = reader.ReadBoolean();
                }
            }

            long goPid = baseRenderer.m_GameObject?.m_PathID ?? 0L;
            string name = ResolveObjectName(obj, goPid, resolver);
            var worldMatrix = ResolveWorldMatrix(obj, goPid, resolver);
            ResolveMaterialInfo(
                sf, matFid, matPid, resolver, textures,
                out string matName, out string shaderName, out var blendMode,
                out var tint, out string? texKey, out var texScale, out var texOffset, out bool isLit, out int queue);

            data = new Scene3DTrailOrLineData
            {
                SourceType = obj.type,
                PathId = obj.m_PathID,
                GameObjectPathId = goPid,
                Name = name,
                WorldMatrix = worldMatrix,
                Enabled = baseRenderer.m_Enabled,
                UseWorldSpace = useWorldSpace,
                Loop = loop,
                GenerateLightingData = genLighting,
                SortingLayerID = sortingLayerId,
                SortingOrder = baseRenderer.m_SortingOrder,
                RenderQueue = queue,
                MaskInteraction = Enum.IsDefined(typeof(ParticleMaskInteraction), maskInteractionRaw) ? (ParticleMaskInteraction)maskInteractionRaw : ParticleMaskInteraction.None,
                MaterialFileId = matFid,
                MaterialPathId = matPid,
                MaterialName = matName,
                ShaderName = shaderName,
                BlendMode = blendMode,
                MaterialTint = tint,
                TextureKey = texKey,
                TextureScale = texScale,
                TextureOffset = texOffset,
                IsLitMaterial = isLit,
                Positions = positions,
                WidthMultiplier = MathF.Max(0f, SanitizeFinite(widthMult, 1f)),
                WidthCurve = widthCurve,
                ColorGradient = colorGrad,
                Alignment = Enum.IsDefined(typeof(Scene3DLineAlignment), alignRaw) ? (Scene3DLineAlignment)alignRaw : Scene3DLineAlignment.View,
                TextureMode = Enum.IsDefined(typeof(Scene3DLineTextureMode), texModeRaw) ? (Scene3DLineTextureMode)texModeRaw : Scene3DLineTextureMode.Stretch,
                LineTextureScale = lineTexScale,
                ShadowBias = SanitizeFinite(shadowBias, 0f),
                NumCornerVertices = Math.Max(0, numCorners),
                NumCapVertices = Math.Max(0, numCaps),
                Time = MathF.Max(0f, SanitizeFinite(time, 5f)),
                MinVertexDistance = MathF.Max(0f, SanitizeFinite(minVertDist, 0.1f)),
                Emitting = emitting,
                Autodestruct = autodestruct
            };
            return true;
        }
        catch
        {
            data = null;
            return false;
        }
    }

    private static void ReadLineParameters(
        ObjectReader reader,
        int[] ver,
        out float widthMult,
        out ParticleKeyframe[] widthCurve,
        out ParticleGradient colorGrad,
        out int numCorners,
        out int numCaps,
        out int alignment,
        out int textureMode,
        out NumVec2 textureScale,
        out float shadowBias,
        out bool generateLighting)
    {
        widthMult = reader.ReadSingle();
        widthCurve = ReadAnimationCurve(reader, ver);
        colorGrad = ReadGradient(reader, ver);
        numCorners = reader.ReadInt32();
        numCaps = reader.ReadInt32();
        alignment = reader.ReadInt32();
        textureMode = reader.ReadInt32();
        textureScale = NumVec2.One;
        if (VersionAtLeast(ver, 2022, 1))
        {
            float sx = reader.ReadSingle();
            float sy = reader.ReadSingle();
            textureScale = new NumVec2(
                float.IsFinite(sx) && MathF.Abs(sx) > 1e-6f ? sx : 1f,
                float.IsFinite(sy) && MathF.Abs(sy) > 1e-6f ? sy : 1f);
        }
        shadowBias = VersionAtLeast(ver, 2018, 3) ? reader.ReadSingle() : 0f;
        generateLighting = VersionAtLeast(ver, 2017, 1) && reader.ReadBoolean();
        reader.AlignStream();
    }

    private static NumVec3[] ReadVec3Vector(ObjectReader reader)
    {
        int count = reader.ReadInt32();
        if (count < 0 || count > reader.RemainingBytes / 12)
        {
            return Array.Empty<NumVec3>();
        }
        var result = new NumVec3[count];
        for (int i = 0; i < count; i++)
        {
            result[i] = new NumVec3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        }
        return result;
    }

    private static ParticleKeyframe[] ReadAnimationCurve(ObjectReader reader, int[] ver)
    {
        bool hasWeights = VersionAtLeast(ver, 2018, 1);
        int entryBytes = hasWeights ? 28 : 16;
        int count = reader.ReadInt32();
        if (count < 0 || count > reader.RemainingBytes / entryBytes)
        {
            return Array.Empty<ParticleKeyframe>();
        }
        var keys = count > 0 ? new ParticleKeyframe[count] : Array.Empty<ParticleKeyframe>();
        for (int i = 0; i < count; i++)
        {
            float t = reader.ReadSingle();
            float v = reader.ReadSingle();
            float inS = reader.ReadSingle();
            float outS = reader.ReadSingle();
            if (hasWeights)
            {
                _ = reader.ReadInt32();
                _ = reader.ReadSingle();
                _ = reader.ReadSingle();
            }
            keys[i] = new ParticleKeyframe(SanitizeFinite(t, 0f), SanitizeFinite(v, 0f), inS, outS);
        }
        if (VersionAtLeast(ver, 2017, 1))
        {
            reader.AlignStream();
        }
        _ = reader.ReadInt32();
        _ = reader.ReadInt32();
        if (VersionAtLeast(ver, 5, 3))
        {
            _ = reader.ReadInt32();
        }
        return keys;
    }

    private static ParticleGradient ReadGradient(ObjectReader reader, int[] ver)
    {
        bool floatKeys = VersionAtLeast(ver, 5, 6);
        var keys = new NumVec4[8];
        for (int i = 0; i < 8; i++)
        {
            keys[i] = floatKeys ? ReadColorFloat(reader) : ReadColorRgba32(reader);
        }
        var ctimes = new ushort[8];
        for (int i = 0; i < 8; i++) ctimes[i] = reader.ReadUInt16();
        var atimes = new ushort[8];
        for (int i = 0; i < 8; i++) atimes[i] = reader.ReadUInt16();

        int gradMode = 0;
        if (VersionAtLeast(ver, 2022, 2))
        {
            gradMode = reader.ReadByte();
            _ = reader.ReadSByte();
        }
        else if (VersionAtLeast(ver, 5, 5))
        {
            gradMode = reader.ReadInt32();
        }
        int numColor = Math.Clamp((int)reader.ReadByte(), 0, 8);
        int numAlpha = Math.Clamp((int)reader.ReadByte(), 0, 8);
        reader.AlignStream();

        var colorKeys = new ParticleColorKey[numColor];
        for (int i = 0; i < numColor; i++)
        {
            colorKeys[i] = new ParticleColorKey(ctimes[i] / 65535f, keys[i]);
        }
        var alphaKeys = new ParticleAlphaKey[numAlpha];
        for (int i = 0; i < numAlpha; i++)
        {
            alphaKeys[i] = new ParticleAlphaKey(atimes[i] / 65535f, Math.Clamp(keys[i].W, 0f, 1f));
        }
        return new ParticleGradient { ColorKeys = colorKeys, AlphaKeys = alphaKeys, FixedMode = gradMode == 1 };
    }

    private static NumVec4 ReadColorFloat(ObjectReader reader)
    {
        float r = reader.ReadSingle();
        float g = reader.ReadSingle();
        float b = reader.ReadSingle();
        float a = reader.ReadSingle();
        return new NumVec4(
            float.IsFinite(r) ? MathF.Max(0f, r) : 1f,
            float.IsFinite(g) ? MathF.Max(0f, g) : 1f,
            float.IsFinite(b) ? MathF.Max(0f, b) : 1f,
            float.IsFinite(a) ? Math.Clamp(a, 0f, 1f) : 1f);
    }

    private static NumVec4 ReadColorRgba32(ObjectReader reader)
    {
        uint rgba = reader.ReadUInt32();
        return new NumVec4(
            (rgba & 0xFFu) / 255f,
            ((rgba >> 8) & 0xFFu) / 255f,
            ((rgba >> 16) & 0xFFu) / 255f,
            ((rgba >> 24) & 0xFFu) / 255f);
    }

    private static NumMat4 ResolveWorldMatrix(AsObject obj, long goPid, ParticleAssetResolver? resolver)
    {
        if (goPid == 0 || obj.assetsFile == null)
        {
            return NumMat4.Identity;
        }
        if (ResolvePPtr(obj.assetsFile, 0, goPid, resolver) is not GameObject go || go.m_Transform == null)
        {
            return NumMat4.Identity;
        }

        var world = NumMat4.Identity;
        var current = go.m_Transform;
        var visited = new HashSet<(SerializedFile?, long)>();
        while (current != null && visited.Add((current.assetsFile, current.m_PathID)))
        {
            var p = new NumVec3(current.m_LocalPosition.X, current.m_LocalPosition.Y, current.m_LocalPosition.Z);
            var q = new NumQuat(current.m_LocalRotation.X, current.m_LocalRotation.Y, current.m_LocalRotation.Z, current.m_LocalRotation.W);
            q = q.LengthSquared() > 1e-8f ? NumQuat.Normalize(q) : NumQuat.Identity;
            var s = new NumVec3(
                float.IsFinite(current.m_LocalScale.X) ? current.m_LocalScale.X : 1f,
                float.IsFinite(current.m_LocalScale.Y) ? current.m_LocalScale.Y : 1f,
                float.IsFinite(current.m_LocalScale.Z) ? current.m_LocalScale.Z : 1f);
            world *= NumMat4.CreateScale(s) * NumMat4.CreateFromQuaternion(q) * NumMat4.CreateTranslation(p);

            if (current.m_Father is { IsNull: false } fatherPtr && current.assetsFile != null)
            {
                current = ResolvePPtr(current.assetsFile, fatherPtr.m_FileID, fatherPtr.m_PathID, resolver) as Transform;
            }
            else
            {
                break;
            }
        }
        return world;
    }

    private static string ResolveObjectName(AsObject obj, long goPid, ParticleAssetResolver? resolver)
    {
        if (goPid != 0 && obj.assetsFile != null)
        {
            var resolved = ResolvePPtr(obj.assetsFile, 0, goPid, resolver);
            if (resolved is GameObject go && !string.IsNullOrWhiteSpace(go.m_Name))
            {
                return go.m_Name;
            }
        }
        return $"{obj.type}_{obj.m_PathID}";
    }

    private static void ResolveMaterialInfo(
        SerializedFile? sf,
        int matFid,
        long matPid,
        ParticleAssetResolver? resolver,
        Dictionary<string, SKBitmap>? textures,
        out string matName,
        out string shaderName,
        out ParticleBlendMode blendMode,
        out NumVec4 tint,
        out string? texKey,
        out NumVec2 texScale,
        out NumVec2 texOffset,
        out bool isLit,
        out int queue)
    {
        matName = string.Empty;
        shaderName = string.Empty;
        blendMode = ParticleBlendMode.AlphaBlend;
        tint = NumVec4.One;
        texKey = null;
        texScale = NumVec2.One;
        texOffset = NumVec2.Zero;
        isLit = false;
        queue = 3000;

        if (sf == null || matPid == 0)
        {
            return;
        }
        if (ResolvePPtr(sf, matFid, matPid, resolver) is not Material mat)
        {
            return;
        }
        matName = mat.m_Name ?? string.Empty;
        queue = mat.m_CustomRenderQueue >= 0 ? mat.m_CustomRenderQueue : 3000;

        Shader? shader = null;
        if (mat.m_Shader is { IsNull: false } sPtr && ResolvePPtr(mat.assetsFile ?? sf, sPtr.m_FileID, sPtr.m_PathID, resolver) is Shader s)
        {
            shader = s;
            shaderName = s.DisplayName ?? s.m_Name ?? string.Empty;
        }

        blendMode = ParticleSystemPreviewBuilder.DetectBlendMode(mat, shaderName, shader);
        isLit = !string.IsNullOrWhiteSpace(shaderName)
            && !shaderName.Contains("Unlit", StringComparison.OrdinalIgnoreCase)
            && shaderName.Contains("Lit", StringComparison.OrdinalIgnoreCase);

        var colors = mat.m_SavedProperties?.m_Colors;
        if (colors != null)
        {
            string[] tintKeys = { "_BaseColor", "_TintColor", "_Color", "_MainColor" };
            for (int k = 0; k < tintKeys.Length; k++)
            {
                for (int i = 0; i < colors.Length; i++)
                {
                    if (string.Equals(colors[i].Key, tintKeys[k], StringComparison.OrdinalIgnoreCase))
                    {
                        var c = colors[i].Value;
                        float boost = string.Equals(tintKeys[k], "_TintColor", StringComparison.OrdinalIgnoreCase) ? 2f : 1f;
                        tint = new NumVec4(
                            MathF.Max(0f, c.R * boost),
                            MathF.Max(0f, c.G * boost),
                            MathF.Max(0f, c.B * boost),
                            Math.Clamp(c.A * boost, 0f, 1f));
                        k = tintKeys.Length;
                        break;
                    }
                }
            }
        }

        var texEnvs = mat.m_SavedProperties?.m_TexEnvs;
        if (texEnvs != null)
        {
            string[] texKeys = { "_BaseMap", "_MainTex", "_UnlitColorMap" };
            for (int k = 0; k < texKeys.Length; k++)
            {
                for (int i = 0; i < texEnvs.Length; i++)
                {
                    if (!string.Equals(texEnvs[i].Key, texKeys[k], StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    var env = texEnvs[i].Value;
                    if (env?.m_Texture is { IsNull: false } tPtr)
                    {
                        texScale = new NumVec2(
                            float.IsFinite(env.m_Scale.X) && MathF.Abs(env.m_Scale.X) > 1e-6f ? env.m_Scale.X : 1f,
                            float.IsFinite(env.m_Scale.Y) && MathF.Abs(env.m_Scale.Y) > 1e-6f ? env.m_Scale.Y : 1f);
                        texOffset = new NumVec2(
                            float.IsFinite(env.m_Offset.X) ? env.m_Offset.X : 0f,
                            float.IsFinite(env.m_Offset.Y) ? env.m_Offset.Y : 0f);
                        if (textures != null && ResolvePPtr(mat.assetsFile ?? sf, tPtr.m_FileID, tPtr.m_PathID, resolver) is Texture2D tex2d)
                        {
                            string key = $"{tex2d.assetsFile?.fileName ?? string.Empty}:{tex2d.m_PathID}:line";
                            if (!textures.ContainsKey(key))
                            {
                                try
                                {
                                    using var raw = tex2d.ConvertToImage(flip: true);
                                    if (raw != null)
                                    {
                                        textures[key] = ParticleSystemPreviewBuilder.NormalizeParticleTexture(raw, false, blendMode == ParticleBlendMode.Additive);
                                    }
                                }
                                catch
                                {
                                    // Leave texKey unset when decode fails.
                                }
                            }
                            if (textures.ContainsKey(key))
                            {
                                texKey = key;
                            }
                        }
                        k = texKeys.Length;
                        break;
                    }
                }
            }
        }
    }

    private static OrderedDictionary? ReadFieldsWithFallback(AsObject obj, ParticleAssetResolver? resolver)
    {
        if (resolver?.ReadObjectFields != null)
        {
            try
            {
                var d = resolver.ReadObjectFields(obj);
                if (d != null) return d;
            }
            catch
            {
            }
        }
        try
        {
            return obj.ToType();
        }
        catch
        {
            return null;
        }
    }

    private static AsObject? ResolvePPtr(SerializedFile ownerFile, int fileId, long pathId, ParticleAssetResolver? resolver)
    {
        if (pathId == 0 || fileId < 0)
        {
            return null;
        }
        if (resolver?.ResolvePPtrObject != null)
        {
            try
            {
                var r = resolver.ResolvePPtrObject(ownerFile, fileId, pathId);
                if (r != null) return r;
            }
            catch
            {
            }
        }
        return new PPtr<AsObject>(fileId, pathId, ownerFile).TryGet(out var obj) ? obj : null;
    }

    private static NumVec4 EvaluateGradientOrWhite(ParticleGradient? grad, float t)
    {
        if (grad == null || (grad.ColorKeys.Length == 0 && grad.AlphaKeys.Length == 0))
        {
            return NumVec4.One;
        }
        return grad.Evaluate(t);
    }

    private static NumVec3 SafeNormalize(NumVec3 v, NumVec3 fallback)
    {
        float lenSq = v.LengthSquared();
        return float.IsFinite(lenSq) && lenSq > 1e-8f ? v / MathF.Sqrt(lenSq) : fallback;
    }

    private static float SanitizeFinite(float value, float fallback) => float.IsFinite(value) ? value : fallback;

    private static bool VersionAtLeast(int[]? version, int major, int minor = 0, int patch = 0)
    {
        if (version == null || version.Length == 0) return false;
        int v0 = version[0];
        int v1 = version.Length > 1 ? version[1] : 0;
        int v2 = version.Length > 2 ? version[2] : 0;
        if (v0 != major) return v0 > major;
        if (v1 != minor) return v1 > minor;
        return v2 >= patch;
    }

    private static bool TryGetValue(IDictionary dict, string key, out object? value)
    {
        if (dict.Contains(key))
        {
            value = dict[key];
            return true;
        }
        value = null;
        return false;
    }

    private static OrderedDictionary? GetDict(IDictionary? dict, string key)
    {
        if (dict != null && TryGetValue(dict, key, out var val))
        {
            if (val is OrderedDictionary od) return od;
            if (val is IDictionary generic)
            {
                var copy = new OrderedDictionary();
                foreach (DictionaryEntry e in generic) copy[e.Key] = e.Value;
                return copy;
            }
        }
        return null;
    }

    private static bool ReadBool(IDictionary? dict, string key, bool fallback) =>
        dict != null && TryGetValue(dict, key, out var v) && v != null ? Convert.ToBoolean(v, CultureInfo.InvariantCulture) : fallback;

    private static int ReadInt(IDictionary? dict, string key, int fallback) =>
        dict != null && TryGetValue(dict, key, out var v) && v != null ? Convert.ToInt32(v, CultureInfo.InvariantCulture) : fallback;

    private static uint ReadUInt(IDictionary? dict, string key, uint fallback) =>
        dict != null && TryGetValue(dict, key, out var v) && v != null ? unchecked((uint)Convert.ToInt64(v, CultureInfo.InvariantCulture)) : fallback;

    private static float ReadFloat(IDictionary? dict, string key, float fallback) =>
        dict != null && TryGetValue(dict, key, out var v) && v != null ? Convert.ToSingle(v, CultureInfo.InvariantCulture) : fallback;

    private static NumVec2 ReadVec2(IDictionary? dict, string key, NumVec2 fallback)
    {
        var d = GetDict(dict, key);
        if (d == null) return fallback;
        return new NumVec2(ReadFloat(d, "x", fallback.X), ReadFloat(d, "y", fallback.Y));
    }

    private static ParticleKeyframe[] ParseAnimationCurve(OrderedDictionary? curveDict)
    {
        if (curveDict == null || !TryGetValue(curveDict, "m_Curve", out var listObj) || listObj is not IList list || list.Count == 0)
        {
            return Array.Empty<ParticleKeyframe>();
        }
        var keys = new List<ParticleKeyframe>(list.Count);
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i] is IDictionary k)
            {
                keys.Add(new ParticleKeyframe(
                    ReadFloat(k, "time", 0f),
                    ReadFloat(k, "value", 0f),
                    ReadFloat(k, "inSlope", 0f),
                    ReadFloat(k, "outSlope", 0f)));
            }
        }
        keys.Sort(static (a, b) => a.Time.CompareTo(b.Time));
        return keys.ToArray();
    }

    private static ParticleGradient ParseGradient(OrderedDictionary? gradDict)
    {
        if (gradDict == null) return new ParticleGradient();
        int numColor = Math.Clamp(ReadInt(gradDict, "m_NumColorKeys", 0), 0, 8);
        int numAlpha = Math.Clamp(ReadInt(gradDict, "m_NumAlphaKeys", 0), 0, 8);
        bool fixedMode = ReadInt(gradDict, "m_Mode", 0) == 1;
        var raw = new NumVec4[8];
        for (int i = 0; i < 8; i++)
        {
            var kd = GetDict(gradDict, $"key{i}");
            raw[i] = kd != null
                ? new NumVec4(ReadFloat(kd, "r", 1f), ReadFloat(kd, "g", 1f), ReadFloat(kd, "b", 1f), ReadFloat(kd, "a", 1f))
                : NumVec4.One;
        }
        var ck = new ParticleColorKey[numColor];
        for (int i = 0; i < numColor; i++) ck[i] = new ParticleColorKey(ReadFloat(gradDict, $"ctime{i}", 0f) / 65535f, raw[i]);
        var ak = new ParticleAlphaKey[numAlpha];
        for (int i = 0; i < numAlpha; i++) ak[i] = new ParticleAlphaKey(ReadFloat(gradDict, $"atime{i}", 0f) / 65535f, Math.Clamp(raw[i].W, 0f, 1f));
        return new ParticleGradient { ColorKeys = ck, AlphaKeys = ak, FixedMode = fixedMode };
    }

    private static bool TryReadPPtr(object? obj, out int fileId, out long pathId)
    {
        fileId = 0;
        pathId = 0;
        if (obj is not IDictionary dict || !TryGetValue(dict, "m_PathID", out var pidObj) || pidObj == null)
        {
            return false;
        }
        fileId = ReadInt(dict, "m_FileID", 0);
        pathId = Convert.ToInt64(pidObj, CultureInfo.InvariantCulture);
        return pathId != 0 && fileId >= 0;
    }
}
