#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using SkiaSharp;

namespace AssetStudio.Avalonia.Services;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Quaternion = System.Numerics.Quaternion;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

public enum ParticleBlendMode
{
    Auto = 0,
    AlphaBlend = 1,
    Additive = 2,
    Multiply = 3,
    PremultipliedAlpha = 4
}

public enum ParticleRenderMode
{
    Billboard = 0,
    Stretch = 1,
    HorizontalBillboard = 2,
    VerticalBillboard = 3,
    Mesh = 4,
    None = 5
}

public enum ParticleShapeType
{
    Sphere = 0,
    SphereShell = 1,
    Hemisphere = 2,
    HemisphereShell = 3,
    Cone = 4,
    Box = 5,
    Mesh = 6,
    ConeShell = 7,
    ConeVolume = 8,
    ConeVolumeShell = 9,
    Circle = 10,
    CircleEdge = 11,
    SingleSidedEdge = 12,
    MeshRenderer = 13,
    SkinnedMeshRenderer = 14,
    BoxShell = 15,
    BoxEdge = 16,
    Donut = 17,
    Rectangle = 18,
    Sprite = 19,
    SpriteRenderer = 20
}

public enum ParticleBackdropMode
{
    Dark = 0,
    Midnight = 1,
    Slate = 2,
    Checker = 3
}

public enum ParticleRenderAlignment
{
    View = 0,
    World = 1,
    Local = 2,
    Facing = 3,
    Velocity = 4
}

public enum ParticleSortMode
{
    None = 0,
    Distance = 1,
    OldestInFront = 2,
    YoungestInFront = 3,
    Depth = 4
}

public enum ParticleMeshDistribution
{
    UniformRandom = 0,
    NonUniformRandom = 1
}

public enum ParticleMaskInteraction
{
    None = 0,
    VisibleInsideMask = 1,
    VisibleOutsideMask = 2
}

public enum ParticleUvMode
{
    Grid = 0,
    Sprites = 1
}

public enum ParticleUvTimeMode
{
    Lifetime = 0,
    Speed = 1,
    FPS = 2
}

public enum ParticleUvRowMode
{
    Custom = 0,
    Random = 1,
    MeshIndex = 2
}

public enum ParticleTriggerAction
{
    Ignore = 0,
    Kill = 1,
    Callback = 2
}

public readonly record struct ParticleSpriteFrame(
    int FileId,
    long PathId,
    Vector4 UvRect,
    string? TextureKey = null);

public readonly record struct ParticleCollisionPlane(
    Vector3 Point,
    Vector3 Normal,
    int FileId = 0,
    long PathId = 0);

public readonly record struct ParticleTriggerVolume(
    Vector3 Center,
    Vector3 HalfExtentsOrRadius,
    bool IsSphere,
    int FileId = 0,
    long PathId = 0,
    Quaternion Rotation = default);

public sealed class ParticleSpriteShapeGeometry
{
    public Vector3[] Vertices { get; init; } = Array.Empty<Vector3>();
    public int[] TriangleIndices { get; init; } = Array.Empty<int>();
    public Vector2[] UVs { get; init; } = Array.Empty<Vector2>();
}

public readonly record struct ParticleKeyframe(float Time, float Value, float InSlope, float OutSlope);

public sealed class ParticleMinMaxCurve
{
    public const int ModeConstant = 0;
    public const int ModeCurve = 1;
    public const int ModeTwoCurves = 2;
    public const int ModeTwoConstants = 3;

    public int Mode { get; init; }
    public float Scalar { get; init; }
    public float MinScalar { get; init; }
    public ParticleKeyframe[]? MaxCurve { get; init; }
    public ParticleKeyframe[]? MinCurve { get; init; }

    public static ParticleMinMaxCurve FromConstant(float value) => new()
    {
        Mode = ModeConstant,
        Scalar = value,
        MinScalar = value
    };

    public static ParticleMinMaxCurve FromTwoConstants(float minValue, float maxValue) => new()
    {
        Mode = ModeTwoConstants,
        Scalar = maxValue,
        MinScalar = minValue
    };

    public static ParticleMinMaxCurve FromCurve(float scalar, ParticleKeyframe[] keys) => new()
    {
        Mode = ModeCurve,
        Scalar = scalar,
        MinScalar = scalar,
        MaxCurve = keys
    };

