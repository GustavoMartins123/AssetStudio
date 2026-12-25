#nullable enable
using System;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia.Services.Viewport;

internal sealed class ViewportOrbit
{
    public float Yaw = 0.65f;
    public float Pitch = 0.42f;
    public float Distance = 25f;
    public System.Numerics.Vector3 Target;

    internal System.Numerics.Vector3 Eye
    {
        get
        {
            float cosP = MathF.Cos(Pitch);
            return Target + new System.Numerics.Vector3(
                MathF.Sin(Yaw) * cosP * Distance, MathF.Sin(Pitch) * Distance,
                MathF.Cos(Yaw) * cosP * Distance);
        }
    }
}

internal sealed class SceneViewportCamera
{
    internal float BaseRadius = 1f;
    private float unifiedOrbitNear = 0.01f;
    private float unifiedOrbitFar = 500f;
    internal readonly FreeFlyCameraState Studio = new();
    internal readonly ScenePlanarCamera Planar = new();
    internal readonly FreeFlyCameraState Inspection = new();
    private Scene3DCameraInfo? inspectionSource;
    internal readonly ViewportOrbit StudioOrbit = new();
    internal readonly ViewportOrbit InspectionOrbit = new();

    internal void ComputeUnifiedOrbitMatrices(
        float aspect,
        out System.Numerics.Matrix4x4 sysView,
        out System.Numerics.Matrix4x4 sysProj,
        out System.Numerics.Vector3 activeCamPos)
    {
        var eye = StudioOrbit.Eye;
        sysView = System.Numerics.Matrix4x4.CreateLookAt(eye, StudioOrbit.Target, System.Numerics.Vector3.UnitY);
        sysProj = ComputeOpenGlPerspectiveMatrix(aspect, fovDegrees: 50f, unifiedOrbitNear, unifiedOrbitFar);
        activeCamPos = eye;
    }

    private static System.Numerics.Matrix4x4 ComputeOpenGlPerspectiveMatrix(
        float aspectRatio,
        float fovDegrees,
        float nearPlane,
        float farPlane)
    {
        float safeAspect = float.IsFinite(aspectRatio) && aspectRatio > 0.01f ? aspectRatio : 16f / 9f;
        float fovRad = Math.Clamp(fovDegrees, 20f, 120f) * (MathF.PI / 180f);
        float near = Math.Max(0.001f, nearPlane);
        float far = Math.Max(near + 1f, farPlane);

        float yScale = 1.0f / MathF.Tan(fovRad * 0.5f);
        float xScale = yScale / safeAspect;
        float invRange = 1.0f / (near - far);

        return new System.Numerics.Matrix4x4(
            xScale, 0f, 0f, 0f,
            0f, yScale, 0f, 0f,
            0f, 0f, (far + near) * invRange, -1f,
            0f, 0f, (2f * far * near) * invRange, 0f);
    }

    internal void FocusAsset(Scene3DPreviewSnapshot snapshot, bool preserveCamera, MeshPreviewViewPreset viewPreset)
    {
        var fMin = snapshot.FocusBoundsMin;
        var fMax = snapshot.FocusBoundsMax;
        if ((fMax - fMin).LengthSquared() < 1e-6f)
        {
            fMin = snapshot.BoundsMin;
            fMax = snapshot.BoundsMax;
        }

        var center = (fMin + fMax) * 0.5f;
        float radius = MathF.Max(0.01f, (fMax - fMin).Length() * 0.5f);
        BaseRadius = radius;
        unifiedOrbitNear = Math.Clamp(radius * 0.01f, 0.001f, 0.5f);
        unifiedOrbitFar = Math.Max(100f, radius * 200f);
        inspectionSource = null;

        if (!preserveCamera)
        {
            StudioOrbit.Target = center;
            StudioOrbit.Distance = radius * 2.55f;
            ApplyUnifiedOrbitPresetAngles(viewPreset);
        }
    }

