using System;
using Matrix = System.Numerics.Matrix4x4;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;

namespace AssetStudio.Models;

public sealed record Scene3DPhysicalLens(float FocalLength, Vec2 SensorSize, Vec2 Shift, int GateFit);

public readonly record struct Scene3DCameraGrading(uint LayerMask, Vec3? TriggerUnity);

public sealed record Scene3DCameraInfo(Scene3DAssetRef Source, string Name, Vec3 PositionRH,
    Vec3 ForwardRH, Vec3 UpRH, float NearClip, float FarClip, float FieldOfView, float? OrthographicSize,
    uint CullingMask, bool IsActive, bool IsMain, bool IsOverlay, Scene3DPhysicalLens? Lens, Scene3DCameraGrading? Grading)
{
    public string Renderer { get; init; } = string.Empty;
    public Scene3DHdrpCameraData? Hdrp { get; init; }
    public Matrix View => Matrix.CreateLookTo(PositionRH, ForwardRH, UpRH);

    public static Matrix OrthographicProjection(float aspect, float size, float near, float far)
    {
        float depth = near - far;
        return new Matrix(1f / (size * aspect), 0, 0, 0, 0, 1f / size, 0, 0,
            0, 0, 2f / depth, 0, 0, 0, (near + far) / depth, 1);
    }

    public Matrix Projection(float aspect) => Projection(aspect, forcePerspective: false);

    public Matrix Projection(float aspect, bool forcePerspective)
    {
        float depth = NearClip - FarClip;
        if (!forcePerspective && OrthographicSize is { } size)
            return OrthographicProjection(aspect, size, NearClip, FarClip);

        float halfHeight = MathF.Tan(FieldOfView * (MathF.PI / 360f));
        float halfWidth = halfHeight * aspect;
        var shift = Vec2.Zero;
        if (Lens is { } lens)
        {
            var film = lens.SensorSize / (2f * lens.FocalLength);
            bool fitWidth = lens.GateFit switch
            {
                2 => true, // Horizontal
                3 => aspect >= film.X / film.Y, // Fill
                4 => aspect < film.X / film.Y, // Overscan
                _ => false
            };
            halfHeight = fitWidth ? film.X / aspect : film.Y;
            halfWidth = lens.GateFit == 0 ? film.X : halfHeight * aspect;
            shift = 2f * lens.Shift * film / new Vec2(halfWidth, halfHeight);
        }
        return new Matrix(1f / halfWidth, 0, 0, 0, 0, 1f / halfHeight, 0, 0,
            shift.X, shift.Y, (FarClip + NearClip) / depth, -1, 0, 0, 2f * FarClip * NearClip / depth, 0);
    }
}