    public static ParticleMinMaxCurve FromTwoCurves(float scalar, ParticleKeyframe[] minKeys, ParticleKeyframe[] maxKeys) => new()
    {
        Mode = ModeTwoCurves,
        Scalar = scalar,
        MinScalar = scalar,
        MinCurve = minKeys,
        MaxCurve = maxKeys
    };

    public float Evaluate(float normalizedTime, float randomLerp)
    {
        float t = Math.Clamp(normalizedTime, 0f, 1f);
        float r = Math.Clamp(randomLerp, 0f, 1f);

        switch (Mode)
        {
            case ModeConstant:
                return Scalar;

            case ModeTwoConstants:
                return MinScalar + (Scalar - MinScalar) * r;

            case ModeCurve:
            {
                if (MaxCurve == null || MaxCurve.Length == 0)
                {
                    return Scalar;
                }
                return EvaluateCurve(MaxCurve, t) * Scalar;
            }

            case ModeTwoCurves:
            {
                float maxVal = MaxCurve is { Length: > 0 }
                    ? EvaluateCurve(MaxCurve, t) * Scalar
                    : Scalar;
                float minVal = MinCurve is { Length: > 0 }
                    ? EvaluateCurve(MinCurve, t) * Scalar
                    : MinScalar;
                return minVal + (maxVal - minVal) * r;
            }

            default:
                return Scalar;
        }
    }

    public float EstimateMaxValue()
    {
        switch (Mode)
        {
            case ModeConstant:
                return Scalar;
            case ModeTwoConstants:
                return MathF.Max(MinScalar, Scalar);
            case ModeCurve:
                return MaxCurve is { Length: > 0 } ? EstimateCurvePeak(MaxCurve) * Scalar : Scalar;
            case ModeTwoCurves:
            {
                float maxPeak = MaxCurve is { Length: > 0 } ? EstimateCurvePeak(MaxCurve) * Scalar : Scalar;
                float minPeak = MinCurve is { Length: > 0 } ? EstimateCurvePeak(MinCurve) * Scalar : MinScalar;
                return MathF.Max(maxPeak, minPeak);
            }
            default:
                return Scalar;
        }
    }

    private static float EstimateCurvePeak(ParticleKeyframe[] keys)
    {
        float peak = keys[0].Value;
        for (int i = 1; i < keys.Length; i++)
        {
            if (keys[i].Value > peak)
            {
                peak = keys[i].Value;
            }
        }
        return peak;
    }

    public static float EvaluateCurve(ParticleKeyframe[]? keys, float t)
    {
        if (keys == null || keys.Length == 0)
        {
            return 0f;
        }

        if (keys.Length == 1 || t <= keys[0].Time)
        {
            return keys[0].Value;
        }

        int last = keys.Length - 1;
        if (t >= keys[last].Time)
        {
            return keys[last].Value;
        }

        // Locate segment [k0, k1] containing t
        int lo = 0;
        int hi = last;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) >> 1;
            if (keys[mid].Time <= t)
            {
                lo = mid;
            }
            else
            {
                hi = mid;
            }
        }

        var k0 = keys[lo];
        var k1 = keys[lo + 1];
        float dt = k1.Time - k0.Time;
        if (dt <= 1e-6f)
        {
            return k0.Value;
        }

        if (float.IsInfinity(k0.OutSlope) || float.IsInfinity(k1.InSlope))
        {
            return k0.Value;
        }

        float u = Math.Clamp((t - k0.Time) / dt, 0f, 1f);
        if (!float.IsFinite(k0.OutSlope) || !float.IsFinite(k1.InSlope))
        {
            return k0.Value + (k1.Value - k0.Value) * u;
        }

        float u2 = u * u;
        float u3 = u2 * u;
        float h00 = 2f * u3 - 3f * u2 + 1f;
        float h10 = u3 - 2f * u2 + u;
        float h01 = -2f * u3 + 3f * u2;
        float h11 = u3 - u2;
        float result = h00 * k0.Value + h10 * dt * k0.OutSlope + h01 * k1.Value + h11 * dt * k1.InSlope;
        return float.IsFinite(result) ? result : k0.Value + (k1.Value - k0.Value) * u;
    }
}

public readonly record struct ParticleColorKey(float Time, Vector4 Color)
{
    public ParticleColorKey(float time, float r, float g, float b, float a = 1f)
        : this(time, new Vector4(r, g, b, a))
    {
    }
}

public readonly record struct ParticleAlphaKey(float Time, float Alpha);