    internal void ApplyUnifiedOrbitPresetAngles(MeshPreviewViewPreset preset)
    {
        switch (preset)
        {
            case MeshPreviewViewPreset.Front:
                StudioOrbit.Yaw = 0f;
                StudioOrbit.Pitch = 0f;
                break;
            case MeshPreviewViewPreset.Back:
                StudioOrbit.Yaw = MathF.PI;
                StudioOrbit.Pitch = 0f;
                break;
            case MeshPreviewViewPreset.Left:
                StudioOrbit.Yaw = -MathF.PI * 0.5f;
                StudioOrbit.Pitch = 0f;
                break;
            case MeshPreviewViewPreset.Right:
                StudioOrbit.Yaw = MathF.PI * 0.5f;
                StudioOrbit.Pitch = 0f;
                break;
            case MeshPreviewViewPreset.Top:
                StudioOrbit.Yaw = 0f;
                StudioOrbit.Pitch = 1.52f;
                break;
            default:
                StudioOrbit.Yaw = 0.65f;
                StudioOrbit.Pitch = 0.35f;
                break;
        }
    }

    internal void FocusScene(Scene3DPreviewSnapshot snapshot, Scene3DPreviewViewModel viewModel, float aspect)
    {
        var fMin = snapshot.FocusBoundsMin;
        var fMax = snapshot.FocusBoundsMax;
        if ((fMax - fMin).LengthSquared() < 1e-6f)
        {
            fMin = snapshot.BoundsMin;
            fMax = snapshot.BoundsMax;
        }

        Studio.FocusBounds(fMin, fMax, snapshot.BoundsMin, snapshot.BoundsMax);
        Planar.Frame(fMin, fMax, snapshot.BoundsMin, snapshot.BoundsMax, aspect, viewModel.SelectedCamera.Camera);
        StudioOrbit.Target = (fMin + fMax) * 0.5f;
        float radius = MathF.Max(1f, (fMax - fMin).Length() * 0.5f);
        StudioOrbit.Distance = Math.Clamp(radius * 1.5f, 3f, 400f);
        StudioOrbit.Yaw = 0.65f;
        StudioOrbit.Pitch = 0.42f;
        inspectionSource = null;
        AlignInspectionCamera(snapshot, viewModel);

        viewModel.CameraMoveSpeed = Studio.MoveSpeed;
        viewModel.UpdateCameraReadout(viewModel.UsesPlanarNavigation ? Planar.Eye : viewModel.SelectedCamera.Camera?.PositionRH ?? Studio.Position);
    }

    internal void AlignInspectionCamera(Scene3DPreviewSnapshot snapshot, Scene3DPreviewViewModel vm)
    {
        if (!vm.ForcePerspective || vm.SelectedCamera.Camera is not { } source || ReferenceEquals(source, inspectionSource)) return;
        inspectionSource = source;
        var forward = source.ForwardRH;
        Inspection.Position = source.PositionRH;
        Inspection.YawRadians = MathF.Atan2(forward.X, forward.Z);
        Inspection.PitchRadians = Math.Clamp(MathF.Asin(Math.Clamp(forward.Y, -1, 1)),
            -FreeFlyCameraState.MaxPitchRadians, FreeFlyCameraState.MaxPitchRadians);
        bool hasValidClips = float.IsFinite(source.NearClip) && float.IsFinite(source.FarClip)
            && source.NearClip > 0f && source.FarClip > source.NearClip;
        Inspection.NearPlane = hasValidClips ? source.NearClip : Studio.NearPlane;
        Inspection.FarPlane = hasValidClips ? source.FarClip : Studio.FarPlane;
        Inspection.FovDegrees = source.FieldOfView;
        Inspection.PhysicalLens = source.Lens;
        Inspection.ViewportRect = source.ViewportRect;
        var center = (snapshot.FocusBoundsMin + snapshot.FocusBoundsMax) * 0.5f;
        InspectionOrbit.Distance = MathF.Max(0.1f, System.Numerics.Vector3.Distance(center, source.PositionRH));
        InspectionOrbit.Target = source.PositionRH + forward * InspectionOrbit.Distance;
        InspectionOrbit.Yaw = MathF.Atan2(-forward.X, -forward.Z);
        InspectionOrbit.Pitch = -Inspection.PitchRadians;
    }

    internal System.Numerics.Matrix4x4 Projection(float aspect, bool inspecting, bool walking)
    {
        if (inspecting && inspectionSource is { NearClip: > 0 } source)
            return source.Projection(aspect, 1f, forcePerspective: true);
        var camera = inspecting ? Inspection : Studio;
        if (!walking) return camera.ComputeProjectionMatrix(aspect);
        float near = Math.Clamp(camera.NearPlane, 0.03f, 0.08f);
        return ComputeOpenGlPerspectiveMatrix(aspect, camera.FovDegrees, near, Math.Max(near + 10f, camera.FarPlane));
    }
}
