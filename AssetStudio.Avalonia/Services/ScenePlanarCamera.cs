using System;
using Matrix = System.Numerics.Matrix4x4;
using Vec3 = System.Numerics.Vector3;

namespace AssetStudio.Avalonia.Services;

internal sealed class ScenePlanarCamera
{
    public Vec3 Eye { get; private set; }
    public float HalfHeight { get; private set; } = 1;
    public const float Near = 0.01f;
    public float Far { get; private set; } = 100;
    public Scene3DCameraInfo? Source { get; private set; }

    // The scene mesh conversion mirrors Unity X. Looking along +Z keeps Unity X to the right.
    public Matrix View => Matrix.CreateLookTo(Eye, Vec3.UnitZ, Vec3.UnitY);
    public Matrix Projection(float aspect) => Scene3DCameraInfo.OrthographicProjection(aspect, HalfHeight, Near, Far);

    public void Frame(Vec3 min, Vec3 max, Vec3 fullMin, Vec3 fullMax, float aspect, Scene3DCameraInfo? source)
    {
        Source = source;
        var center = (min + max) * 0.5f;
        var size = max - min;
        HalfHeight = MathF.Max(0.1f, 0.55f * MathF.Max(size.Y, size.X / aspect));
        if (source != null)
        {
            float distance = MathF.Max(source.NearClip, Vec3.Dot(center - source.PositionRH, source.ForwardRH));
            center = source.PositionRH + distance * source.ForwardRH;
            HalfHeight = source.OrthographicSize ?? distance * MathF.Tan(source.FieldOfView * (MathF.PI / 360f));
        }
        float padding = MathF.Max(1f, (fullMax.Z - fullMin.Z) * 0.01f);
        Eye = new(center.X, center.Y, fullMin.Z - padding);
        Far = fullMax.Z - Eye.Z + padding;
    }

    public void Pan(float dx, float dy, float viewportHeight) =>
        Eye += new Vec3(-dx, -dy, 0) * (2f * HalfHeight / viewportHeight);

    public void Zoom(float wheelDelta) => HalfHeight = Math.Clamp(HalfHeight * MathF.Pow(0.86f, wheelDelta), 0.001f, 1e7f);
}