public sealed class ParticleGradient
{
    public ParticleColorKey[] ColorKeys { get; init; } = Array.Empty<ParticleColorKey>();
    public ParticleAlphaKey[] AlphaKeys { get; init; } = Array.Empty<ParticleAlphaKey>();
    public bool FixedMode { get; init; }

    public Vector4 Evaluate(float t)
    {
        float clampedT = Math.Clamp(t, 0f, 1f);

        float r = 1f;
        float g = 1f;
        float b = 1f;
        if (ColorKeys.Length == 1)
        {
            var c = ColorKeys[0].Color;
            r = c.X;
            g = c.Y;
            b = c.Z;
        }
        else if (ColorKeys.Length > 1)
        {
            if (clampedT <= ColorKeys[0].Time)
            {
                var c = ColorKeys[0].Color;
                r = c.X;
                g = c.Y;
                b = c.Z;
            }
            else if (clampedT >= ColorKeys[^1].Time)
            {
                var c = ColorKeys[^1].Color;
                r = c.X;
                g = c.Y;
                b = c.Z;
            }
            else
            {
                for (int i = 1; i < ColorKeys.Length; i++)
                {
                    if (clampedT <= ColorKeys[i].Time)
                    {
                        if (FixedMode)
                        {
                            var c = ColorKeys[i].Color;
                            r = c.X;
                            g = c.Y;
                            b = c.Z;
                        }
                        else
                        {
                            var k0 = ColorKeys[i - 1];
                            var k1 = ColorKeys[i];
                            float span = k1.Time - k0.Time;
                            float u = span > 1e-6f ? Math.Clamp((clampedT - k0.Time) / span, 0f, 1f) : 1f;
                            var c = Vector4.Lerp(k0.Color, k1.Color, u);
                            r = c.X;
                            g = c.Y;
                            b = c.Z;
                        }
                        break;
                    }
                }
            }
        }

        float a = 1f;
        if (AlphaKeys.Length == 1)
        {
            a = AlphaKeys[0].Alpha;
        }
        else if (AlphaKeys.Length > 1)
        {
            if (clampedT <= AlphaKeys[0].Time)
            {
                a = AlphaKeys[0].Alpha;
            }
            else if (clampedT >= AlphaKeys[^1].Time)
            {
                a = AlphaKeys[^1].Alpha;
            }
            else
            {
                for (int i = 1; i < AlphaKeys.Length; i++)
                {
                    if (clampedT <= AlphaKeys[i].Time)
                    {
                        if (FixedMode)
                        {
                            a = AlphaKeys[i].Alpha;
                        }
                        else
                        {
                            var a0 = AlphaKeys[i - 1];
                            var a1 = AlphaKeys[i];
                            float span = a1.Time - a0.Time;
                            float u = span > 1e-6f ? Math.Clamp((clampedT - a0.Time) / span, 0f, 1f) : 1f;
                            a = a0.Alpha + (a1.Alpha - a0.Alpha) * u;
                        }
                        break;
                    }
                }
            }
        }

        return new Vector4(r, g, b, Math.Clamp(a, 0f, 1f));
    }
}

public sealed class ParticleMinMaxGradient
{
    public const int ModeColor = 0;
    public const int ModeGradient = 1;
    public const int ModeTwoColors = 2;
    public const int ModeTwoGradients = 3;
    public const int ModeRandomColor = 4;

    public int Mode { get; init; }
    public Vector4 MinColor { get; init; } = Vector4.One;
    public Vector4 MaxColor { get; init; } = Vector4.One;
    public ParticleGradient? MinGradient { get; init; }
    public ParticleGradient? MaxGradient { get; init; }

    public static ParticleMinMaxGradient FromColor(Vector4 color) => new()
    {
        Mode = ModeColor,
        MinColor = color,
        MaxColor = color
    };

    public static ParticleMinMaxGradient FromGradient(ParticleGradient gradient) => new()
    {
        Mode = ModeGradient,
        MaxGradient = gradient
    };

    public Vector4 Evaluate(float t, float randomLerp)
    {
        float clampedT = Math.Clamp(t, 0f, 1f);
        float r = Math.Clamp(randomLerp, 0f, 1f);

        return Mode switch
        {
            ModeColor => MaxColor,
            ModeGradient => MaxGradient?.Evaluate(clampedT) ?? MaxColor,
            ModeTwoColors => Vector4.Lerp(MinColor, MaxColor, r),
            ModeTwoGradients => Vector4.Lerp(
                MinGradient?.Evaluate(clampedT) ?? MinColor,
                MaxGradient?.Evaluate(clampedT) ?? MaxColor,
                r),
            ModeRandomColor => MaxGradient?.Evaluate(r) ?? MaxColor,
            _ => MaxColor
        };
    }
}

