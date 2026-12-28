using System;
using System.Collections.Generic;
using Matrix = System.Numerics.Matrix4x4;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Models;

public sealed record Scene3DPhysicalLens(float FocalLength, Vec2 SensorSize, Vec2 Shift, int GateFit)
{
    public int Iso { get; init; } = 200;
    public float ShutterSpeed { get; init; } = 0.005f;
    public float Aperture { get; init; } = 16f;
    public bool HasPhysicalExposure { get; init; }
}

public readonly record struct Scene3DCameraGrading(uint LayerMask, Vec3? TriggerUnity);

public sealed record Scene3DCameraInfo(Scene3DAssetRef Source, string Name, Vec3 PositionRH,
    Vec3 ForwardRH, Vec3 UpRH, float NearClip, float FarClip, float FieldOfView, float? OrthographicSize,
    uint CullingMask, bool IsActive, bool IsMain, bool IsOverlay, Scene3DPhysicalLens? Lens, Scene3DCameraGrading? Grading)
{
    public const uint ClearFlagsSkybox = 1;
    public const uint ClearFlagsSolidColor = 2;
    public const uint ClearFlagsDepth = 3;
    public const uint ClearFlagsNothing = 4;

    public string Renderer { get; init; } = string.Empty;
    public int GameObjectLayer { get; init; }
    public Scene3DHdrpCameraData? Hdrp { get; init; }
    public int RendererIndex { get; init; } = -1;
    public RenderPathKind RenderingPath { get; init; } = RenderPathKind.Unknown;
    public int RawUnityRenderingPath { get; init; } = -1;
    public bool RenderPostProcessing { get; init; } = true;
    public bool RenderShadows { get; init; } = true;
    public int AntialiasingMode { get; init; }
    public int AntialiasingQuality { get; init; } = 1;
    public bool? AllowHdr { get; init; }
    public bool? AllowMsaa { get; init; }
    public uint ClearFlags { get; init; } = ClearFlagsSkybox;
    public Vec4 BackgroundColor { get; init; } = new(0.19215687f, 0.3019608f, 0.4745098f, 0f);
    public Vec4 ViewportRect { get; init; } = new(0f, 0f, 1f, 1f);
    public float CameraDepth { get; init; }
    public int TargetDisplay { get; init; }
    public IReadOnlyList<Scene3DAssetRef>? OverlayStackCameras { get; init; }
    public int RequiresDepthTextureOption { get; init; } = 2; // 0=Off, 1=On, 2=UsePipelineSettings
    public int RequiresOpaqueTextureOption { get; init; } = 2; // 0=Off, 1=On, 2=UsePipelineSettings
    public bool ClearDepth { get; init; } = true;
    public bool StopNaN { get; init; } = false;
    public SettingProvenance SettingsProvenance { get; init; } = SettingProvenance.Default;
    public Matrix View => Matrix.CreateLookTo(PositionRH, ForwardRH, UpRH);

    public (float X, float Y, float Width, float Height, bool IsSubRect) GetClampedNormalizedViewportRect()
    {
        float x = float.IsFinite(ViewportRect.X) ? ViewportRect.X : 0f;
        float y = float.IsFinite(ViewportRect.Y) ? ViewportRect.Y : 0f;
        float w = float.IsFinite(ViewportRect.Z) ? ViewportRect.Z : 1f;
        float h = float.IsFinite(ViewportRect.W) ? ViewportRect.W : 1f;
        if (w <= 0f || h <= 0f)
        {
            return (0f, 0f, 1f, 1f, false);
        }

        float x0 = Math.Clamp(x, 0f, 1f);
        float y0 = Math.Clamp(y, 0f, 1f);
        float x1 = Math.Clamp(x + w, 0f, 1f);
        float y1 = Math.Clamp(y + h, 0f, 1f);
        float cw = x1 - x0;
        float ch = y1 - y0;
        if (cw <= 1e-6f || ch <= 1e-6f)
        {
            return (0f, 0f, 1f, 1f, false);
        }

        bool isSubRect = x0 > 1e-5f || y0 > 1e-5f || cw < 1f - 1e-5f || ch < 1f - 1e-5f;
        return (x0, y0, cw, ch, isSubRect);
    }

    public float GetEffectiveAspectRatio(float targetWidth, float targetHeight)
    {
        float safeW = float.IsFinite(targetWidth) && targetWidth > 0f ? targetWidth : 1f;
        float safeH = float.IsFinite(targetHeight) && targetHeight > 0f ? targetHeight : 1f;
        var (_, _, normW, normH, _) = GetClampedNormalizedViewportRect();
        float pixelW = MathF.Max(1e-4f, safeW * normW);
        float pixelH = MathF.Max(1e-4f, safeH * normH);
        return pixelW / pixelH;
    }

    public (int X, int Y, int Width, int Height, bool IsSubRect) ComputePixelViewportBottomLeft(int targetWidth, int targetHeight)
    {
        int safeW = Math.Max(1, targetWidth);
        int safeH = Math.Max(1, targetHeight);
        var (nx, ny, nw, nh, isSubRect) = GetClampedNormalizedViewportRect();
        if (!isSubRect)
        {
            return (0, 0, safeW, safeH, false);
        }

        int x0 = Math.Clamp((int)MathF.Round(nx * safeW), 0, safeW - 1);
        int y0 = Math.Clamp((int)MathF.Round(ny * safeH), 0, safeH - 1);
        int x1 = Math.Clamp((int)MathF.Round((nx + nw) * safeW), x0 + 1, safeW);
        int y1 = Math.Clamp((int)MathF.Round((ny + nh) * safeH), y0 + 1, safeH);
        int pw = Math.Max(1, x1 - x0);
        int ph = Math.Max(1, y1 - y0);
        return (x0, y0, pw, ph, x0 > 0 || y0 > 0 || pw < safeW || ph < safeH);
    }

    public (int X, int Y, int Width, int Height, bool IsSubRect) ComputePixelViewportTopLeft(int targetWidth, int targetHeight)
    {
        int safeH = Math.Max(1, targetHeight);
        var (x, yBottom, w, h, isSubRect) = ComputePixelViewportBottomLeft(targetWidth, targetHeight);
        int yTop = Math.Clamp(safeH - (yBottom + h), 0, Math.Max(0, safeH - h));
        return (x, yTop, w, h, isSubRect);
    }

    public Vec4 ComputeClearColor(bool linearColorSpace)
    {
        float r = float.IsFinite(BackgroundColor.X) ? BackgroundColor.X : 0f;
        float g = float.IsFinite(BackgroundColor.Y) ? BackgroundColor.Y : 0f;
        float b = float.IsFinite(BackgroundColor.Z) ? BackgroundColor.Z : 0f;
        float a = float.IsFinite(BackgroundColor.W) ? BackgroundColor.W : 1f;
        if (!linearColorSpace)
        {
            return new Vec4(r, g, b, a);
        }

        return new Vec4(SrgbToLinearChannel(r), SrgbToLinearChannel(g), SrgbToLinearChannel(b), a);
    }

    private static float SrgbToLinearChannel(float c)
    {
        if (c <= 0f) return 0f;
        if (c <= 0.04045f) return c / 12.92f;
        return MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
    }

    public static Matrix OrthographicProjection(float aspect, float size, float near, float far)
    {
        float safeAspect = float.IsFinite(aspect) && aspect > 1e-6f ? aspect : 1f;
        float safeSize = float.IsFinite(size) && size > 1e-6f ? size : 5f;
        float safeNear = float.IsFinite(near) ? near : 0.1f;
        float safeFar = float.IsFinite(far) && far > safeNear + 1e-6f ? far : safeNear + 1000f;
        float depth = safeNear - safeFar;
        return new Matrix(1f / (safeSize * safeAspect), 0, 0, 0, 0, 1f / safeSize, 0, 0,
            0, 0, 2f / depth, 0, 0, 0, (safeNear + safeFar) / depth, 1);
    }

    public Matrix Projection(float aspect) => Projection(aspect, forcePerspective: false);

    public Matrix Projection(float targetWidth, float targetHeight, bool forcePerspective = false) =>
        Projection(GetEffectiveAspectRatio(targetWidth, targetHeight), forcePerspective);

    public Matrix Projection(float aspect, bool forcePerspective)
    {
        float safeAspect = float.IsFinite(aspect) && aspect > 1e-6f ? aspect : 1f;
        float safeNear = float.IsFinite(NearClip) && NearClip > 1e-6f ? NearClip : 0.01f;
        float safeFar = float.IsFinite(FarClip) && FarClip > safeNear + 1e-5f ? FarClip : MathF.Max(safeNear + 1f, safeNear * 1000f);

        if (!forcePerspective && OrthographicSize is { } size)
            return OrthographicProjection(safeAspect, size, float.IsFinite(NearClip) ? NearClip : safeNear, safeFar);

        float safeFov = float.IsFinite(FieldOfView) ? Math.Clamp(FieldOfView, 0.01f, 179.9f) : 60f;
        float halfHeight = MathF.Tan(safeFov * (MathF.PI / 360f));
        float halfWidth = halfHeight * safeAspect;
        var shift = Vec2.Zero;
        if (Lens is { } lens
            && float.IsFinite(lens.FocalLength) && lens.FocalLength > 1e-6f
            && float.IsFinite(lens.SensorSize.X) && lens.SensorSize.X > 1e-6f
            && float.IsFinite(lens.SensorSize.Y) && lens.SensorSize.Y > 1e-6f)
        {
            var film = lens.SensorSize / (2f * lens.FocalLength);
            bool fitWidth = lens.GateFit switch
            {
                2 => true, // Horizontal
                3 => safeAspect >= film.X / film.Y, // Fill
                4 => safeAspect < film.X / film.Y, // Overscan
                _ => false
            };
            halfHeight = fitWidth ? film.X / safeAspect : film.Y;
            halfWidth = lens.GateFit == 0 ? film.X : halfHeight * safeAspect;
            if (float.IsFinite(lens.Shift.X) && float.IsFinite(lens.Shift.Y) && halfWidth > 1e-6f && halfHeight > 1e-6f)
            {
                shift = 2f * lens.Shift * film / new Vec2(halfWidth, halfHeight);
            }
        }

        float depth = safeNear - safeFar;
        return new Matrix(1f / halfWidth, 0, 0, 0, 0, 1f / halfHeight, 0, 0,
            shift.X, shift.Y, (safeFar + safeNear) / depth, -1, 0, 0, 2f * safeFar * safeNear / depth, 0);
    }
}