public sealed record ParticleBurst(
    float Time,
    ParticleMinMaxCurve Count,
    int CycleCount,
    float RepeatInterval,
    float Probability);

public sealed class ParticleVelocityModule
{
    public bool Enabled { get; init; }
    public bool InWorldSpace { get; init; }
    public ParticleMinMaxCurve X { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
    public ParticleMinMaxCurve Y { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
    public ParticleMinMaxCurve Z { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
    public ParticleMinMaxCurve OrbitalX { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
    public ParticleMinMaxCurve OrbitalY { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
    public ParticleMinMaxCurve OrbitalZ { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
    public ParticleMinMaxCurve Radial { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
    public ParticleMinMaxCurve SpeedModifier { get; init; } = ParticleMinMaxCurve.FromConstant(1f);
}

public sealed class ParticleClampVelocityModule
{
    public bool Enabled { get; init; }
    public ParticleMinMaxCurve Drag { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
    public float Dampen { get; init; }
    public ParticleMinMaxCurve Magnitude { get; init; } = ParticleMinMaxCurve.FromConstant(1f);
}

public sealed class ParticleForceModule
{
    public bool Enabled { get; init; }
    public bool InWorldSpace { get; init; }
    public ParticleMinMaxCurve X { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
    public ParticleMinMaxCurve Y { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
    public ParticleMinMaxCurve Z { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
}

public sealed class ParticleColorModule
{
    public bool Enabled { get; init; }
    public ParticleMinMaxGradient Gradient { get; init; } = ParticleMinMaxGradient.FromColor(Vector4.One);
}

public sealed class ParticleSizeModule
{
    public bool Enabled { get; init; }
    public bool SeparateAxes { get; init; }
    public ParticleMinMaxCurve X { get; init; } = ParticleMinMaxCurve.FromConstant(1f);
    public ParticleMinMaxCurve Y { get; init; } = ParticleMinMaxCurve.FromConstant(1f);
    public ParticleMinMaxCurve Z { get; init; } = ParticleMinMaxCurve.FromConstant(1f);
}

public sealed class ParticleRotationModule
{
    public bool Enabled { get; init; }
    public bool SeparateAxes { get; init; }
    public ParticleMinMaxCurve X { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
    public ParticleMinMaxCurve Y { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
    public ParticleMinMaxCurve Z { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
}

public sealed class ParticleNoiseModule
{
    public bool Enabled { get; init; }
    public bool SeparateAxes { get; init; }
    public float Frequency { get; init; } = 0.5f;
    public ParticleMinMaxCurve Strength { get; init; } = ParticleMinMaxCurve.FromConstant(1f);
    public ParticleMinMaxCurve StrengthY { get; init; } = ParticleMinMaxCurve.FromConstant(1f);
    public ParticleMinMaxCurve StrengthZ { get; init; } = ParticleMinMaxCurve.FromConstant(1f);
    public bool Damping { get; init; } = true;
    public int Octaves { get; init; } = 1;
    public float OctaveMultiplier { get; init; } = 0.5f;
    public float OctaveScale { get; init; } = 2f;
    public float ScrollSpeed { get; init; }
    public ParticleMinMaxCurve ScrollSpeedCurve { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
    public ParticleMinMaxCurve PositionAmount { get; init; } = ParticleMinMaxCurve.FromConstant(1f);
    public ParticleMinMaxCurve RotationAmount { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
    public ParticleMinMaxCurve SizeAmount { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
}

public sealed class ParticleUvModule
{
    public bool Enabled { get; init; }
    public ParticleUvMode Mode { get; init; } = ParticleUvMode.Grid;
    public ParticleUvTimeMode TimeMode { get; init; } = ParticleUvTimeMode.Lifetime;
    public float Fps { get; init; } = 30f;
    public Vector2 SpeedRange { get; init; } = new Vector2(0f, 1f);
    public int TilesX { get; init; } = 1;
    public int TilesY { get; init; } = 1;
    public int AnimationType { get; init; }
    public ParticleUvRowMode RowMode { get; init; } = ParticleUvRowMode.Custom;
    public int RowIndex { get; init; }
    public float Cycles { get; init; } = 1f;
    public int UvChannelMask { get; init; } = -1;
    public float FlipU { get; init; }
    public float FlipV { get; init; }
    public ParticleMinMaxCurve FrameOverTime { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
    public ParticleMinMaxCurve StartFrame { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
    public IReadOnlyList<ParticleSpriteFrame> Sprites { get; init; } = Array.Empty<ParticleSpriteFrame>();
}

public sealed class ParticleCollisionModule
{
    public bool Enabled { get; init; }
    public int Type { get; init; } // 0 = Planes, 1 = World
    public int Mode { get; init; } // 0 = 3D, 1 = 2D
    public ParticleMinMaxCurve Dampen { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
    public ParticleMinMaxCurve Bounce { get; init; } = ParticleMinMaxCurve.FromConstant(1f);
    public ParticleMinMaxCurve LifetimeLoss { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
    public float MinKillSpeed { get; init; }
    public float MaxKillSpeed { get; init; } = float.PositiveInfinity;
    public float RadiusScale { get; init; } = 1f;
    public bool SendCollisionMessages { get; init; }
    public bool CollidesWithDynamic { get; init; } = true;
    public bool InteriorCollisions { get; init; }
    public IReadOnlyList<ParticleCollisionPlane> Planes { get; init; } = Array.Empty<ParticleCollisionPlane>();
}

public sealed class ParticleTriggerModule
{
    public bool Enabled { get; init; }
    public ParticleTriggerAction Inside { get; init; } = ParticleTriggerAction.Ignore;
    public ParticleTriggerAction Outside { get; init; } = ParticleTriggerAction.Ignore;
    public ParticleTriggerAction Enter { get; init; } = ParticleTriggerAction.Ignore;
    public ParticleTriggerAction Exit { get; init; } = ParticleTriggerAction.Ignore;
    public float RadiusScale { get; init; } = 1f;
    public IReadOnlyList<ParticleTriggerVolume> Colliders { get; init; } = Array.Empty<ParticleTriggerVolume>();
}

public sealed class ParticleLightsModule
{
    public bool Enabled { get; init; }
    public float Ratio { get; init; }
    public int LightFileId { get; init; }
    public long LightPathId { get; init; }
    public bool RandomDistribution { get; init; } = true;
    public bool UseParticleColor { get; init; } = true;
    public bool SizeAffectsRange { get; init; } = true;
    public bool AlphaAffectsIntensity { get; init; } = true;
    public ParticleMinMaxCurve Range { get; init; } = ParticleMinMaxCurve.FromConstant(1f);
    public ParticleMinMaxCurve Intensity { get; init; } = ParticleMinMaxCurve.FromConstant(1f);
    public int MaxLights { get; init; } = 20;
}

public enum ParticleSubEmitterEventType
{
    Birth = 0,
    Collision = 1,
    Death = 2,
    Trigger = 3,
    Manual = 4
}

public sealed class ParticleTrailModule
{
    public bool Enabled { get; init; }
    public int Mode { get; init; } // 0 = PerParticle, 1 = Ribbon
    public float Ratio { get; init; } = 1f;
    public ParticleMinMaxCurve Lifetime { get; init; } = ParticleMinMaxCurve.FromConstant(1f);
    public float MinVertexDistance { get; init; } = 0.2f;
    public int TextureMode { get; init; } // 0 = Stretch, 1 = Tile, 2 = DistributePerSegment, 3 = RepeatPerSegment
    public Vector2 TextureScale { get; init; } = Vector2.One;
    public int RibbonCount { get; init; } = 1;
    public bool WorldSpace { get; init; } = true;
    public bool DieWithParticles { get; init; } = true;
    public bool SizeAffectsWidth { get; init; } = true;
    public bool SizeAffectsLifetime { get; init; }
    public bool InheritParticleColor { get; init; } = true;
    public bool GenerateLightingData { get; init; }
    public bool SplitSubEmitterRibbons { get; init; }
    public bool AttachRibbonsToTransform { get; init; }
    public ParticleMinMaxGradient ColorOverLifetime { get; init; } = ParticleMinMaxGradient.FromColor(Vector4.One);
    public ParticleMinMaxCurve WidthOverTrail { get; init; } = ParticleMinMaxCurve.FromConstant(1f);
    public ParticleMinMaxGradient ColorOverTrail { get; init; } = ParticleMinMaxGradient.FromColor(Vector4.One);

    // Optional trail material resolved from ParticleSystemRenderer.m_Materials[1]
    public bool HasTrailMaterial { get; init; }
    public string TrailMaterialName { get; init; } = string.Empty;
    public string TrailShaderName { get; init; } = string.Empty;
    public ParticleBlendMode TrailBlendMode { get; init; } = ParticleBlendMode.AlphaBlend;
    public Vector4 TrailMaterialTint { get; init; } = Vector4.One;
    public string? TrailTextureKey { get; init; }
    public Vector2 TrailTextureScale { get; init; } = Vector2.One;
    public Vector2 TrailTextureOffset { get; init; } = Vector2.Zero;
}

public sealed class ParticleSubEmitterSpec
{
    public int TargetEmitterIndex { get; init; } = -1;
    public int TargetFileId { get; init; }
    public long TargetParticleSystemPathId { get; init; }
    public ParticleSubEmitterEventType EventType { get; init; } = ParticleSubEmitterEventType.Birth;
    public bool InheritColor { get; init; }
    public bool InheritSize { get; init; }
    public bool InheritRotation { get; init; }
    public bool InheritLifetime { get; init; }
    public float EmitProbability { get; init; } = 1f;
}

public sealed class ParticleSubModule
{
    public bool Enabled { get; init; }
    public IReadOnlyList<ParticleSubEmitterSpec> SubEmitters { get; init; } = Array.Empty<ParticleSubEmitterSpec>();
}

public sealed class ParticleMeshWireframe
{
    public Vector3[] Vertices { get; init; } = Array.Empty<Vector3>();
    public Vector3[] Normals { get; init; } = Array.Empty<Vector3>();
    public int[] TriangleIndices { get; init; } = Array.Empty<int>();
    public Vector2[] UVs { get; init; } = Array.Empty<Vector2>();
    public float BoundsRadius { get; init; } = 0.5f;
}

public sealed class ParticleEmitterSpec
{
    // Identity & Transform
    public string Name { get; init; } = "ParticleSystem";
    public long GameObjectPathId { get; init; }
    public long ParticleSystemPathId { get; init; }
    public bool IsActiveInHierarchy { get; init; } = true;
    public bool IsRendererEnabled { get; init; } = true;
    public bool UsedStrippedFallback { get; init; }
    public Vector3 LocalPosition { get; init; } = Vector3.Zero;
    public Quaternion LocalRotation { get; init; } = Quaternion.Identity;
    public Vector3 LocalScale { get; init; } = Vector3.One;
    public Matrix4x4 WorldMatrix { get; init; } = Matrix4x4.Identity;

    // Main module
    public float Duration { get; init; } = 5f;
    public float SimulationSpeed { get; init; } = 1f;
    public bool Looping { get; init; } = true;
    public bool Prewarm { get; init; }
    public bool PlayOnAwake { get; init; } = true;
    public ParticleMinMaxCurve StartDelay { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
    public ParticleMinMaxCurve StartLifetime { get; init; } = ParticleMinMaxCurve.FromConstant(5f);
    public ParticleMinMaxCurve StartSpeed { get; init; } = ParticleMinMaxCurve.FromConstant(5f);
    public bool Size3D { get; init; }
    public ParticleMinMaxCurve StartSizeX { get; init; } = ParticleMinMaxCurve.FromConstant(1f);
    public ParticleMinMaxCurve StartSizeY { get; init; } = ParticleMinMaxCurve.FromConstant(1f);
    public ParticleMinMaxCurve StartSizeZ { get; init; } = ParticleMinMaxCurve.FromConstant(1f);
    public bool Rotation3D { get; init; }
    public ParticleMinMaxCurve StartRotationX { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
    public ParticleMinMaxCurve StartRotationY { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
    public ParticleMinMaxCurve StartRotationZ { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
    public ParticleMinMaxGradient StartColor { get; init; } = ParticleMinMaxGradient.FromColor(Vector4.One);
    public ParticleMinMaxCurve GravityModifier { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
    public bool WorldSimulationSpace { get; init; }
    public int ScalingMode { get; init; } // 0 = Hierarchy, 1 = Local, 2 = Shape
    public int MaxParticles { get; init; } = 1000;
    public uint RandomSeed { get; init; }
    public bool AutoRandomSeed { get; init; } = true;

    // Emission module
    public bool EmissionEnabled { get; init; } = true;
    public ParticleMinMaxCurve RateOverTime { get; init; } = ParticleMinMaxCurve.FromConstant(10f);
    public ParticleMinMaxCurve RateOverDistance { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
    public IReadOnlyList<ParticleBurst> Bursts { get; init; } = Array.Empty<ParticleBurst>();

    // Shape module
    public bool ShapeEnabled { get; init; } = true;
    public ParticleShapeType ShapeType { get; init; } = ParticleShapeType.Cone;
    public float Radius { get; init; } = 1f;
    public float RadiusThickness { get; init; } = 1f;
    public float AngleDegrees { get; init; } = 25f;
    public float Length { get; init; } = 5f;
    public float ArcDegrees { get; init; } = 360f;
    public float DonutRadius { get; init; } = 0.2f;
    public Vector3 ShapePosition { get; init; } = Vector3.Zero;
    public Vector3 ShapeRotationDegrees { get; init; } = Vector3.Zero;
    public Vector3 ShapeScale { get; init; } = Vector3.One;
    public Vector3 BoxThickness { get; init; } = Vector3.Zero;
    public float RandomDirectionAmount { get; init; }
    public float SphericalDirectionAmount { get; init; }
    public float RandomPositionAmount { get; init; }
    public int ShapeMeshFileId { get; init; }
    public long ShapeMeshPathId { get; init; }
    public int ShapeMeshRendererFileId { get; init; }
    public long ShapeMeshRendererPathId { get; init; }
    public int ShapeSkinnedMeshRendererFileId { get; init; }
    public long ShapeSkinnedMeshRendererPathId { get; init; }
    public int ShapeSpriteFileId { get; init; }
    public long ShapeSpritePathId { get; init; }
    public int ShapeSpriteRendererFileId { get; init; }
    public long ShapeSpriteRendererPathId { get; init; }
    public ParticleMeshWireframe? ShapeMesh { get; init; }
    public ParticleSpriteShapeGeometry? ShapeSprite { get; init; }

    // Lifetime & Dynamics modules
    public ParticleVelocityModule Velocity { get; init; } = new();
    public ParticleClampVelocityModule ClampVelocity { get; init; } = new();
    public ParticleForceModule Force { get; init; } = new();
    public ParticleColorModule ColorOverLifetime { get; init; } = new();
    public ParticleSizeModule SizeOverLifetime { get; init; } = new();
    public ParticleRotationModule RotationOverLifetime { get; init; } = new();
    public ParticleNoiseModule Noise { get; init; } = new();
    public ParticleUvModule TextureSheetAnimation { get; init; } = new();
    public ParticleCollisionModule Collision { get; init; } = new();
    public ParticleTriggerModule Trigger { get; init; } = new();
    public ParticleLightsModule Lights { get; init; } = new();
    public ParticleTrailModule Trails { get; init; } = new();
    public ParticleSubModule SubEmitters { get; init; } = new();
    public bool IsSubEmitterTarget { get; init; }

    // Renderer
    public ParticleRenderMode RenderMode { get; init; } = ParticleRenderMode.Billboard;
    public ParticleRenderAlignment RenderAlignment { get; init; } = ParticleRenderAlignment.View;
    public ParticleSortMode SortMode { get; init; } = ParticleSortMode.None;
    public ParticleMeshDistribution MeshDistribution { get; init; } = ParticleMeshDistribution.UniformRandom;
    public Vector4 MeshWeighting { get; init; } = Vector4.One;
    public float CameraVelocityScale { get; init; }
    public float LengthScale { get; init; } = 2f;
    public float VelocityScale { get; init; }
    public float MinParticleSize { get; init; }
    public float MaxParticleSize { get; init; } = 0.5f;
    public float SortingFudge { get; init; }
    public uint SortingLayerID { get; init; }
    public float NormalDirection { get; init; } = 1f;
    public float ShadowBias { get; init; }
    public Vector3 Pivot { get; init; } = Vector3.Zero;
    public Vector3 Flip { get; init; } = Vector3.Zero;
    public bool AllowRoll { get; init; } = true;
    public bool FreeformStretching { get; init; }
    public bool RotateWithStretchDirection { get; init; } = true;
    public ParticleMaskInteraction MaskInteraction { get; init; } = ParticleMaskInteraction.None;
    public int SortingOrder { get; init; }
    public int RenderQueue { get; init; } = 3000;
    public string MaterialName { get; init; } = string.Empty;
    public string ShaderName { get; init; } = string.Empty;
    public ParticleBlendMode DetectedBlendMode { get; init; } = ParticleBlendMode.AlphaBlend;
    public Vector4 MaterialTint { get; init; } = Vector4.One;
    public string? TextureKey { get; init; }
    public string? BumpTextureKey { get; init; }
    public Vector2 TextureScale { get; init; } = Vector2.One;
    public Vector2 TextureOffset { get; init; } = Vector2.Zero;
    public bool IsDistortionOnly { get; init; }
    public bool SoftParticlesEnabled { get; init; }
    public float SoftParticleInvFade { get; init; } = 1f;
    public bool DistortionEnabled { get; init; }
    public float DistortionStrength { get; init; }
    public float DistortionBlend { get; init; } = 0.5f;
    public float BumpScale { get; init; } = 1f;
    public bool IsLitMaterial { get; init; }
    public ParticleMeshWireframe? MeshPreview { get; init; }
    public IReadOnlyList<ParticleMeshWireframe> Meshes { get; init; } = Array.Empty<ParticleMeshWireframe>();

    public string ModuleSummary { get; init; } = string.Empty;

    public static string BuildModuleSummary(
        bool shapeEnabled,
        ParticleShapeType shapeType,
        bool emissionEnabled,
        ParticleMinMaxCurve rateOverTime,
        IReadOnlyList<ParticleBurst> bursts,
        ParticleColorModule colorModule,
        ParticleSizeModule sizeModule,
        ParticleRotationModule rotModule,
        ParticleVelocityModule velModule,
        ParticleForceModule forceModule,
        ParticleNoiseModule noiseModule,
        ParticleUvModule uvModule,
        ParticleRenderMode renderMode,
        ParticleBlendMode detectedBlend,
        bool usedStrippedFallback,
        ParticleTrailModule? trailModule = null,
        ParticleSubModule? subModule = null)
    {
        var parts = new List<string>(5);
        parts.Add(shapeEnabled ? shapeType.ToString() : "Point");

        if (emissionEnabled)
        {
            float rate = rateOverTime.EstimateMaxValue();
            if (rate > 0.01f && bursts.Count > 0)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{rate:0.#}/s+{bursts.Count}B"));
            }
            else if (rate > 0.01f)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{rate:0.#}/s"));
            }
            else if (bursts.Count > 0)
            {
                parts.Add($"{bursts.Count} burst{(bursts.Count == 1 ? string.Empty : "s")}");
            }
            else
            {
                parts.Add("0/s");
            }
        }
        else
        {
            parts.Add("EmitOff");
        }

        var mods = new List<string>(6);
        if (colorModule.Enabled) mods.Add("Color");
        if (sizeModule.Enabled) mods.Add("Size");
        if (rotModule.Enabled) mods.Add("Rot");
        if (velModule.Enabled) mods.Add("Vel");
        if (forceModule.Enabled) mods.Add("Force");
        if (noiseModule.Enabled) mods.Add("Noise");
        if (uvModule.Enabled && (uvModule.TilesX > 1 || uvModule.TilesY > 1))
        {
            mods.Add($"UV({uvModule.TilesX}x{uvModule.TilesY})");
        }
        if (trailModule is { Enabled: true })
        {
            mods.Add("Trails");
        }
        if (subModule is { Enabled: true, SubEmitters.Count: > 0 })
        {
            mods.Add("Sub");
        }
        if (mods.Count > 0)
        {
            parts.Add(string.Join('+', mods));
        }

        if (renderMode != ParticleRenderMode.Billboard)
        {
            parts.Add(renderMode.ToString());
        }

        parts.Add(detectedBlend switch
        {
            ParticleBlendMode.Additive => "Additive",
            ParticleBlendMode.Multiply => "Multiply",
            ParticleBlendMode.PremultipliedAlpha => "Premul",
            _ => "Alpha"
        });

        if (usedStrippedFallback)
        {
            parts.Add("Fallback");
        }

        return string.Join(" \u2022 ", parts);
    }
}

public sealed class ParticleEffectDocument : IDisposable
{
    private bool _disposed;

    public string Title { get; init; } = "ParticleSystem";
    public string SourceFileName { get; init; } = string.Empty;
    public string DiagnosticNotice { get; init; } = string.Empty;
    public bool HasStrippedFallback { get; init; }
    public IReadOnlyList<ParticleEmitterSpec> Emitters { get; init; } = Array.Empty<ParticleEmitterSpec>();
    public Dictionary<string, SKBitmap> Textures { get; init; } = new(StringComparer.Ordinal);
    public float SuggestedDuration { get; init; } = 5f;
    public Vector3 BoundsCenter { get; init; } = Vector3.Zero;
    public float BoundsRadius { get; init; } = 3f;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        foreach (var kv in Textures)
        {
            kv.Value?.Dispose();
        }
        Textures.Clear();
    }
}
