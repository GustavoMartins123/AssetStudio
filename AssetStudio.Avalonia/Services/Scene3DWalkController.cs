#nullable enable
using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace AssetStudio.Avalonia.Services;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;

/// <summary>
/// Configuration parameters for the Walk Mode avatar capsule and 1st/3rd-person camera rig.
/// </summary>
public struct WalkAvatarConfig
{
    public float Radius;
    public float Height;
    public float EyeHeightRatio;
    public float StepOffset;
    public float SlopeLimitDegrees;
    public float Gravity;
    public float JumpSpeed;
    public float WalkSpeed;
    public float SprintMultiplier;
    public float SlowMultiplier;
    public float GroundAcceleration;
    public float GroundDeceleration;
    public float TurnFrictionMultiplier;
    public float SlopeUphillTractionMin;
    public float AirAcceleration;
    public float AirDrag;
    public float JumpReleaseGravityMultiplier;
    public float CoyoteTimeSeconds;
    public float JumpBufferSeconds;
    public float GroundStickDistance;
    public float ThirdPersonDistance;
    public float ThirdPersonMinDistance;
    public float ThirdPersonMaxDistance;
    public float ThirdPersonHeightOffset;
    public float ThirdPersonCameraRadius;
    public float MaxSubstepDt;
    public int MaxSlidePlanes;
    public float SkinWidth;

    public static WalkAvatarConfig Default => new()
    {
        Radius = 0.35f,
        Height = 1.75f,
        EyeHeightRatio = 0.90f,
        StepOffset = 0.42f,
        SlopeLimitDegrees = 55f,
        Gravity = -18.0f,
        JumpSpeed = 6.8f,
        WalkSpeed = 4.5f,
        SprintMultiplier = 2.0f,
        SlowMultiplier = 0.40f,
        GroundAcceleration = 48.0f,
        GroundDeceleration = 52.0f,
        TurnFrictionMultiplier = 2.1f,
        SlopeUphillTractionMin = 0.85f,
        AirAcceleration = 18.0f,
        AirDrag = 1.8f,
        JumpReleaseGravityMultiplier = 1.0f,
        CoyoteTimeSeconds = 0.12f,
        JumpBufferSeconds = 0.12f,
        GroundStickDistance = 0.25f,
        ThirdPersonDistance = 3.5f,
        ThirdPersonMinDistance = 1.0f,
        ThirdPersonMaxDistance = 16.0f,
        ThirdPersonHeightOffset = 1.45f,
        ThirdPersonCameraRadius = 0.18f,
        MaxSubstepDt = 1f / 120f,
        MaxSlidePlanes = 4,
        SkinWidth = 0.01f
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float SafeRadius()
        => float.IsFinite(Radius) ? Math.Clamp(Radius, 0.10f, 3.0f) : 0.35f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float SafeHeight()
    {
        float r = SafeRadius();
        float h = float.IsFinite(Height) ? Height : 1.75f;
        return Math.Clamp(h, r * 2f + 0.05f, 10.0f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float SafeEyeHeight()
    {
        float h = SafeHeight();
        float ratio = float.IsFinite(EyeHeightRatio) ? Math.Clamp(EyeHeightRatio, 0.5f, 0.98f) : 0.90f;
        return h * ratio;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float SafeStepOffset()
    {
        float h = SafeHeight();
        float s = float.IsFinite(StepOffset) ? StepOffset : 0.35f;
        return Math.Clamp(s, 0f, MathF.Min(h * 0.55f, 1.5f));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float SafeCosSlopeLimit()
    {
        float deg = float.IsFinite(SlopeLimitDegrees) ? Math.Clamp(SlopeLimitDegrees, 5f, 80f) : 55f;
        return MathF.Cos(deg * (MathF.PI / 180f));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float SafeWalkSpeed()
        => float.IsFinite(WalkSpeed) ? Math.Clamp(WalkSpeed, 0.25f, 100f) : 4.5f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float SafeGroundAcceleration()
        => float.IsFinite(GroundAcceleration) && GroundAcceleration > 0.1f ? Math.Clamp(GroundAcceleration, 1f, 200f) : 38.0f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float SafeGroundDeceleration()
        => float.IsFinite(GroundDeceleration) && GroundDeceleration > 0.1f ? Math.Clamp(GroundDeceleration, 1f, 200f) : 42.0f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float SafeTurnFrictionMultiplier()
        => float.IsFinite(TurnFrictionMultiplier) && TurnFrictionMultiplier >= 1f ? Math.Clamp(TurnFrictionMultiplier, 1f, 5f) : 2.1f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float SafeSlopeUphillTractionMin()
        => float.IsFinite(SlopeUphillTractionMin) ? Math.Clamp(SlopeUphillTractionMin, 0.35f, 1f) : 0.85f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float SafeJumpReleaseGravityMultiplier()
        => float.IsFinite(JumpReleaseGravityMultiplier) && JumpReleaseGravityMultiplier >= 1f ? Math.Clamp(JumpReleaseGravityMultiplier, 1f, 3f) : 1.0f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float SafeAirAcceleration()
        => float.IsFinite(AirAcceleration) && AirAcceleration > 0.1f ? Math.Clamp(AirAcceleration, 0.5f, 100f) : 18.0f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float SafeAirDrag()
        => float.IsFinite(AirDrag) && AirDrag >= 0f ? Math.Clamp(AirDrag, 0f, 50f) : 1.8f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float SafeThirdPersonDistance()
    {
        float minD = float.IsFinite(ThirdPersonMinDistance) ? Math.Clamp(ThirdPersonMinDistance, 0.4f, 6f) : 1.0f;
        float maxD = float.IsFinite(ThirdPersonMaxDistance) ? Math.Clamp(ThirdPersonMaxDistance, minD + 0.5f, 50f) : 16.0f;
        float d = float.IsFinite(ThirdPersonDistance) ? ThirdPersonDistance : 3.5f;
        return Math.Clamp(d, minD, maxD);
    }
}

/// <summary>
/// Per-tick immutable input snapshot passed to <see cref="Scene3DWalkController.Step"/> (zero allocations).
/// </summary>
public readonly struct WalkInputState
{
    public readonly float MoveForward;
    public readonly float MoveRight;
    public readonly bool JumpPressed;
    public readonly bool JumpHeld;
    public readonly bool SprintHeld;
    public readonly bool SlowHeld;
    public readonly float DeltaYawRadians;
    public readonly float DeltaPitchRadians;

    public WalkInputState(
        float moveForward,
        float moveRight,
        bool jumpPressed = false,
        bool jumpHeld = false,
        bool sprintHeld = false,
        bool slowHeld = false,
        float deltaYawRadians = 0f,
        float deltaPitchRadians = 0f)
    {
        MoveForward = moveForward;
        MoveRight = moveRight;
        JumpPressed = jumpPressed;
        JumpHeld = jumpHeld;
        SprintHeld = sprintHeld;
        SlowHeld = slowHeld;
        DeltaYawRadians = deltaYawRadians;
        DeltaPitchRadians = deltaPitchRadians;
    }

    public bool HasMovementIntent => MathF.Abs(MoveForward) > 1e-4f || MathF.Abs(MoveRight) > 1e-4f || JumpPressed;
}

/// <summary>
/// Clean visual descriptor hook for rendering the Walk Mode avatar in 3rd-person.
/// Defaults to <see cref="ProceduralCapsuleAvatarDescriptor"/> and is designed so a custom
/// skinned or static character mesh can be plugged in later without touching walk physics.
/// </summary>
public interface IAvatarVisualDescriptor
{
    string DescriptorId { get; }
    string DisplayName { get; }
    Vector3 LocalBoundsMin { get; }
    Vector3 LocalBoundsMax { get; }
    Vector3 PivotOffset { get; }
    int VertexCount { get; }
    int IndexCount { get; }
    int GeometryVersion { get; }

    /// <summary>
    /// Synchronizes procedural or rigged avatar geometry for the requested capsule dimensions.
    /// Returns true if vertex/index buffers changed and need GPU re-upload.
    /// </summary>
    bool EnsureDimensions(float radius, float height);

    /// <summary>
    /// Interleaved [px, py, pz, nx, ny, nz] (6 floats/vertex) in right-handed local space (feet at Y=0, facing +Z).
    /// </summary>
    ReadOnlySpan<float> InterleavedPositionsAndNormals { get; }

    /// <summary>
    /// Right-handed CCW triangle indices for the avatar mesh.
    /// </summary>
    ReadOnlySpan<int> TriangleIndices { get; }

    /// <summary>
    /// Computes the right-handed world transform for rendering this avatar at <paramref name="feetPosition"/>
    /// oriented along <paramref name="facingYawRadians"/> (+Z rotated by yaw around +Y).
    /// </summary>
    Matrix4x4 ComputeWorldMatrix(Vector3 feetPosition, float facingYawRadians);
}

/// <summary>
/// Procedural capsule + directional visor avatar mesh generated once per (Radius, Height) pair.
/// Zero allocations during rendering or physics ticks.
/// </summary>
public sealed class ProceduralCapsuleAvatarDescriptor : IAvatarVisualDescriptor
{
    private const int RadialSegments = 20;
    private const int HemisphereRings = 6;

    private float[] _vertices = Array.Empty<float>();
    private int[] _indices = Array.Empty<int>();
    private float _builtRadius = -1f;
    private float _builtHeight = -1f;
    private int _geometryVersion;

    public string DescriptorId => "builtin.procedural-capsule";
    public string DisplayName => "Capsule Avatar";
    public Vector3 LocalBoundsMin { get; private set; }
    public Vector3 LocalBoundsMax { get; private set; }
    public Vector3 PivotOffset => Vector3.Zero;
    public int VertexCount => _vertices.Length / 6;
    public int IndexCount => _indices.Length;
    public int GeometryVersion => _geometryVersion;
    public ReadOnlySpan<float> InterleavedPositionsAndNormals => _vertices;
    public ReadOnlySpan<int> TriangleIndices => _indices;

    public ProceduralCapsuleAvatarDescriptor(float radius = 0.35f, float height = 1.75f)
    {
        EnsureDimensions(radius, height);
    }

    public bool EnsureDimensions(float radius, float height)
    {
        float r = Math.Clamp(float.IsFinite(radius) ? radius : 0.35f, 0.10f, 3.0f);
        float h = Math.Clamp(float.IsFinite(height) ? height : 1.75f, r * 2f + 0.05f, 10.0f);
        if (MathF.Abs(r - _builtRadius) < 1e-4f && MathF.Abs(h - _builtHeight) < 1e-4f && _vertices.Length > 0)
        {
            return false;
        }

        BuildMesh(r, h);
        _builtRadius = r;
        _builtHeight = h;
        _geometryVersion++;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Matrix4x4 ComputeWorldMatrix(Vector3 feetPosition, float facingYawRadians)
    {
        return Matrix4x4.CreateRotationY(facingYawRadians) * Matrix4x4.CreateTranslation(feetPosition);
    }

    private void BuildMesh(float radius, float height)
    {
        // Build capsule standing from Y=0 to Y=height, plus a sleek forward visor wedge on +Z near eye level
        // so avatar heading is immediately legible in 3rd-person view.
        float lowerCenterY = radius;
        float upperCenterY = height - radius;

        int latRings = HemisphereRings * 2 + 2; // bottom pole..lower equator, upper equator..top pole
        int cols = RadialSegments + 1;
        int capsuleVertCount = latRings * cols;
        int capsuleTriCount = (latRings - 1) * RadialSegments * 2;

        // Forward visor box (6 quads = 24 verts, 12 tris)
        const int visorVertCount = 24;
        const int visorTriCount = 12;

        int totalVerts = capsuleVertCount + visorVertCount;
        int totalIndices = (capsuleTriCount + visorTriCount) * 3;

        var verts = new float[totalVerts * 6];
        var indices = new int[totalIndices];

        int vCursor = 0;
        for (int ring = 0; ring < latRings; ring++)
        {
            float phi;
            float centerY;
            if (ring <= HemisphereRings)
            {
                // Bottom hemisphere: -pi/2 to 0
                float t = (float)ring / HemisphereRings;
                phi = -MathF.PI * 0.5f + t * (MathF.PI * 0.5f);
                centerY = lowerCenterY;
            }
            else
            {
                // Top hemisphere: 0 to +pi/2
                float t = (float)(ring - HemisphereRings - 1) / HemisphereRings;
                phi = t * (MathF.PI * 0.5f);
                centerY = upperCenterY;
            }

            float cosPhi = MathF.Cos(phi);
            float sinPhi = MathF.Sin(phi);
            float y = centerY + sinPhi * radius;

            for (int seg = 0; seg <= RadialSegments; seg++)
            {
                float theta = (float)seg / RadialSegments * (MathF.PI * 2f);
                float sinT = MathF.Sin(theta);
                float cosT = MathF.Cos(theta);

                float nx = cosPhi * sinT;
                float ny = sinPhi;
                float nz = cosPhi * cosT;

                verts[vCursor++] = nx * radius;
                verts[vCursor++] = y;
                verts[vCursor++] = nz * radius;
                verts[vCursor++] = nx;
                verts[vCursor++] = ny;
                verts[vCursor++] = nz;
            }
        }

        int iCursor = 0;
        for (int ring = 0; ring < latRings - 1; ring++)
        {
            int rowA = ring * cols;
            int rowB = (ring + 1) * cols;
            for (int seg = 0; seg < RadialSegments; seg++)
            {
                int a0 = rowA + seg;
                int a1 = rowA + seg + 1;
                int b0 = rowB + seg;
                int b1 = rowB + seg + 1;

                // Right-handed outward CCW winding
                indices[iCursor++] = a0;
                indices[iCursor++] = a1;
                indices[iCursor++] = b1;

                indices[iCursor++] = a0;
                indices[iCursor++] = b1;
                indices[iCursor++] = b0;
            }
        }

        // Append subtle directional visor protruding slightly along +Z near head/eye height
        float visorY = MathF.Min(height - radius * 0.65f, height * 0.80f);
        float vw = radius * 0.52f;
        float vh = MathF.Max(0.05f, radius * 0.22f);
        float vz0 = radius * 0.62f;
        float vz1 = radius * 1.16f;
        int baseVert = capsuleVertCount;
        AppendBox(
            verts, ref vCursor,
            indices, ref iCursor,
            ref baseVert,
            new Vector3(-vw, visorY - vh, vz0),
            new Vector3(vw, visorY + vh, vz1));

        _vertices = verts;
        _indices = indices;
        LocalBoundsMin = new Vector3(-radius, 0f, -radius);
        LocalBoundsMax = new Vector3(radius, height, MathF.Max(radius, vz1));
    }

    private static void AppendBox(
        float[] verts, ref int vCursor,
        int[] indices, ref int iCursor,
        ref int baseVert,
        Vector3 min, Vector3 max)
    {
        // +Z front
        AppendQuad(verts, ref vCursor, indices, ref iCursor, ref baseVert,
            new Vector3(min.X, min.Y, max.Z), new Vector3(max.X, min.Y, max.Z),
            new Vector3(max.X, max.Y, max.Z), new Vector3(min.X, max.Y, max.Z),
            Vector3.UnitZ);
        // -Z back
        AppendQuad(verts, ref vCursor, indices, ref iCursor, ref baseVert,
            new Vector3(max.X, min.Y, min.Z), new Vector3(min.X, min.Y, min.Z),
            new Vector3(min.X, max.Y, min.Z), new Vector3(max.X, max.Y, min.Z),
            -Vector3.UnitZ);
        // +X right
        AppendQuad(verts, ref vCursor, indices, ref iCursor, ref baseVert,
            new Vector3(max.X, min.Y, max.Z), new Vector3(max.X, min.Y, min.Z),
            new Vector3(max.X, max.Y, min.Z), new Vector3(max.X, max.Y, max.Z),
            Vector3.UnitX);
        // -X left
        AppendQuad(verts, ref vCursor, indices, ref iCursor, ref baseVert,
            new Vector3(min.X, min.Y, min.Z), new Vector3(min.X, min.Y, max.Z),
            new Vector3(min.X, max.Y, max.Z), new Vector3(min.X, max.Y, min.Z),
            -Vector3.UnitX);
        // +Y top
        AppendQuad(verts, ref vCursor, indices, ref iCursor, ref baseVert,
            new Vector3(min.X, max.Y, max.Z), new Vector3(max.X, max.Y, max.Z),
            new Vector3(max.X, max.Y, min.Z), new Vector3(min.X, max.Y, min.Z),
            Vector3.UnitY);
        // -Y bottom
        AppendQuad(verts, ref vCursor, indices, ref iCursor, ref baseVert,
            new Vector3(min.X, min.Y, min.Z), new Vector3(max.X, min.Y, min.Z),
            new Vector3(max.X, min.Y, max.Z), new Vector3(min.X, min.Y, max.Z),
            -Vector3.UnitY);
    }

    private static void AppendQuad(
        float[] verts, ref int vCursor,
        int[] indices, ref int iCursor,
        ref int baseVert,
        Vector3 a, Vector3 b, Vector3 c, Vector3 d,
        Vector3 n)
    {
        int i0 = baseVert;
        baseVert += 4;
        WriteVert(verts, ref vCursor, a, n);
        WriteVert(verts, ref vCursor, b, n);
        WriteVert(verts, ref vCursor, c, n);
        WriteVert(verts, ref vCursor, d, n);

        indices[iCursor++] = i0;
        indices[iCursor++] = i0 + 1;
        indices[iCursor++] = i0 + 2;
        indices[iCursor++] = i0;
        indices[iCursor++] = i0 + 2;
        indices[iCursor++] = i0 + 3;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteVert(float[] verts, ref int cursor, Vector3 p, Vector3 n)
    {
        verts[cursor++] = p.X;
        verts[cursor++] = p.Y;
        verts[cursor++] = p.Z;
        verts[cursor++] = n.X;
        verts[cursor++] = n.Y;
        verts[cursor++] = n.Z;
    }
}

/// <summary>
/// Per-tick residency gating and horizontal boundary constraints supplied by streaming collision.
/// </summary>
public readonly struct WalkResidencyConstraint
{
    public static WalkResidencyConstraint Unrestricted => default;

    public readonly bool GateGravity;
    public readonly bool HoldHorizontalMovement;
    public readonly bool ClampToResidentBounds;
    public readonly Vector3 ResidentBoundsMin;
    public readonly Vector3 ResidentBoundsMax;
    public readonly float BoundaryMargin;

    public WalkResidencyConstraint(
        bool gateGravity,
        bool holdHorizontalMovement = false,
        bool clampToResidentBounds = false,
        Vector3 residentBoundsMin = default,
        Vector3 residentBoundsMax = default,
        float boundaryMargin = 0f)
    {
        GateGravity = gateGravity;
        HoldHorizontalMovement = holdHorizontalMovement;
        ClampToResidentBounds = clampToResidentBounds;
        ResidentBoundsMin = residentBoundsMin;
        ResidentBoundsMax = residentBoundsMax;
        BoundaryMargin = boundaryMargin;
    }
}

/// <summary>
/// High-fluidity, zero-allocation-per-tick avatar capsule walk controller supporting:
/// - Velocity-adaptive substepped capsule collision resolution against all 5 Unity collider types (Box, Sphere, Capsule, Mesh, Terrain)
/// - Gravity, ground detection/snap, downhill ground stick, coyote time, jump buffer, slope limit clamping
/// - Iterative wall-slide (up to 4 planes) eliminating corner-snagging
/// - Smooth stair step-up up to <see cref="WalkAvatarConfig.StepOffset"/>
/// - 1st-person eye camera &amp; 3rd-person orbit/spring-arm camera with wall collision pullback
/// - Instant Free Cam ↔ Walk toggle preserving exact camera position, yaw, and pitch
/// </summary>
public sealed class Scene3DWalkController
{
    public const float MaxPitchRadians = FreeFlyCameraState.MaxPitchRadians;
    private const int ContactBufferCapacity = 64;
    private const int MaxDepenetrationIterations = 4;
    private const float DefaultBubbleLoadTimeEmaSeconds = 0.15f;
    private const float DefaultEnvelopeBaseFloorRadius = 8.0f;
    private const float DefaultEnvelopeSafetyMargin = 4.0f;

    private WalkAvatarConfig _config = WalkAvatarConfig.Default;
    private IAvatarVisualDescriptor _avatarVisual;
    private Vector3 _feetPosition;
    private bool _insidePhysicsStep;
    private float _coyoteTimer;
    private float _jumpBufferTimer;
    private float _currentSpringArmDistance;
    private float _lastTargetSpringArmDistance;
    private float _smoothedStepOffsetY;
    private float _smoothedCameraPivotY;
    private bool _cameraPivotYInitialized;
    private float _smoothedTurnRateRadPerSec;
    private bool _springArmInitialized;
    private bool _needsPhysicsSettle;
    private Vector3 _desiredHorizVelXZ;
    private Vector3 _steepSlideVelXZ;
    private Vector3 _lastSteepSlopeNormal = Vector3.UnitY;

    // Version-stamped O(1) ComputeCameraPose cache (eliminates 3-4x redundant spring-arm raycasts per frame).
    private long _cameraPoseStateVersion = 1;
    private bool _cameraPoseCacheValid;
    private long _cachedCameraPoseVersion;
    private Scene3DColliderIndex? _cachedCameraPoseIndex;
    private int _cachedCameraPoseBubbleVersion;
    private bool _cachedCameraPoseHasColliders;
    private ColliderQueryFilter _cachedCameraPoseFilter;
    private bool _cachedCameraPoseIsThirdPerson;
    private float _cachedCameraPoseThirdPersonDist;
    private float _cachedCameraPoseThirdPersonHeightOffset;
    private float _cachedCameraPoseThirdPersonCameraRadius;
    private float _cachedCameraPoseHeight;
    private float _cachedCameraPoseEyeHeightRatio;
    private Vector3 _cachedCameraPoseEye;
    private Vector3 _cachedCameraPoseTarget;
    private Vector3 _cachedCameraPoseForward;
    private long _cameraPoseCacheHits;
    private long _cameraPoseCacheMisses;

    private float _yawRadians = MathF.PI;
    private float _pitchRadians = -0.15f;
    private bool _isThirdPerson = true;

    internal long CameraPoseCacheHits => _cameraPoseCacheHits;
    internal long CameraPoseCacheMisses => _cameraPoseCacheMisses;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void InvalidateCameraPoseCache()
    {
        _cameraPoseStateVersion++;
        _cameraPoseCacheValid = false;
    }

    public Vector3 FeetPosition
    {
        get => _feetPosition;
        set
        {
            if (_feetPosition != value || !_insidePhysicsStep)
            {
                _feetPosition = value;
                if (!_insidePhysicsStep)
                {
                    _cameraPivotYInitialized = false;
                }
                InvalidateCameraPoseCache();
            }
        }
    }
    public Vector3 Velocity { get; set; }
    public float YawRadians
    {
        get => _yawRadians;
        set
        {
            if (_yawRadians != value)
            {
                _yawRadians = value;
                InvalidateCameraPoseCache();
            }
        }
    }
    public float PitchRadians
    {
        get => _pitchRadians;
        set
        {
            if (_pitchRadians != value)
            {
                _pitchRadians = value;
                InvalidateCameraPoseCache();
            }
        }
    }
    public float AvatarHeadingYawRadians { get; set; } = MathF.PI;
    public bool IsThirdPerson
    {
        get => _isThirdPerson;
        set
        {
            if (_isThirdPerson != value)
            {
                _isThirdPerson = value;
                InvalidateCameraPoseCache();
            }
        }
    }
    public bool IsGrounded { get; private set; }
    public bool IsGravityGated { get; private set; }
    public bool IsClampedByResidentBoundary { get; private set; }
    public float BubbleLoadTimeEmaSeconds { get; set; } = DefaultBubbleLoadTimeEmaSeconds;
    public bool IsSteppingUp { get; private set; }
    public bool IsOnTooSteepSlope { get; private set; }
    public Vector3 GroundNormal { get; private set; } = Vector3.UnitY;
    public int LastGroundColliderIndex { get; private set; } = -1;
    public Scene3DColliderShapeType LastGroundShapeType { get; private set; }
    public float HorizontalSpeed => MathF.Sqrt(Velocity.X * Velocity.X + Velocity.Z * Velocity.Z);
    public float VerticalSpeed => Velocity.Y;
    public float HeightAboveGround { get; private set; }
    public bool HasGroundBeneath { get; private set; }
    public Vector3 ShadowGroundPoint { get; private set; }
    public Vector3 ShadowGroundNormal { get; private set; } = Vector3.UnitY;
    public float TurnAngularVelocityRadPerSec => _smoothedTurnRateRadPerSec;
    public float SmoothedCameraPivotY => _cameraPivotYInitialized ? _smoothedCameraPivotY : ComputeRawThirdPersonPivotY();
    public bool JustJumped { get; private set; }
    public bool JustLanded { get; private set; }
    public bool IsSprinting { get; private set; }
    public bool HasMoveIntent { get; private set; }
    public float CurrentSpringArmDistance => _springArmInitialized ? _currentSpringArmDistance : _config.SafeThirdPersonDistance();

    public WalkCharacterMotionInput CreateMotionInput() => new(
        horizontalSpeed: HorizontalSpeed,
        verticalSpeed: Velocity.Y,
        isGrounded: IsGrounded,
        isSprinting: IsSprinting,
        hasMoveIntent: HasMoveIntent,
        justJumped: JustJumped,
        justLanded: JustLanded,
        isOnTooSteepSlope: IsOnTooSteepSlope,
        slopeLimitCos: _config.SafeCosSlopeLimit(),
        avatarWorldMatrix: ComputeAvatarWorldMatrix(),
        turnAngularVelocity: _smoothedTurnRateRadPerSec);

    public ref WalkAvatarConfig Config => ref _config;

    public IAvatarVisualDescriptor AvatarVisual
    {
        get => _avatarVisual;
        set => _avatarVisual = value ?? throw new ArgumentNullException(nameof(value));
    }

    public Scene3DWalkController(IAvatarVisualDescriptor? avatarVisual = null)
    {
        _avatarVisual = avatarVisual ?? new ProceduralCapsuleAvatarDescriptor(_config.Radius, _config.Height);
        _currentSpringArmDistance = _config.ThirdPersonDistance;
        _lastTargetSpringArmDistance = _config.ThirdPersonDistance;
    }

    public bool IsPhysicsActive => !IsGrounded
        || IsGravityGated
        || IsOnTooSteepSlope
        || _needsPhysicsSettle
        || HasMoveIntent
        || IsSprinting
        || JustJumped
        || JustLanded
        || Velocity.LengthSquared() > 1e-4f
        || _steepSlideVelXZ.LengthSquared() > 1e-4f
        || MathF.Abs(_smoothedStepOffsetY) > 1e-3f
        || MathF.Abs(_smoothedTurnRateRadPerSec) > 1e-3f
        || _jumpBufferTimer > 0f
        || (IsThirdPerson && _cameraPivotYInitialized && MathF.Abs(ComputeRawThirdPersonPivotY() - _smoothedCameraPivotY) > 1e-3f)
        || (IsThirdPerson && _springArmInitialized && MathF.Abs(_lastTargetSpringArmDistance - _currentSpringArmDistance) > 1e-3f);

    /// <summary>
    /// Computes the avatar's velocity- and direction-aware protected collision envelope with uncapped
    /// horizontal look-ahead and dynamic vertical reach derived from rolling bubble load time EMA.
    /// </summary>
    public WalkCollisionEnvelope ComputeCollisionEnvelope(
        bool isActive = true,
        float baseFloorRadius = DefaultEnvelopeBaseFloorRadius,
        float safetyMargin = DefaultEnvelopeSafetyMargin)
    {
        float radius = _config.SafeRadius();
        float height = _config.SafeHeight();
        float safeBaseFloor = float.IsFinite(baseFloorRadius) && baseFloorRadius > 0f
            ? baseFloorRadius
            : DefaultEnvelopeBaseFloorRadius;
        float coreRadius = MathF.Max(radius * 4f, MathF.Max(safeBaseFloor, height * 2.5f));
        float safeMargin = float.IsFinite(safetyMargin) && safetyMargin >= 0f
            ? safetyMargin
            : DefaultEnvelopeSafetyMargin;
        float loadEma = float.IsFinite(BubbleLoadTimeEmaSeconds) && BubbleLoadTimeEmaSeconds > 0.02f
            ? BubbleLoadTimeEmaSeconds
            : DefaultBubbleLoadTimeEmaSeconds;

        var horizVel = new Vector3(
            float.IsFinite(Velocity.X) ? Velocity.X : 0f,
            0f,
            float.IsFinite(Velocity.Z) ? Velocity.Z : 0f);
        if (_desiredHorizVelXZ.LengthSquared() > horizVel.LengthSquared()
            && float.IsFinite(_desiredHorizVelXZ.X)
            && float.IsFinite(_desiredHorizVelXZ.Z))
        {
            horizVel = new Vector3(_desiredHorizVelXZ.X, 0f, _desiredHorizVelXZ.Z);
        }

        float vy = float.IsFinite(Velocity.Y) ? Velocity.Y : 0f;
        var vel = new Vector3(horizVel.X, vy, horizVel.Z);
        var origin = _feetPosition;
        if (!float.IsFinite(origin.X) || !float.IsFinite(origin.Y) || !float.IsFinite(origin.Z))
        {
            origin = Vector3.Zero;
        }

        float horizSpeed = horizVel.Length();
        float horizLookAhead = horizSpeed * loadEma + safeMargin;
        float minX = origin.X - coreRadius;
        float maxX = origin.X + coreRadius;
        float minZ = origin.Z - coreRadius;
        float maxZ = origin.Z + coreRadius;

        if (horizSpeed > 1e-4f)
        {
            var dirXZ = horizVel / horizSpeed;
            float tipX = origin.X + dirXZ.X * horizLookAhead;
            float tipZ = origin.Z + dirXZ.Z * horizLookAhead;
            minX = MathF.Min(minX, tipX - coreRadius);
            maxX = MathF.Max(maxX, tipX + coreRadius);
            minZ = MathF.Min(minZ, tipZ - coreRadius);
            maxZ = MathF.Max(maxZ, tipZ + coreRadius);
        }

        float vertMargin = MathF.Max(height * 2f, safeMargin);
        float vertReachUp = MathF.Max(0f, vy) * loadEma + height + vertMargin;
        float vertReachDown = MathF.Max(0f, -vy) * loadEma + height + vertMargin;
        float minY = MathF.Min(origin.Y - coreRadius, origin.Y - vertReachDown);
        float maxY = MathF.Max(origin.Y + coreRadius, origin.Y + vertReachUp);

        return new WalkCollisionEnvelope(
            origin,
            vel,
            coreRadius,
            loadEma,
            new Vector3(minX, minY, minZ),
            new Vector3(maxX, maxY, maxZ),
            isActive);
    }

    public float ComputeRecommendedBubbleRadius(
        float baseBubbleRadius = Scene3DColliderIndex.DefaultVisualMeshBubbleRadius,
        float safetyMargin = DefaultEnvelopeSafetyMargin)
    {
        var env = ComputeCollisionEnvelope(isActive: true, baseFloorRadius: DefaultEnvelopeBaseFloorRadius, safetyMargin: safetyMargin);
        float horizSpeed = new Vector2(env.Velocity.X, env.Velocity.Z).Length();
        float horizLookAhead = horizSpeed * env.LookAheadSeconds + MathF.Max(0f, safetyMargin);
        float safeBase = float.IsFinite(baseBubbleRadius) && baseBubbleRadius >= 4f
            ? baseBubbleRadius
            : Scene3DColliderIndex.DefaultVisualMeshBubbleRadius;
        return MathF.Max(safeBase, env.CoreRadius + horizLookAhead);
    }

    /// <summary>
    /// Re-verifies ground support and gently resolves any overlap after an atomic collider/bubble swap
    /// without kicking the avatar backward into solid geometry.
    /// </summary>
    public void ReconcileAfterColliderSwap(Scene3DColliderIndex? index, ColliderQueryFilter filter)
    {
        if (index == null || !index.HasAnyColliders)
        {
            IsGrounded = false;
            LastGroundColliderIndex = -1;
            _needsPhysicsSettle = true;
            InvalidateCameraPoseCache();
            return;
        }

        float radius = _config.SafeRadius();
        float height = _config.SafeHeight();
        float stepOffset = _config.SafeStepOffset();
        var preSwapFeet = FeetPosition;
        var prevVel = Velocity;
        var prevHorizDir = new Vector3(prevVel.X, 0f, prevVel.Z);
        float prevHorizLenSq = prevHorizDir.LengthSquared();

        _insidePhysicsStep = true;
        try
        {
            DepenetrateAtCurrentPosition(index, filter, out bool foundGround, out var groundN, out int groundIdx, out var groundShape);

            var delta = FeetPosition - preSwapFeet;
            float maxSafeHoriz = MathF.Max(radius * 1.15f, 0.45f);
            float maxSafeVert = MathF.Max(height * 1.25f, radius * 4.0f);
            if (!float.IsFinite(FeetPosition.X) || !float.IsFinite(FeetPosition.Y) || !float.IsFinite(FeetPosition.Z)
                || (delta.X * delta.X + delta.Z * delta.Z) > maxSafeHoriz * maxSafeHoriz
                || MathF.Abs(delta.Y) > maxSafeVert)
            {
                FeetPosition = preSwapFeet;
                foundGround = false;
            }
            else if (prevHorizLenSq > 0.04f)
            {
                // Avoid kicking the avatar sharply backward along its current motion vector on pop-in overlap.
                var horizDelta = new Vector3(delta.X, 0f, delta.Z);
                var unitDir = prevHorizDir / MathF.Sqrt(prevHorizLenSq);
                float backProj = Vector3.Dot(horizDelta, unitDir);
                if (backProj < -radius * 0.5f && delta.Y <= stepOffset + 0.05f)
                {
                    FeetPosition = new Vector3(
                        preSwapFeet.X + (horizDelta.X - unitDir.X * backProj),
                        FeetPosition.Y,
                        preSwapFeet.Z + (horizDelta.Z - unitDir.Z * backProj));
                }
            }

            float liftedY = FeetPosition.Y - preSwapFeet.Y;
            if (liftedY > 0.01f && liftedY <= stepOffset)
            {
                _smoothedStepOffsetY = Math.Clamp(_smoothedStepOffsetY + liftedY, 0f, stepOffset);
            }

            if (foundGround || CheckGroundSupport(index, filter, out groundN, out groundIdx, out groundShape))
            {
                IsGrounded = true;
                GroundNormal = groundN;
                LastGroundColliderIndex = groundIdx;
                LastGroundShapeType = groundShape;
                _coyoteTimer = _config.CoyoteTimeSeconds;
                if (Velocity.Y < 0f)
                {
                    Velocity = new Vector3(Velocity.X, 0f, Velocity.Z);
                }
            }
            else
            {
                IsGrounded = false;
                LastGroundColliderIndex = -1;
            }
        }
        finally
        {
            _insidePhysicsStep = false;
        }

        _needsPhysicsSettle = true;
        UpdateGroundHeightProbe(index, filter);
        InvalidateCameraPoseCache();
    }

    /// <summary>
    /// Clears transient movement intent, sprint/jump flags, residual turn rate, and sub-threshold velocity
    /// when input is released and physics is at rest so the animator immediately receives a clean Idle snapshot.
    /// </summary>
    public void ClearIdleMotionInput()
    {
        HasMoveIntent = false;
        IsSprinting = false;
        JustJumped = false;
        JustLanded = false;
        _desiredHorizVelXZ = Vector3.Zero;
        _smoothedTurnRateRadPerSec = 0f;
        if (IsGrounded && !IsOnTooSteepSlope && Velocity.LengthSquared() <= 1e-4f)
        {
            Velocity = Vector3.Zero;
        }
    }

    /// <summary>
    /// Forces the controller to re-verify live walkable ground support on the next tick
    /// (called whenever scene colliders, layers, visibility, triggers, or visual-mesh collision change).
    /// </summary>
    public void InvalidateGroundSupport()
    {
        IsGrounded = false;
        LastGroundColliderIndex = -1;
        _needsPhysicsSettle = true;
        InvalidateCameraPoseCache();
    }

    /// <summary>
    /// Zero-allocation verification of real walkable ground support directly beneath the capsule footprint.
    /// Rejects empty air, sharp side-edge grazes where the avatar is hanging over empty space, and slopes steeper than <see cref="WalkAvatarConfig.SlopeLimitDegrees"/>.
    /// </summary>
    public bool CheckGroundSupport(
        Scene3DColliderIndex? index,
        ColliderQueryFilter filter,
        out Vector3 supportNormal,
        out int supportColliderIndex,
        out Scene3DColliderShapeType supportShape)
    {
        supportNormal = Vector3.UnitY;
        supportColliderIndex = -1;
        supportShape = default;

        if (index == null || !index.HasAnyColliders)
        {
            return false;
        }

        float radius = _config.SafeRadius();
        float cosSlopeLimit = _config.SafeCosSlopeLimit();
        float probeStartY = FeetPosition.Y + radius;
        // On steep-but-walkable slopes (up to SlopeLimitDegrees, e.g. 54°), the vertical distance from the
        // bottom hemisphere center to the tangent slope plane is radius / cos(theta), which exceeds radius.
        float centerMaxRayDist = radius / MathF.Max(cosSlopeLimit, 0.35f) + 0.08f;
        float ringMaxRayDist = radius + 0.08f;

        // 1. Center footprint ray: strongest indicator of true support underneath the capsule.
        var centerOrigin = new Vector3(FeetPosition.X, probeStartY, FeetPosition.Z);
        if (index.Raycast(centerOrigin, -Vector3.UnitY, centerMaxRayDist, out var centerHit, filter) && centerHit.Distance > 0.002f)
        {
            if (centerHit.Normal.Y >= cosSlopeLimit)
            {
                float tangentFeetY = centerHit.Point.Y + radius * (1f / MathF.Max(centerHit.Normal.Y, 0.35f) - 1f);
                float gap = FeetPosition.Y - tangentFeetY;
                if (gap >= -0.10f && gap <= 0.06f)
                {
                    supportNormal = centerHit.Normal;
                    supportColliderIndex = centerHit.ColliderIndex;
                    supportShape = centerHit.ShapeType;
                    return true;
                }
            }
            else if (centerHit.Normal.Y > 0.05f)
            {
                // Directly over a steep non-walkable slope: never treat as stable ground.
                return false;
            }
        }

        // 2. Four inner-footprint ring probes (0.50 * radius) handle legitimately standing near a step/platform edge
        //    while strictly rejecting hanging over empty air or grazing a vertical lip.
        float rOff = radius * 0.50f;
        bool foundAny = false;
        float bestNy = -1f;
        for (int p = 0; p < 4; p++)
        {
            float ox = p == 0 ? rOff : (p == 1 ? -rOff : 0f);
            float oz = p == 2 ? rOff : (p == 3 ? -rOff : 0f);
            var probeOrigin = new Vector3(FeetPosition.X + ox, probeStartY, FeetPosition.Z + oz);
            if (index.Raycast(probeOrigin, -Vector3.UnitY, ringMaxRayDist, out var hit, filter)
                && hit.Distance > 0.002f
                && hit.Normal.Y >= cosSlopeLimit)
            {
                float drop = FeetPosition.Y - hit.Point.Y;
                if (drop >= -0.06f && drop <= 0.06f && (!foundAny || hit.Normal.Y > bestNy))
                {
                    foundAny = true;
                    bestNy = hit.Normal.Y;
                    supportNormal = hit.Normal;
                    supportColliderIndex = hit.ColliderIndex;
                    supportShape = hit.ShapeType;
                }
            }
        }

        return foundAny;
    }

    /// <summary>
    /// Matches <see cref="FreeFlyCameraState.Forward"/> exactly (right-handed OpenGL convention).
    /// </summary>
    public Vector3 CameraForward
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            float cosPitch = MathF.Cos(PitchRadians);
            return Vector3.Normalize(new Vector3(
                MathF.Sin(YawRadians) * cosPitch,
                MathF.Sin(PitchRadians),
                MathF.Cos(YawRadians) * cosPitch));
        }
    }

    /// <summary>
    /// Horizontal forward direction in XZ matching <see cref="YawRadians"/>.
    /// </summary>
    public Vector3 HorizontalForward
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new(MathF.Sin(YawRadians), 0f, MathF.Cos(YawRadians));
    }

    /// <summary>
    /// Horizontal right direction matching <see cref="FreeFlyCameraState.Right"/>: Cross(Forward, UnitY).
    /// </summary>
    public Vector3 HorizontalRight
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => new(-MathF.Cos(YawRadians), 0f, MathF.Sin(YawRadians));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void GetCapsuleSegment(Vector3 feetPos, out Vector3 p0, out Vector3 p1, out float radius)
    {
        radius = _config.SafeRadius();
        float height = _config.SafeHeight();
        p0 = new Vector3(feetPos.X, feetPos.Y + radius, feetPos.Z);
        p1 = new Vector3(feetPos.X, feetPos.Y + height - radius, feetPos.Z);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void RotateLook(float deltaYawRadians, float deltaPitchRadians)
    {
        if (float.IsFinite(deltaYawRadians))
        {
            YawRadians += deltaYawRadians;
        }
        if (float.IsFinite(deltaPitchRadians))
        {
            float maxPitch = IsThirdPerson ? 1.38f : MaxPitchRadians;
            PitchRadians = Math.Clamp(PitchRadians + deltaPitchRadians, -maxPitch, maxPitch);
        }
        if (!IsThirdPerson)
        {
            AvatarHeadingYawRadians = YawRadians;
        }
    }

    public void AdjustThirdPersonDistance(float wheelDelta)
    {
        if (!float.IsFinite(wheelDelta) || MathF.Abs(wheelDelta) < 1e-5f) return;
        float factor = wheelDelta > 0f ? 0.88f : 1.14f;
        float minD = Math.Clamp(_config.ThirdPersonMinDistance, 0.4f, 6f);
        float maxD = Math.Clamp(_config.ThirdPersonMaxDistance, minD + 0.5f, 50f);
        _config.ThirdPersonDistance = Math.Clamp(_config.SafeThirdPersonDistance() * factor, minD, maxD);
        _lastTargetSpringArmDistance = _config.ThirdPersonDistance;
        if (_config.ThirdPersonDistance < _currentSpringArmDistance)
        {
            _currentSpringArmDistance = _config.ThirdPersonDistance;
        }
        InvalidateCameraPoseCache();
    }

    public void Teleport(Vector3 feetPosition, float? yawRadians = null, float? pitchRadians = null)
    {
        FeetPosition = feetPosition;
        Velocity = Vector3.Zero;
        _desiredHorizVelXZ = Vector3.Zero;
        _steepSlideVelXZ = Vector3.Zero;
        _lastSteepSlopeNormal = Vector3.UnitY;
        IsGrounded = false;
        IsSteppingUp = false;
        IsOnTooSteepSlope = false;
        JustJumped = false;
        JustLanded = false;
        IsSprinting = false;
        HasMoveIntent = false;
        GroundNormal = Vector3.UnitY;
        LastGroundColliderIndex = -1;
        _coyoteTimer = 0f;
        _jumpBufferTimer = 0f;
        _smoothedStepOffsetY = 0f;
        _smoothedTurnRateRadPerSec = 0f;
        _cameraPivotYInitialized = false;
        HeightAboveGround = 0f;
        HasGroundBeneath = false;
        ShadowGroundPoint = feetPosition;
        ShadowGroundNormal = Vector3.UnitY;
        _needsPhysicsSettle = true;
        if (yawRadians.HasValue && float.IsFinite(yawRadians.Value))
        {
            YawRadians = yawRadians.Value;
            AvatarHeadingYawRadians = yawRadians.Value;
        }
        if (pitchRadians.HasValue && float.IsFinite(pitchRadians.Value))
        {
            PitchRadians = Math.Clamp(pitchRadians.Value, -MaxPitchRadians, MaxPitchRadians);
        }
        _currentSpringArmDistance = _config.SafeThirdPersonDistance();
        _lastTargetSpringArmDistance = _currentSpringArmDistance;
        _springArmInitialized = true;
        InvalidateCameraPoseCache();
    }

    /// <summary>
    /// Computes a safe, collision-free avatar feet position for teleporting to a scene object's world AABB:
    /// lands cleanly on top of walkable floors/platforms/bridges, or stands safely beside tall solid obstacles
    /// at <c>targetRadius + capsuleRadius + 0.5m</c> facing the target (zero heap allocations).
    /// </summary>
    public Vector3 ComputeSafeTeleportFeetPosition(
        Vector3 targetMin,
        Vector3 targetMax,
        Vector3 currentFeet,
        Scene3DColliderIndex? index,
        ColliderQueryFilter filter)
        => ComputeSafeTeleportFeetPosition(targetMin, targetMax, currentFeet, index, filter, out _);

    public Vector3 ComputeSafeTeleportFeetPosition(
        Vector3 targetMin,
        Vector3 targetMax,
        Vector3 currentFeet,
        Scene3DColliderIndex? index,
        ColliderQueryFilter filter,
        out float suggestedFacingYawRadians)
    {
        suggestedFacingYawRadians = YawRadians;

        if (!float.IsFinite(targetMin.X) || !float.IsFinite(targetMin.Y) || !float.IsFinite(targetMin.Z)
            || !float.IsFinite(targetMax.X) || !float.IsFinite(targetMax.Y) || !float.IsFinite(targetMax.Z))
        {
            return currentFeet;
        }

        var min = Vector3.Min(targetMin, targetMax);
        var max = Vector3.Max(targetMin, targetMax);
        var center = (min + max) * 0.5f;
        var extents = (max - min) * 0.5f;
        float sizeY = max.Y - min.Y;
        float horizSpanMin = MathF.Min(max.X - min.X, max.Z - min.Z);
        float horizRadius = MathF.Sqrt(extents.X * extents.X + extents.Z * extents.Z);

        float capsuleR = _config.SafeRadius();
        float capsuleH = _config.SafeHeight();
        float cosSlopeLimit = _config.SafeCosSlopeLimit();

        // Approach direction from target center back toward the avatar's current XZ position.
        var toCurrentXZ = new Vector3(currentFeet.X - center.X, 0f, currentFeet.Z - center.Z);
        float toCurrLenSq = toCurrentXZ.LengthSquared();
        Vector3 approachDirXZ;
        if (toCurrLenSq > 1e-4f)
        {
            approachDirXZ = toCurrentXZ / MathF.Sqrt(toCurrLenSq);
        }
        else
        {
            var back = -HorizontalForward;
            approachDirXZ = back.LengthSquared() > 1e-4f ? Vector3.Normalize(back) : -Vector3.UnitZ;
        }

        bool hasColliders = index != null && index.HasAnyColliders;
        bool preferTopLanding = horizSpanMin >= capsuleR * 2.2f
            && (sizeY <= 1.6f || sizeY <= horizSpanMin * 0.75f);

        // 1. Walkable floor / platform / bridge: probe downward above targetMax.Y to land cleanly on top.
        if (preferTopLanding)
        {
            float probeHead = MathF.Max(capsuleH, 1.5f);
            float probeTopY = max.Y + probeHead;
            float probeDist = sizeY + probeHead + 6.0f;

            if (!hasColliders)
            {
                return new Vector3(center.X, max.Y + 0.02f, center.Z);
            }

            float stepX = MathF.Min(extents.X * 0.5f, 2.0f);
            float stepZ = MathF.Min(extents.Z * 0.5f, 2.0f);
            for (int p = 0; p < 5; p++)
            {
                float ox = p switch { 1 => stepX, 2 => -stepX, _ => 0f };
                float oz = p switch { 3 => stepZ, 4 => -stepZ, _ => 0f };
                float px = center.X + ox;
                float pz = center.Z + oz;

                if (index!.Raycast(new Vector3(px, probeTopY, pz), -Vector3.UnitY, probeDist, out var hit, filter)
                    && hit.Normal.Y >= cosSlopeLimit
                    && hit.Point.Y >= min.Y - 0.5f
                    && hit.Point.Y <= max.Y + 0.75f)
                {
                    var cand = new Vector3(px, hit.Point.Y + 0.02f, pz);
                    if (IsTeleportCapsuleClear(cand, index, cosSlopeLimit, filter))
                    {
                        return cand;
                    }
                }
            }
        }

        // 2. Tall solid prop / wall / pillar / tree (or obstructed top): find clear exterior footing facing target.
        bool isElongatedWall = MathF.Max(extents.X, extents.Z) > MathF.Max(0.25f, MathF.Min(extents.X, extents.Z) * 3.0f);
        ReadOnlySpan<float> angleOffsetsRad =
        [
            0f,
            0.7853982f,
            -0.7853982f,
            1.5707964f,
            -1.5707964f,
            2.3561945f,
            -2.3561945f,
            3.1415927f
        ];

        float lowProbeStartY = min.Y + MathF.Max(capsuleH, 1.5f) + 0.5f;
        float lowProbeDist = MathF.Max(capsuleH, 1.5f) + 8.5f;
        float highProbeStartY = max.Y + MathF.Max(capsuleH, 1.5f);
        float highProbeDist = sizeY + MathF.Max(capsuleH, 1.5f) + 8.5f;
        int probePassCount = (hasColliders && highProbeStartY > lowProbeStartY + 0.25f) ? 2 : 1;

        // Sweep base-level footing across all 8 angles first so adjacent tall walls/props are sidestepped
        // onto open floor rather than climbing on top of a neighboring obstacle.
        for (int ring = 0; ring < 2; ring++)
        {
            float extraRingPad = ring == 0 ? 0f : (capsuleR * 2.5f + 0.75f);
            for (int probePass = 0; probePass < probePassCount; probePass++)
            {
                float probeStartY = probePass == 0 ? lowProbeStartY : highProbeStartY;
                float probeDist = probePass == 0 ? lowProbeDist : highProbeDist;

                for (int a = 0; a < angleOffsetsRad.Length; a++)
                {
                    float angle = angleOffsetsRad[a];
                    float c = MathF.Cos(angle);
                    float s = MathF.Sin(angle);
                    var dir = new Vector3(
                        approachDirXZ.X * c - approachDirXZ.Z * s,
                        0f,
                        approachDirXZ.X * s + approachDirXZ.Z * c);

                    float targetRadius = isElongatedWall
                        ? (MathF.Abs(dir.X) * extents.X + MathF.Abs(dir.Z) * extents.Z)
                        : horizRadius;
                    float standoff = targetRadius + capsuleR + 0.5f + extraRingPad;
                    float cx = center.X + dir.X * standoff;
                    float cz = center.Z + dir.Z * standoff;

                    if (!hasColliders)
                    {
                        suggestedFacingYawRadians = MathF.Atan2(center.X - cx, center.Z - cz);
                        return new Vector3(cx, min.Y + 0.02f, cz);
                    }

                    if (TryFindClearTeleportFootingAtXZ(cx, cz, probeStartY, probeDist, index!, cosSlopeLimit, filter, out var cand))
                    {
                        suggestedFacingYawRadians = MathF.Atan2(center.X - cand.X, center.Z - cand.Z);
                        return cand;
                    }
                }
            }
        }

        // 3. Last-resort fallback (e.g., floating prop in void): exterior approach point beside target bounds.
        float fallbackRadius = isElongatedWall
            ? (MathF.Abs(approachDirXZ.X) * extents.X + MathF.Abs(approachDirXZ.Z) * extents.Z)
            : horizRadius;
        float fallbackStandoff = fallbackRadius + capsuleR + 0.5f;
        var fallbackFeet = new Vector3(
            center.X + approachDirXZ.X * fallbackStandoff,
            min.Y + 0.02f,
            center.Z + approachDirXZ.Z * fallbackStandoff);
        suggestedFacingYawRadians = MathF.Atan2(center.X - fallbackFeet.X, center.Z - fallbackFeet.Z);
        return fallbackFeet;
    }

    private bool TryFindClearTeleportFootingAtXZ(
        float x,
        float z,
        float probeStartY,
        float probeDist,
        Scene3DColliderIndex index,
        float cosSlopeLimit,
        ColliderQueryFilter filter,
        out Vector3 clearFeet)
    {
        clearFeet = default;
        if (!index.Raycast(new Vector3(x, probeStartY, z), -Vector3.UnitY, probeDist, out var hit, filter)
            || hit.Distance <= 0.01f
            || hit.Normal.Y < cosSlopeLimit)
        {
            return false;
        }

        var cand = new Vector3(x, hit.Point.Y + 0.02f, z);
        if (!IsTeleportCapsuleClear(cand, index, cosSlopeLimit, filter))
        {
            return false;
        }

        clearFeet = cand;
        return true;
    }

    private bool IsTeleportCapsuleClear(
        Vector3 candidateFeet,
        Scene3DColliderIndex index,
        float cosSlopeLimit,
        ColliderQueryFilter filter)
    {
        GetCapsuleSegment(candidateFeet, out var p0, out var p1, out float capR);
        float capsuleH = _config.SafeHeight();
        Span<ColliderContact> contacts = stackalloc ColliderContact[ContactBufferCapacity];
        int count = index.ComputeCapsuleContacts(p0, p1, capR * 0.96f, contacts, filter);
        for (int i = 0; i < count; i++)
        {
            ref readonly var ct = ref contacts[i];
            if (ct.PenetrationDepth <= 0.03f || IsEngulfingInteriorContact(in ct, capR, capsuleH))
            {
                continue;
            }

            if (ct.Normal.Y >= cosSlopeLimit && ct.PenetrationDepth <= 0.05f)
            {
                continue;
            }

            return false;
        }
        return true;
    }

    /// <summary>
    /// Enters Walk Mode cleanly from <see cref="FreeFlyCameraState"/> without jolting the camera:
    /// - 1st-person: places avatar feet so eye matches <paramref name="freeCamera"/>.Position identically.
    /// - 3rd-person: places avatar in front of <paramref name="freeCamera"/> along its look ray (clamped by geometry)
    ///   so the 3rd-person camera starts right at <paramref name="freeCamera"/>.Position looking at the avatar.
    /// </summary>
    public void SyncFromFreeCamera(
        FreeFlyCameraState freeCamera,
        Scene3DColliderIndex? index,
        ColliderQueryFilter filter,
        bool snapToGroundIfWithinProbe = false)
    {
        ArgumentNullException.ThrowIfNull(freeCamera);

        YawRadians = freeCamera.YawRadians;
        float maxPitch = IsThirdPerson ? 1.38f : MaxPitchRadians;
        PitchRadians = Math.Clamp(freeCamera.PitchRadians, -maxPitch, maxPitch);
        AvatarHeadingYawRadians = YawRadians;

        float eyeHeight = _config.SafeEyeHeight();
        float radius = _config.SafeRadius();
        float height = _config.SafeHeight();
        Vector3 feet;

        if (!IsThirdPerson)
        {
            feet = freeCamera.Position - new Vector3(0f, eyeHeight, 0f);
        }
        else
        {
            float desiredDist = _config.SafeThirdPersonDistance();
            var fwd = CameraForward;
            float spawnDist = desiredDist;

            if (index != null && index.HasAnyColliders
                && index.Raycast(freeCamera.Position, fwd, desiredDist + radius, out var hit, filter)
                && hit.Distance > 1e-3f)
            {
                spawnDist = MathF.Max(0.4f, hit.Distance - radius - 0.10f);
            }

            float pivotOffsetY = MathF.Min(_config.ThirdPersonHeightOffset, height * 0.88f);
            var pivot = freeCamera.Position + fwd * spawnDist;
            feet = new Vector3(pivot.X, pivot.Y - pivotOffsetY, pivot.Z);
            _currentSpringArmDistance = spawnDist;
            _lastTargetSpringArmDistance = spawnDist;
            _springArmInitialized = true;
        }

        if (snapToGroundIfWithinProbe && index != null && index.HasAnyColliders)
        {
            var probeOrigin = new Vector3(feet.X, feet.Y + height * 0.6f, feet.Z);
            if (index.Raycast(probeOrigin, -Vector3.UnitY, height * 0.6f + 6.0f, out var groundHit, filter)
                && groundHit.Normal.Y >= _config.SafeCosSlopeLimit())
            {
                feet.Y = groundHit.Point.Y;
            }
        }

        FeetPosition = feet;
        Velocity = Vector3.Zero;
        _desiredHorizVelXZ = Vector3.Zero;
        _steepSlideVelXZ = Vector3.Zero;
        _lastSteepSlopeNormal = Vector3.UnitY;
        IsGrounded = false;
        IsSteppingUp = false;
        IsOnTooSteepSlope = false;
        JustJumped = false;
        JustLanded = false;
        IsSprinting = false;
        HasMoveIntent = false;
        GroundNormal = Vector3.UnitY;
        LastGroundColliderIndex = -1;
        _coyoteTimer = 0f;
        _jumpBufferTimer = 0f;
        _smoothedStepOffsetY = 0f;
        _smoothedTurnRateRadPerSec = 0f;
        _cameraPivotYInitialized = false;
        _needsPhysicsSettle = true;

        if (index != null && index.HasAnyColliders)
        {
            var preDepenetrateFeet = FeetPosition;
            DepenetrateAtCurrentPosition(index, filter, out _, out _, out _, out _);
            float maxSpawnShift = MathF.Max(height * 1.5f, 2.5f);
            if (!float.IsFinite(FeetPosition.X) || !float.IsFinite(FeetPosition.Y) || !float.IsFinite(FeetPosition.Z)
                || Vector3.DistanceSquared(FeetPosition, preDepenetrateFeet) > maxSpawnShift * maxSpawnShift)
            {
                FeetPosition = preDepenetrateFeet;
            }
            if (CheckGroundSupport(index, filter, out var supportN, out int supportIdx, out var supportShape))
            {
                IsGrounded = true;
                GroundNormal = supportN;
                LastGroundColliderIndex = supportIdx;
                LastGroundShapeType = supportShape;
                _coyoteTimer = _config.CoyoteTimeSeconds;
            }
        }

        UpdateGroundHeightProbe(index, filter);
        InvalidateCameraPoseCache();
    }

    /// <summary>
    /// Exits Walk Mode back to <see cref="FreeFlyCameraState"/> preserving EXACT camera eye position, yaw, and pitch.
    /// </summary>
    public void SyncToFreeCamera(
        FreeFlyCameraState freeCamera,
        Scene3DColliderIndex? index,
        ColliderQueryFilter filter)
    {
        ArgumentNullException.ThrowIfNull(freeCamera);
        ComputeCameraPose(index, filter, out var eye, out _, out _);
        freeCamera.Position = eye;
        freeCamera.YawRadians = YawRadians;
        freeCamera.PitchRadians = PitchRadians;
    }

    /// <summary>
    /// Zero-allocation camera pose calculation for 1st-person and 3rd-person spring-arm camera.
    /// In 3rd-person, performs multi-ray wall collision pullback against <paramref name="index"/>
    /// so the camera never clips behind walls or terrain.
    /// </summary>
    public void ComputeCameraPose(
        Scene3DColliderIndex? index,
        ColliderQueryFilter filter,
        out Vector3 eyePosition,
        out Vector3 lookTarget,
        out Vector3 forward)
    {
        int bubbleVersion = index?.VisualMeshBubbleVersion ?? 0;
        bool hasColliders = index is { HasAnyColliders: true };
        float desiredDist = _config.SafeThirdPersonDistance();
        if (_cameraPoseCacheValid
            && _cachedCameraPoseVersion == _cameraPoseStateVersion
            && ReferenceEquals(_cachedCameraPoseIndex, index)
            && _cachedCameraPoseBubbleVersion == bubbleVersion
            && _cachedCameraPoseHasColliders == hasColliders
            && _cachedCameraPoseIsThirdPerson == _isThirdPerson
            && _cachedCameraPoseThirdPersonDist == desiredDist
            && _cachedCameraPoseThirdPersonHeightOffset == _config.ThirdPersonHeightOffset
            && _cachedCameraPoseThirdPersonCameraRadius == _config.ThirdPersonCameraRadius
            && _cachedCameraPoseHeight == _config.Height
            && _cachedCameraPoseEyeHeightRatio == _config.EyeHeightRatio
            && FiltersEqual(_cachedCameraPoseFilter, filter))
        {
            _cameraPoseCacheHits++;
            eyePosition = _cachedCameraPoseEye;
            lookTarget = _cachedCameraPoseTarget;
            forward = _cachedCameraPoseForward;
            return;
        }

        _cameraPoseCacheMisses++;
        forward = CameraForward;
        float visualFeetY = FeetPosition.Y - _smoothedStepOffsetY;

        if (!_isThirdPerson)
        {
            float eyeH = _config.SafeEyeHeight();
            eyePosition = new Vector3(_feetPosition.X, visualFeetY + eyeH, _feetPosition.Z);
            lookTarget = eyePosition + forward;
        }
        else
        {
            if (!_cameraPivotYInitialized)
            {
                _smoothedCameraPivotY = ComputeRawThirdPersonPivotY();
                _cameraPivotYInitialized = true;
            }

            var pivot = new Vector3(_feetPosition.X, _smoothedCameraPivotY, _feetPosition.Z);
            float actualDist = EvaluateSpringArmCollisionDistance(pivot, -forward, desiredDist, index, filter);
            _lastTargetSpringArmDistance = actualDist;

            if (!_springArmInitialized)
            {
                _currentSpringArmDistance = actualDist;
                _springArmInitialized = true;
            }
            else if (actualDist < _currentSpringArmDistance)
            {
                // Immediate pull-in on obstruction (never clip behind walls even for a single frame!);
                // recovery back out toward desiredDist is smoothed exponentially inside Step().
                _currentSpringArmDistance = actualDist;
            }

            eyePosition = pivot - forward * _currentSpringArmDistance;
            lookTarget = pivot;
        }

        _cachedCameraPoseVersion = _cameraPoseStateVersion;
        _cachedCameraPoseIndex = index;
        _cachedCameraPoseBubbleVersion = bubbleVersion;
        _cachedCameraPoseHasColliders = hasColliders;
        _cachedCameraPoseFilter = filter;
        _cachedCameraPoseIsThirdPerson = _isThirdPerson;
        _cachedCameraPoseThirdPersonDist = desiredDist;
        _cachedCameraPoseThirdPersonHeightOffset = _config.ThirdPersonHeightOffset;
        _cachedCameraPoseThirdPersonCameraRadius = _config.ThirdPersonCameraRadius;
        _cachedCameraPoseHeight = _config.Height;
        _cachedCameraPoseEyeHeightRatio = _config.EyeHeightRatio;
        _cachedCameraPoseEye = eyePosition;
        _cachedCameraPoseTarget = lookTarget;
        _cachedCameraPoseForward = forward;
        _cameraPoseCacheValid = true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool FiltersEqual(in ColliderQueryFilter a, in ColliderQueryFilter b) =>
        a.LayerMask == b.LayerMask
        && a.IncludeTriggers == b.IncludeTriggers
        && a.IncludeInactive == b.IncludeInactive
        && a.IncludeVisualFallback == b.IncludeVisualFallback
        && a.OnlyVisualFallback == b.OnlyVisualFallback
        && a.RejectAllLayers == b.RejectAllLayers;

    /// <summary>
    /// Converts orbit-camera parameters (target, yaw, pitch, distance) into exact matching
    /// <see cref="FreeFlyCameraState"/> eye position, yaw, and pitch so entering Walk Mode
    /// from Orbit Camera never teleports or loses view alignment.
    /// </summary>
    public static void SyncFreeCameraFromOrbit(
        FreeFlyCameraState freeCamera,
        Vector3 orbitTarget,
        float orbitYaw,
        float orbitPitch,
        float orbitDistance)
    {
        ArgumentNullException.ThrowIfNull(freeCamera);
        float safeDist = float.IsFinite(orbitDistance) && orbitDistance > 1e-4f ? orbitDistance : 1f;
        float cosP = MathF.Cos(orbitPitch);
        var offsetFromTarget = new Vector3(
            MathF.Sin(orbitYaw) * cosP * safeDist,
            MathF.Sin(orbitPitch) * safeDist,
            MathF.Cos(orbitYaw) * cosP * safeDist);
        var eye = orbitTarget + offsetFromTarget;
        var forward = Vector3.Normalize(-offsetFromTarget);
        freeCamera.Position = eye;
        freeCamera.YawRadians = MathF.Atan2(forward.X, forward.Z);
        freeCamera.PitchRadians = Math.Clamp(
            MathF.Asin(Math.Clamp(forward.Y, -1f, 1f)),
            -FreeFlyCameraState.MaxPitchRadians,
            FreeFlyCameraState.MaxPitchRadians);
    }

    /// <summary>
    /// Converts a <see cref="FreeFlyCameraState"/> eye pose into exact matching orbit-camera parameters
    /// (target, yaw, pitch, distance) so exiting Walk Mode back to Orbit Camera preserves the exact
    /// camera eye position and look direction without snapping back to the pre-walk orbit pose.
    /// </summary>
    public static void SyncOrbitFromFreeCamera(
        FreeFlyCameraState freeCamera,
        float desiredDistance,
        out Vector3 orbitTarget,
        out float orbitYaw,
        out float orbitPitch,
        out float orbitDistance)
    {
        ArgumentNullException.ThrowIfNull(freeCamera);
        var forward = freeCamera.Forward;
        orbitDistance = float.IsFinite(desiredDistance) && desiredDistance > 0.1f ? desiredDistance : 3.5f;
        orbitYaw = MathF.Atan2(-forward.X, -forward.Z);
        orbitPitch = Math.Clamp(-freeCamera.PitchRadians, -1.52f, 1.52f);
        float cosP = MathF.Cos(orbitPitch);
        var offsetDir = new Vector3(
            MathF.Sin(orbitYaw) * cosP,
            MathF.Sin(orbitPitch),
            MathF.Cos(orbitYaw) * cosP);
        // Place target so reconstructed orbit eye (orbitTarget + offsetDir * orbitDistance) == freeCamera.Position identically.
        orbitTarget = freeCamera.Position - offsetDir * orbitDistance;
    }

    public Matrix4x4 ComputeViewMatrix(Scene3DColliderIndex? index, ColliderQueryFilter filter)
    {
        ComputeCameraPose(index, filter, out var eye, out var target, out _);
        return Matrix4x4.CreateLookAt(eye, target, Vector3.UnitY);
    }

    public Matrix4x4 ComputeAvatarWorldMatrix()
    {
        float visualFeetY = FeetPosition.Y - _smoothedStepOffsetY;
        return _avatarVisual.ComputeWorldMatrix(new Vector3(FeetPosition.X, visualFeetY, FeetPosition.Z), AvatarHeadingYawRadians);
    }

    /// <summary>
    /// Advances the avatar capsule physics by <paramref name="dtSeconds"/> with zero heap allocations.
    /// </summary>
    public void Step(
        Scene3DColliderIndex? index,
        in WalkInputState input,
        float dtSeconds,
        ColliderQueryFilter filter)
        => Step(index, in input, dtSeconds, filter, WalkResidencyConstraint.Unrestricted);

    /// <summary>
    /// Advances the avatar capsule physics by <paramref name="dtSeconds"/> honoring residency gravity gating
    /// and resident-cell horizontal boundary clamping with zero heap allocations.
    /// </summary>
    public void Step(
        Scene3DColliderIndex? index,
        in WalkInputState input,
        float dtSeconds,
        ColliderQueryFilter filter,
        in WalkResidencyConstraint residency)
    {
        RotateLook(input.DeltaYawRadians, input.DeltaPitchRadians);

        if (!float.IsFinite(dtSeconds) || dtSeconds <= 0f)
        {
            return;
        }

        InvalidateCameraPoseCache();
        IsGravityGated = residency.GateGravity;
        IsClampedByResidentBoundary = false;

        float dt = Math.Clamp(dtSeconds, 1e-5f, 0.05f);
        float radius = _config.SafeRadius();
        float height = _config.SafeHeight();
        float stepOffset = _config.SafeStepOffset();
        float cosSlopeLimit = _config.SafeCosSlopeLimit();
        float walkSpeed = _config.SafeWalkSpeed();
        float sprintMult = float.IsFinite(_config.SprintMultiplier) ? Math.Clamp(_config.SprintMultiplier, 1f, 20f) : 2.0f;
        float speedMult = input.SprintHeld
            ? sprintMult
            : (input.SlowHeld ? Math.Clamp(_config.SlowMultiplier, 0.1f, 1f) : 1f);
        float moveSpeed = walkSpeed * speedMult;

        if (input.JumpPressed && !residency.GateGravity)
        {
            _jumpBufferTimer = MathF.Max(0f, _config.JumpBufferSeconds);
        }
        else
        {
            _jumpBufferTimer = MathF.Max(0f, _jumpBufferTimer - dt);
        }

        // Compute horizontal movement intent in world XZ
        var fwdXZ = HorizontalForward;
        var rightXZ = HorizontalRight;
        var wishDir = fwdXZ * input.MoveForward + rightXZ * input.MoveRight;
        wishDir.Y = 0f;
        float wishLenSq = wishDir.LengthSquared();
        Vector3 wishVelXZ = Vector3.Zero;
        if (wishLenSq > 1e-6f)
        {
            float wishLen = MathF.Sqrt(wishLenSq);
            float scale = wishLen > 1f ? (1f / wishLen) : 1f;
            wishVelXZ = wishDir * (scale * moveSpeed);

            // Frame-rate-independent smooth angular heading damping in 3rd-person
            if (IsThirdPerson)
            {
                float targetHeading = MathF.Atan2(wishVelXZ.X, wishVelXZ.Z);
                float deltaAngle = WrapAngleRadians(targetHeading - AvatarHeadingYawRadians);
                float dampingT = 1f - MathF.Exp(-dt * 17.5f);
                float stepAngle = deltaAngle * dampingT;
                AvatarHeadingYawRadians = WrapAngleRadians(AvatarHeadingYawRadians + stepAngle);
                float rawTurnRate = stepAngle / dt;
                float turnSmoothT = 1f - MathF.Exp(-dt * 10.0f);
                _smoothedTurnRateRadPerSec += (rawTurnRate - _smoothedTurnRateRadPerSec) * turnSmoothT;
            }
            else
            {
                AvatarHeadingYawRadians = YawRadians;
                _smoothedTurnRateRadPerSec = 0f;
            }
        }
        else if (!IsThirdPerson)
        {
            AvatarHeadingYawRadians = YawRadians;
            _smoothedTurnRateRadPerSec = 0f;
        }
        else if (MathF.Abs(_smoothedTurnRateRadPerSec) > 1e-4f)
        {
            _smoothedTurnRateRadPerSec *= MathF.Exp(-dt * 12.0f);
            if (MathF.Abs(_smoothedTurnRateRadPerSec) < 1e-3f)
            {
                _smoothedTurnRateRadPerSec = 0f;
            }
        }

        // Decay visual step smoothing quickly for buttery stair transitions
        if (MathF.Abs(_smoothedStepOffsetY) > 1e-4f)
        {
            float decay = MathF.Exp(-dt * 24f);
            _smoothedStepOffsetY *= decay;
            if (MathF.Abs(_smoothedStepOffsetY) < 1e-4f) _smoothedStepOffsetY = 0f;
        }

        // Smooth horizontal acceleration / deceleration, pivot turn braking, slope traction & air control.
        // While directional input is held, ramp _desiredHorizVelXZ cleanly so sliding along angled/curved walls
        // retains full tangential speed; when reversing or sharply pivoting on ground, apply elevated turn
        // friction (Unreal CMC / Source braking feel) so reversals are immediate with zero ice-skating.
        bool wasGroundedBeforeStep = IsGrounded;
        JustJumped = false;
        JustLanded = false;
        IsSprinting = input.SprintHeld && wishLenSq > 1e-6f;
        HasMoveIntent = wishLenSq > 1e-6f;

        var curHoriz = new Vector3(Velocity.X, 0f, Velocity.Z);
        Vector3 smoothHorizVel;
        if (wishLenSq > 1e-6f)
        {
            float rate = (IsGrounded && !IsOnTooSteepSlope)
                ? _config.SafeGroundAcceleration()
                : _config.SafeAirAcceleration();

            if (IsGrounded && !IsOnTooSteepSlope)
            {
                // Pivot/turn friction boost when redirecting or reversing velocity sharply
                float prevSpeedSq = _desiredHorizVelXZ.LengthSquared();
                if (prevSpeedSq > 0.04f)
                {
                    float alignment = Vector3.Dot(_desiredHorizVelXZ / MathF.Sqrt(prevSpeedSq), wishVelXZ / MathF.Max(1e-4f, wishVelXZ.Length()));
                    if (alignment < 0.35f)
                    {
                        float turnFactor = Math.Clamp((0.35f - alignment) / 1.35f, 0f, 1f);
                        rate *= 1f + (_config.SafeTurnFrictionMultiplier() - 1f) * turnFactor;
                    }
                }

                // Subtle physical uphill traction scaling on steeper walkable slopes (zero downhill slip when idle)
                if (GroundNormal.Y < 0.995f && GroundNormal.Y >= cosSlopeLimit)
                {
                    float uphillDot = -(GroundNormal.X * wishVelXZ.X + GroundNormal.Z * wishVelXZ.Z);
                    if (uphillDot > 0f)
                    {
                        float slopeT = Math.Clamp((1f - GroundNormal.Y) / MathF.Max(0.05f, 1f - cosSlopeLimit), 0f, 1f);
                        float traction = 1f - (1f - _config.SafeSlopeUphillTractionMin()) * slopeT * slopeT;
                        wishVelXZ *= traction;
                    }
                }
            }

            smoothHorizVel = MoveTowardsXZ(_desiredHorizVelXZ, wishVelXZ, rate * dt);
            _desiredHorizVelXZ = smoothHorizVel;
        }
        else
        {
            float rate = (IsGrounded && !IsOnTooSteepSlope)
                ? _config.SafeGroundDeceleration()
                : _config.SafeAirDrag();
            smoothHorizVel = MoveTowardsXZ(curHoriz, Vector3.Zero, rate * dt);
            if (smoothHorizVel.LengthSquared() < 1e-4f)
            {
                smoothHorizVel = Vector3.Zero;
            }
            _desiredHorizVelXZ = smoothHorizVel;
        }

        if (residency.HoldHorizontalMovement)
        {
            smoothHorizVel = Vector3.Zero;
            _desiredHorizVelXZ = Vector3.Zero;
        }

        // Fast no-collider fallback: gate gravity safely when residency is pending/failed,
        // otherwise use pure ballistic movement for empty scenes.
        if (index == null || !index.HasAnyColliders)
        {
            if (residency.GateGravity)
            {
                float heldVy = 0f;
                Vector3 nextHoriz = residency.HoldHorizontalMovement ? Vector3.Zero : smoothHorizVel;
                var candidateFeet = _feetPosition + new Vector3(nextHoriz.X * dt, 0f, nextHoriz.Z * dt);
                if (residency.ClampToResidentBounds)
                {
                    candidateFeet = ClampFeetToResidentBounds(_feetPosition, candidateFeet, in residency, ref nextHoriz, out bool clamped);
                    if (clamped)
                    {
                        _desiredHorizVelXZ = new Vector3(
                            nextHoriz.X == 0f ? 0f : _desiredHorizVelXZ.X,
                            0f,
                            nextHoriz.Z == 0f ? 0f : _desiredHorizVelXZ.Z);
                    }
                    IsClampedByResidentBoundary = clamped;
                }
                _feetPosition = candidateFeet;
                Velocity = new Vector3(nextHoriz.X, heldVy, nextHoriz.Z);
                IsSteppingUp = false;
                IsOnTooSteepSlope = false;
                _steepSlideVelXZ = Vector3.Zero;
                _needsPhysicsSettle = true;
                UpdateGroundHeightProbe(null, filter);
                UpdateThirdPersonCameraPivotSmoothing(dt);
                UpdateSpringArmSmoothing(null, filter, dt, height);
                return;
            }

            if (_jumpBufferTimer > 0f)
            {
                Velocity = new Vector3(smoothHorizVel.X, _config.JumpSpeed, smoothHorizVel.Z);
                _jumpBufferTimer = 0f;
                JustJumped = true;
            }
            else
            {
                float gravMult = (!input.JumpHeld && Velocity.Y > _config.JumpSpeed * 0.45f)
                    ? _config.SafeJumpReleaseGravityMultiplier()
                    : 1f;
                Velocity = new Vector3(smoothHorizVel.X, MathF.Max(Velocity.Y + _config.Gravity * gravMult * dt, -50f), smoothHorizVel.Z);
            }
            _feetPosition += Velocity * dt;
            IsGrounded = false;
            IsSteppingUp = false;
            IsOnTooSteepSlope = false;
            _steepSlideVelXZ = Vector3.Zero;
            _needsPhysicsSettle = false;
            UpdateGroundHeightProbe(null, filter);
            UpdateThirdPersonCameraPivotSmoothing(dt);
            UpdateSpringArmSmoothing(null, filter, dt, height);
            return;
        }

        // Velocity-adaptive substepping derived directly from displacement / (radius * 0.5)
        // in double precision so extreme finite configs cannot overflow to 1 substep or freeze the thread.
        float maxSubDt = float.IsFinite(_config.MaxSubstepDt) && _config.MaxSubstepDt > 1e-4f
            ? _config.MaxSubstepDt
            : (1f / 120f);
        double maxStepDisp = Math.Max(0.05d, radius * 0.5d);
        double peakHorizSpeed = Math.Max(
            float.IsFinite(smoothHorizVel.X) && float.IsFinite(smoothHorizVel.Z) ? (double)smoothHorizVel.Length() : 0d,
            float.IsFinite(_steepSlideVelXZ.X) && float.IsFinite(_steepSlideVelXZ.Z) ? (double)_steepSlideVelXZ.Length() : 0d);
        double safeAbsVy = float.IsFinite(Velocity.Y) ? Math.Abs((double)Velocity.Y) : 0d;
        double safeAbsG = float.IsFinite(_config.Gravity) ? Math.Min(Math.Abs((double)_config.Gravity), 200d) : 18d;
        double peakVertSpeed = residency.GateGravity
            ? Math.Max(0d, float.IsFinite(Velocity.Y) ? Velocity.Y : 0d)
            : safeAbsVy + safeAbsG * dt;
        double maxDisplacement = Math.Sqrt(peakHorizSpeed * peakHorizSpeed + peakVertSpeed * peakVertSpeed) * dt;
        double stepsByTimeD = Math.Ceiling(dt / (double)maxSubDt);
        double stepsBySpeedD = double.IsFinite(maxDisplacement) && maxDisplacement > 1e-4d
            ? Math.Ceiling(maxDisplacement / maxStepDisp)
            : 1d;
        double rawSubsteps = Math.Max(1d, Math.Max(double.IsFinite(stepsByTimeD) ? stepsByTimeD : 1d, stepsBySpeedD));
        const double maxSafeSubstepsPerFrame = 1024d;
        int substeps = rawSubsteps > maxSafeSubstepsPerFrame ? (int)maxSafeSubstepsPerFrame : (int)rawSubsteps;
        float subDt = dt / substeps;

        IsSteppingUp = false;
        Vector3 frameMoveDispXZ = Vector3.Zero;

        _insidePhysicsStep = true;
        try
        {
            for (int s = 0; s < substeps; s++)
            {
                StepSingleSubstep(index, smoothHorizVel, input.JumpHeld, subDt, radius, height, stepOffset, cosSlopeLimit, filter, in residency, ref frameMoveDispXZ);
            }
        }
        finally
        {
            _insidePhysicsStep = false;
        }

        JustLanded = !wasGroundedBeforeStep && IsGrounded;
        Vector3 achievedHoriz = frameMoveDispXZ / dt;
        float maxAllowedHorizSpeed = IsOnTooSteepSlope
            ? smoothHorizVel.Length() + _steepSlideVelXZ.Length()
            : smoothHorizVel.Length();
        float achievedHorizLenSq = achievedHoriz.LengthSquared();
        if (achievedHorizLenSq > maxAllowedHorizSpeed * maxAllowedHorizSpeed)
        {
            achievedHoriz *= maxAllowedHorizSpeed > 1e-6f ? (maxAllowedHorizSpeed / MathF.Sqrt(achievedHorizLenSq)) : 0f;
        }
        if (wishLenSq <= 1e-6f && !IsOnTooSteepSlope && achievedHoriz.LengthSquared() < 1e-4f)
        {
            achievedHoriz = Vector3.Zero;
        }
        float finalVy = (IsGrounded && !IsOnTooSteepSlope && MathF.Abs(Velocity.Y) < 1e-3f) ? 0f : Velocity.Y;
        Velocity = new Vector3(achievedHoriz.X, finalVy, achievedHoriz.Z);
        _needsPhysicsSettle = false;

        UpdateGroundHeightProbe(index, filter);
        UpdateThirdPersonCameraPivotSmoothing(dt);
        // Update spring-arm distance cleanly after physics pose settles
        UpdateSpringArmSmoothing(index, filter, dt, height);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float ComputeRawThirdPersonPivotY()
    {
        float height = _config.SafeHeight();
        float pivotOffsetY = MathF.Min(_config.ThirdPersonHeightOffset, height * 0.88f);
        return (_feetPosition.Y - _smoothedStepOffsetY) + pivotOffsetY;
    }

    private void UpdateThirdPersonCameraPivotSmoothing(float dt)
    {
        if (!IsThirdPerson)
        {
            return;
        }

        float targetPivotY = ComputeRawThirdPersonPivotY();
        if (!_cameraPivotYInitialized)
        {
            _smoothedCameraPivotY = targetPivotY;
            _cameraPivotYInitialized = true;
            return;
        }

        float rate = IsGrounded ? 13.0f : 24.0f;
        float t = 1f - MathF.Exp(-dt * rate);
        _smoothedCameraPivotY += (targetPivotY - _smoothedCameraPivotY) * t;
        float lag = targetPivotY - _smoothedCameraPivotY;
        if (MathF.Abs(lag) > 0.45f)
        {
            _smoothedCameraPivotY = targetPivotY - MathF.Sign(lag) * 0.45f;
        }
        else if (MathF.Abs(lag) < 1e-4f)
        {
            _smoothedCameraPivotY = targetPivotY;
        }
    }

    private void UpdateGroundHeightProbe(Scene3DColliderIndex? index, ColliderQueryFilter filter)
    {
        if (IsGrounded)
        {
            HeightAboveGround = 0f;
            HasGroundBeneath = true;
            ShadowGroundPoint = new Vector3(_feetPosition.X, _feetPosition.Y - _smoothedStepOffsetY, _feetPosition.Z);
            ShadowGroundNormal = GroundNormal.LengthSquared() > 1e-6f
                ? Vector3.Normalize(GroundNormal)
                : Vector3.UnitY;
            return;
        }

        const float maxProbeHeight = 30.0f;
        if (index != null && index.HasAnyColliders)
        {
            var probeOrigin = new Vector3(_feetPosition.X, _feetPosition.Y + 0.12f, _feetPosition.Z);
            if (index.Raycast(probeOrigin, -Vector3.UnitY, maxProbeHeight + 0.12f, out var hit, filter)
                && hit.Normal.Y > 0.20f)
            {
                HeightAboveGround = MathF.Max(0f, _feetPosition.Y - hit.Point.Y);
                HasGroundBeneath = true;
                ShadowGroundPoint = hit.Point;
                ShadowGroundNormal = hit.Normal.LengthSquared() > 1e-6f
                    ? Vector3.Normalize(hit.Normal)
                    : Vector3.UnitY;
                return;
            }
        }

        HeightAboveGround = maxProbeHeight;
        HasGroundBeneath = false;
        ShadowGroundPoint = _feetPosition;
        ShadowGroundNormal = Vector3.UnitY;
    }

    public WalkContactShadowParams ComputeContactShadow(
        Vector3 lightDirectionToSun,
        in WalkFootIkTelemetry ikTelemetry = default,
        Vector3? leftFootWorldPosition = null,
        Vector3? rightFootWorldPosition = null,
        bool includeFootContacts = false)
    {
        return WalkContactShadowParams.Compute(
            hasGroundBeneath: HasGroundBeneath,
            groundPoint: ShadowGroundPoint,
            groundNormal: ShadowGroundNormal,
            heightAboveGround: HeightAboveGround,
            capsuleRadius: _config.SafeRadius(),
            facingYawRadians: AvatarHeadingYawRadians,
            lightDirectionToSun: lightDirectionToSun,
            ikTelemetry: in ikTelemetry,
            leftFootWorldPosition: leftFootWorldPosition,
            rightFootWorldPosition: rightFootWorldPosition,
            includeFootContacts: includeFootContacts);
    }

    private void UpdateSpringArmSmoothing(
        Scene3DColliderIndex? index,
        ColliderQueryFilter filter,
        float dt,
        float height)
    {
        if (!IsThirdPerson)
        {
            return;
        }

        if (!_cameraPivotYInitialized)
        {
            _smoothedCameraPivotY = ComputeRawThirdPersonPivotY();
            _cameraPivotYInitialized = true;
        }
        var pivot = new Vector3(_feetPosition.X, _smoothedCameraPivotY, _feetPosition.Z);
        var forward = CameraForward;
        float desiredDist = _config.SafeThirdPersonDistance();
        float targetArm = EvaluateSpringArmCollisionDistance(pivot, -forward, desiredDist, index, filter);
        _lastTargetSpringArmDistance = targetArm;
        if (!_springArmInitialized || targetArm < _currentSpringArmDistance)
        {
            _currentSpringArmDistance = targetArm;
            _springArmInitialized = true;
        }
        else
        {
            float t = 1f - MathF.Exp(-dt * 12f);
            _currentSpringArmDistance += (targetArm - _currentSpringArmDistance) * t;
            if (MathF.Abs(targetArm - _currentSpringArmDistance) < 1e-4f)
            {
                _currentSpringArmDistance = targetArm;
            }
        }

        // Populate the camera pose cache so the immediately following ComputeCameraPose() reuses these raycasts.
        _cameraPoseCacheMisses++;
        _cachedCameraPoseVersion = _cameraPoseStateVersion;
        _cachedCameraPoseIndex = index;
        _cachedCameraPoseBubbleVersion = index?.VisualMeshBubbleVersion ?? 0;
        _cachedCameraPoseHasColliders = index is { HasAnyColliders: true };
        _cachedCameraPoseFilter = filter;
        _cachedCameraPoseIsThirdPerson = true;
        _cachedCameraPoseThirdPersonDist = desiredDist;
        _cachedCameraPoseThirdPersonHeightOffset = _config.ThirdPersonHeightOffset;
        _cachedCameraPoseThirdPersonCameraRadius = _config.ThirdPersonCameraRadius;
        _cachedCameraPoseHeight = _config.Height;
        _cachedCameraPoseEyeHeightRatio = _config.EyeHeightRatio;
        _cachedCameraPoseEye = pivot - forward * _currentSpringArmDistance;
        _cachedCameraPoseTarget = pivot;
        _cachedCameraPoseForward = forward;
        _cameraPoseCacheValid = true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector3 ClampFeetToResidentBounds(
        Vector3 previousFeet,
        Vector3 candidateFeet,
        in WalkResidencyConstraint residency,
        ref Vector3 velocityXZ,
        out bool clamped)
    {
        clamped = false;
        float margin = float.IsFinite(residency.BoundaryMargin) && residency.BoundaryMargin >= 0f
            ? residency.BoundaryMargin
            : 0f;
        float minX = residency.ResidentBoundsMin.X + margin;
        float maxX = residency.ResidentBoundsMax.X - margin;
        float minZ = residency.ResidentBoundsMin.Z + margin;
        float maxZ = residency.ResidentBoundsMax.Z - margin;
        if (!float.IsFinite(minX) || !float.IsFinite(maxX) || !float.IsFinite(minZ) || !float.IsFinite(maxZ))
        {
            return candidateFeet;
        }

        float x = candidateFeet.X;
        float z = candidateFeet.Z;

        if (minX > maxX)
        {
            if (x != previousFeet.X)
            {
                x = previousFeet.X;
                velocityXZ.X = 0f;
                clamped = true;
            }
        }
        else if (previousFeet.X < minX)
        {
            // Already outside on -X: allow moving back toward the resident bounds, block moving further out.
            if (x < previousFeet.X)
            {
                x = previousFeet.X;
                if (velocityXZ.X < 0f) velocityXZ.X = 0f;
                clamped = true;
            }
        }
        else if (previousFeet.X > maxX)
        {
            // Already outside on +X: allow moving back toward the resident bounds, block moving further out.
            if (x > previousFeet.X)
            {
                x = previousFeet.X;
                if (velocityXZ.X > 0f) velocityXZ.X = 0f;
                clamped = true;
            }
        }
        else if (x < minX)
        {
            x = minX;
            if (velocityXZ.X < 0f) velocityXZ.X = 0f;
            clamped = true;
        }
        else if (x > maxX)
        {
            x = maxX;
            if (velocityXZ.X > 0f) velocityXZ.X = 0f;
            clamped = true;
        }

        if (minZ > maxZ)
        {
            if (z != previousFeet.Z)
            {
                z = previousFeet.Z;
                velocityXZ.Z = 0f;
                clamped = true;
            }
        }
        else if (previousFeet.Z < minZ)
        {
            // Already outside on -Z: allow moving back toward the resident bounds, block moving further out.
            if (z < previousFeet.Z)
            {
                z = previousFeet.Z;
                if (velocityXZ.Z < 0f) velocityXZ.Z = 0f;
                clamped = true;
            }
        }
        else if (previousFeet.Z > maxZ)
        {
            // Already outside on +Z: allow moving back toward the resident bounds, block moving further out.
            if (z > previousFeet.Z)
            {
                z = previousFeet.Z;
                if (velocityXZ.Z > 0f) velocityXZ.Z = 0f;
                clamped = true;
            }
        }
        else if (z < minZ)
        {
            z = minZ;
            if (velocityXZ.Z < 0f) velocityXZ.Z = 0f;
            clamped = true;
        }
        else if (z > maxZ)
        {
            z = maxZ;
            if (velocityXZ.Z > 0f) velocityXZ.Z = 0f;
            clamped = true;
        }

        return new Vector3(x, candidateFeet.Y, z);
    }

    private void StepSingleSubstep(
        Scene3DColliderIndex index,
        Vector3 wishVelXZ,
        bool jumpHeld,
        float subDt,
        float radius,
        float height,
        float stepOffset,
        float cosSlopeLimit,
        ColliderQueryFilter filter,
        in WalkResidencyConstraint residency,
        ref Vector3 frameMoveDispXZ)
    {
        bool wasGrounded = IsGrounded;
        bool wasOnTooSteepSlope = IsOnTooSteepSlope;
        bool justJumped = false;
        IsOnTooSteepSlope = false;

        // Initial depenetration if starting overlapping any collider
        DepenetrateAtCurrentPosition(index, filter, out bool initGround, out var initGroundN, out int initGroundIdx, out var initGroundShape);
        if (initGround)
        {
            wasGrounded = true;
            IsGrounded = true;
            GroundNormal = initGroundN;
            LastGroundColliderIndex = initGroundIdx;
            LastGroundShapeType = initGroundShape;
            _coyoteTimer = _config.CoyoteTimeSeconds;
        }

        // Jump check (grounded OR within coyote time) when residency allows gravity
        if (!residency.GateGravity && _jumpBufferTimer > 0f && (wasGrounded || _coyoteTimer > 0f))
        {
            Velocity = new Vector3(Velocity.X, _config.JumpSpeed, Velocity.Z);
            IsGrounded = false;
            wasGrounded = false;
            wasOnTooSteepSlope = false;
            _steepSlideVelXZ = Vector3.Zero;
            _coyoteTimer = 0f;
            _jumpBufferTimer = 0f;
            justJumped = true;
            JustJumped = true;
        }

        // 3. Horizontal movement + iterative wall-slide + curved slope projection + smooth stair step-up
        bool steppedUpThisSubstep = false;
        Vector3 effectiveHorizVel = wishVelXZ;
        if (wasOnTooSteepSlope && !justJumped)
        {
            // Prevent walking uphill into a steep cliff while preserving full lateral strafe & downhill control.
            var downhillXZ = new Vector3(_lastSteepSlopeNormal.X, 0f, _lastSteepSlopeNormal.Z);
            float dLenSq = downhillXZ.LengthSquared();
            if (dLenSq > 1e-6f)
            {
                downhillXZ /= MathF.Sqrt(dLenSq);
                float intoSlope = Vector3.Dot(effectiveHorizVel, downhillXZ);
                if (intoSlope < 0f)
                {
                    effectiveHorizVel -= downhillXZ * intoSlope;
                }
            }
            effectiveHorizVel += _steepSlideVelXZ;
        }
        else if (!wasGrounded && _steepSlideVelXZ.LengthSquared() > 1e-6f)
        {
            effectiveHorizVel += _steepSlideVelXZ;
        }

        Vector3 horizMove = effectiveHorizVel * subDt;
        float desiredHorizLenSq = horizMove.LengthSquared();
        if (desiredHorizLenSq > 1e-10f)
        {
            Vector3 posBeforeHoriz = FeetPosition;

            // Project horizontal movement onto walkable slope when grounded so ascending slopes up to SlopeLimit stays full speed
            Vector3 initialMove = horizMove;
            if (wasGrounded && !wasOnTooSteepSlope && GroundNormal.Y >= cosSlopeLimit && GroundNormal.Y < 0.9995f)
            {
                float slopeY = -(GroundNormal.X * horizMove.X + GroundNormal.Z * horizMove.Z) / GroundNormal.Y;
                if (slopeY > 0f)
                {
                    float sinLimit = MathF.Sqrt(MathF.Max(0f, 1f - cosSlopeLimit * cosSlopeLimit));
                    float maxTan = (sinLimit / MathF.Max(cosSlopeLimit, 0.20f)) + 0.10f;
                    initialMove.Y = MathF.Min(slopeY, horizMove.Length() * maxTan);
                }
            }

            bool hitWall = MoveAndSlideHorizontal(index, initialMove, radius, stepOffset, cosSlopeLimit, filter);
            Vector3 posAfterSlide = FeetPosition;

            // Attempt smooth stair/ramp-lip step-up when grounded/coyote, blocked by a steppable face, and not jumping
            if (hitWall && (wasGrounded || _coyoteTimer > 0f) && !wasOnTooSteepSlope && !justJumped && stepOffset > 0.01f)
            {
                float slideDx = posAfterSlide.X - posBeforeHoriz.X;
                float slideDz = posAfterSlide.Z - posBeforeHoriz.Z;
                float slideDistSq = slideDx * slideDx + slideDz * slideDz;

                if (slideDistSq < desiredHorizLenSq * 0.85f)
                {
                    if (TryStepUpStair(index, posBeforeHoriz, horizMove, radius, height, stepOffset, cosSlopeLimit, slideDistSq, filter, out var steppedPos, out var steppedGroundN, out int steppedColliderIdx, out var steppedShape))
                    {
                        float stepDeltaY = steppedPos.Y - posBeforeHoriz.Y;
                        FeetPosition = steppedPos;
                        IsGrounded = true;
                        wasGrounded = true;
                        steppedUpThisSubstep = true;
                        GroundNormal = steppedGroundN;
                        LastGroundColliderIndex = steppedColliderIdx;
                        LastGroundShapeType = steppedShape;
                        IsSteppingUp = true;
                        _steepSlideVelXZ = Vector3.Zero;
                        if (stepDeltaY > 0.01f)
                        {
                            _smoothedStepOffsetY = Math.Clamp(_smoothedStepOffsetY + stepDeltaY, 0f, stepOffset);
                        }
                    }
                    else
                    {
                        FeetPosition = posAfterSlide;
                    }
                }
            }

            if (residency.ClampToResidentBounds)
            {
                var velCopy = effectiveHorizVel;
                var clampedFeet = ClampFeetToResidentBounds(posBeforeHoriz, FeetPosition, in residency, ref velCopy, out bool clamped);
                if (clamped)
                {
                    FeetPosition = clampedFeet;
                    effectiveHorizVel = velCopy;
                    _desiredHorizVelXZ = new Vector3(
                        velCopy.X == 0f ? 0f : _desiredHorizVelXZ.X,
                        0f,
                        velCopy.Z == 0f ? 0f : _desiredHorizVelXZ.Z);
                    IsClampedByResidentBoundary = true;
                }
            }

            // Accumulate ONLY actual commanded/slide displacement so overlap depenetration never creates reverse or exploding velocity.
            var subMoveXZ = new Vector3(FeetPosition.X - posBeforeHoriz.X, 0f, FeetPosition.Z - posBeforeHoriz.Z);
            float effLenSq = effectiveHorizVel.LengthSquared();
            if (effLenSq > 1e-8f)
            {
                float effLen = MathF.Sqrt(effLenSq);
                var effDir = effectiveHorizVel / effLen;
                float along = Vector3.Dot(subMoveXZ, effDir);
                if (along < 0f)
                {
                    subMoveXZ -= effDir * along;
                }
                float maxSubMove = effLen * subDt;
                float subMoveLenSq = subMoveXZ.LengthSquared();
                if (subMoveLenSq > maxSubMove * maxSubMove)
                {
                    subMoveXZ *= maxSubMove / MathF.Sqrt(subMoveLenSq);
                }
                frameMoveDispXZ += subMoveXZ;
            }
        }

        // Vertical integration (gated safely when collision residency is unready)
        if (steppedUpThisSubstep)
        {
            Velocity = new Vector3(Velocity.X, 0f, Velocity.Z);
            _coyoteTimer = _config.CoyoteTimeSeconds;
            return;
        }

        if (residency.GateGravity)
        {
            Velocity = new Vector3(Velocity.X, 0f, Velocity.Z);
            return;
        }

        float gravMult = (!jumpHeld && Velocity.Y > _config.JumpSpeed * 0.45f)
            ? _config.SafeJumpReleaseGravityMultiplier()
            : 1f;
        float nextVy = MathF.Max(Velocity.Y + _config.Gravity * gravMult * subDt, -50f);
        if (wasGrounded && !wasOnTooSteepSlope && !justJumped && nextVy < 0f)
        {
            // Small downward settle velocity keeps capsule flush with ground without accumulating huge negative speed
            nextVy = MathF.Max(nextVy, -2.0f);
        }

        FeetPosition = new Vector3(FeetPosition.X, FeetPosition.Y + nextVy * subDt, FeetPosition.Z);

        bool landedNow = false;
        Vector3 landedNormal = Vector3.UnitY;
        int landedIdx = -1;
        Scene3DColliderShapeType landedShape = default;
        bool hitCeiling = false;
        bool hitSteepSlope = false;
        Vector3 steepSlopeNormal = Vector3.UnitY;

        float capsuleHeight = _config.SafeHeight();
        Vector3 posBeforeVert = FeetPosition;
        float maxVertDepenShift = MathF.Max(capsuleHeight * 1.25f, radius * 4.0f);
        float maxVertHorizShift = MathF.Max(radius * 0.65f, 0.25f);
        Span<ColliderContact> contacts = stackalloc ColliderContact[ContactBufferCapacity];
        for (int iter = 0; iter < MaxDepenetrationIterations; iter++)
        {
            GetCapsuleSegment(FeetPosition, out var p0, out var p1, out float capR);
            int count = index.ComputeCapsuleContacts(p0, p1, capR, contacts, filter);
            if (count == 0) break;

            bool movedAny = false;
            Vector3 totalDisp = Vector3.Zero;
            for (int c = 0; c < count; c++)
            {
                ref readonly var ct = ref contacts[c];
                if (ct.PenetrationDepth <= 1e-5f || IsEngulfingInteriorContact(in ct, capR, capsuleHeight)) continue;

                float alreadyResolved = MathF.Max(0f, Vector3.Dot(totalDisp, ct.Normal));
                float remainingDepth = ct.PenetrationDepth - alreadyResolved;

                // Resolve penetration: for walkable floor contacts, lift purely vertically (d / N.Y) so gravity settle
                // never introduces spurious horizontal downhill drift (true static slope friction / floor_stop_on_slope).
                // For steep slopes, walls, and ceilings, separate along the contact normal so steep cliffs slide naturally.
                if (remainingDepth > 1e-5f)
                {
                    if (ct.Normal.Y >= cosSlopeLimit && nextVy <= 0.1f && !hitCeiling)
                    {
                        float verticalLift = remainingDepth / MathF.Max(ct.Normal.Y, 0.35f);
                        var push = new Vector3(0f, verticalLift, 0f);
                        FeetPosition += push;
                        totalDisp += push;
                    }
                    else
                    {
                        var push = ct.Normal * remainingDepth;
                        FeetPosition += push;
                        totalDisp += push;
                    }
                    movedAny = true;
                }

                if (ct.Normal.Y >= cosSlopeLimit)
                {
                    if (!landedNow || ct.Normal.Y > landedNormal.Y)
                    {
                        landedNow = true;
                        landedNormal = ct.Normal;
                        landedIdx = ct.ColliderIndex;
                        landedShape = ct.ShapeType;
                    }
                }
                else if (ct.Normal.Y > 0.08f)
                {
                    // Distinguish actually standing on a walkable step/ledge top from grazing a vertical edge over air
                    if (nextVy <= 0.1f && IsWalkableLedgeCorner(index, ct.Point, ct.Normal, FeetPosition.Y, capR, stepOffset, cosSlopeLimit, filter))
                    {
                        if (!landedNow)
                        {
                            landedNow = true;
                            landedNormal = Vector3.UnitY;
                            landedIdx = ct.ColliderIndex;
                            landedShape = ct.ShapeType;
                        }
                    }
                    else if (ct.Normal.Y >= 0.22f
                        && ct.SurfaceNormal.Y >= 0.15f
                        && ct.SurfaceNormal.Y < cosSlopeLimit
                        && ct.Point.Y <= FeetPosition.Y + capR * 1.15f)
                    {
                        hitSteepSlope = true;
                        steepSlopeNormal = ct.Normal;
                    }
                }
                else if (ct.Normal.Y < -0.35f)
                {
                    hitCeiling = true;
                }
            }

            if (!float.IsFinite(FeetPosition.X) || !float.IsFinite(FeetPosition.Y) || !float.IsFinite(FeetPosition.Z))
            {
                FeetPosition = posBeforeVert;
                break;
            }
            float vertDx = FeetPosition.X - posBeforeVert.X;
            float vertDz = FeetPosition.Z - posBeforeVert.Z;
            if (vertDx * vertDx + vertDz * vertDz > maxVertHorizShift * maxVertHorizShift)
            {
                FeetPosition = new Vector3(posBeforeVert.X, FeetPosition.Y, posBeforeVert.Z);
            }
            if (MathF.Abs(FeetPosition.Y - posBeforeVert.Y) > maxVertDepenShift)
            {
                FeetPosition = posBeforeVert;
                break;
            }

            if (!movedAny) break;
        }

        if (landedNow)
        {
            IsGrounded = true;
            GroundNormal = landedNormal;
            LastGroundColliderIndex = landedIdx;
            LastGroundShapeType = landedShape;
            nextVy = MathF.Max(0f, nextVy);
            _coyoteTimer = _config.CoyoteTimeSeconds;
            _steepSlideVelXZ = Vector3.Zero;
        }
        else
        {
            IsGrounded = false;
            if (hitCeiling && nextVy > 0f)
            {
                nextVy = 0f;
            }
            if (hitSteepSlope)
            {
                IsOnTooSteepSlope = true;
                _lastSteepSlopeNormal = steepSlopeNormal;

                // True 3D tangential gravity acceleration down the steep slope without converting
                // a high vertical fall speed (-nextVy) into an instantaneous horizontal catapult kick.
                const float maxSteepSlideHorizSpeed = 7.5f;
                var g = new Vector3(0f, _config.Gravity, 0f);
                var gTangent = g - steepSlopeNormal * Vector3.Dot(g, steepSlopeNormal);

                var newSlideXZ = new Vector3(
                    _steepSlideVelXZ.X + gTangent.X * subDt,
                    0f,
                    _steepSlideVelXZ.Z + gTangent.Z * subDt);
                float slideXzLenSq = newSlideXZ.LengthSquared();
                if (slideXzLenSq > maxSteepSlideHorizSpeed * maxSteepSlideHorizSpeed)
                {
                    newSlideXZ *= maxSteepSlideHorizSpeed / MathF.Sqrt(slideXzLenSq);
                }
                _steepSlideVelXZ = newSlideXZ;

                // Replace full gravity vertical step with tangential slope gravity so steep cliffs
                // slide down smoothly without stalling to 0 or converting |nextVy| into horizontal knockback.
                float gravDiffY = gTangent.Y - _config.Gravity;
                nextVy = Math.Clamp(nextVy + gravDiffY * subDt, -35f, 0f);
            }
            else if (_steepSlideVelXZ.LengthSquared() > 1e-6f)
            {
                float decay = MathF.Exp(-14f * subDt);
                _steepSlideVelXZ *= decay;
                if (_steepSlideVelXZ.LengthSquared() < 1e-5f)
                {
                    _steepSlideVelXZ = Vector3.Zero;
                }
            }
        }

        // 5. Downhill ground stick: stay smoothly glued to walkable slopes / descending stairs
        if (wasGrounded && !IsGrounded && !IsOnTooSteepSlope && !justJumped && nextVy <= 0.05f)
        {
            float stickDist = stepOffset + MathF.Max(0.02f, _config.GroundStickDistance);
            if (TryStickToGroundBelow(index, radius, stickDist, cosSlopeLimit, filter, out float snappedFeetY, out var stickN, out int stickIdx, out var stickShape))
            {
                FeetPosition = new Vector3(FeetPosition.X, snappedFeetY, FeetPosition.Z);
                IsGrounded = true;
                GroundNormal = stickN;
                LastGroundColliderIndex = stickIdx;
                LastGroundShapeType = stickShape;
                nextVy = 0f;
                _coyoteTimer = _config.CoyoteTimeSeconds;
                _steepSlideVelXZ = Vector3.Zero;
            }
        }

        if (!IsGrounded)
        {
            _coyoteTimer = MathF.Max(0f, _coyoteTimer - subDt);
        }

        Velocity = new Vector3(Velocity.X, nextVy, Velocity.Z);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWalkableSlopeLiftContact(
        in ColliderContact ct,
        float feetY,
        float cosSlopeLimit)
    {
        if (ct.Normal.Y >= cosSlopeLimit)
        {
            return true;
        }
        // Near-foot flat-to-ramp or curved multi-triangle ramp/bevel seam: only lift directly when the contact
        // is genuinely near foot level (<= 0.11 m) with an upward component (>= 0.20), so elevated
        // horizontal mesh shelves (0.12..stepOffset) route through TryStepUpStair's headroom check.
        if (ct.SurfaceNormal.Y >= cosSlopeLimit
            && ct.Normal.Y >= 0.20f
            && ct.Point.Y <= feetY + 0.11f)
        {
            return true;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector3 MoveTowardsXZ(Vector3 current, Vector3 target, float maxDelta)
    {
        float dx = target.X - current.X;
        float dz = target.Z - current.Z;
        float distSq = dx * dx + dz * dz;
        if (distSq <= maxDelta * maxDelta || distSq < 1e-12f)
        {
            return new Vector3(target.X, 0f, target.Z);
        }
        float invDist = maxDelta / MathF.Sqrt(distSq);
        return new Vector3(current.X + dx * invDist, 0f, current.Z + dz * invDist);
    }

    /// <summary>
    /// Iterative horizontal move-and-slide up to <see cref="WalkAvatarConfig.MaxSlidePlanes"/> clip planes.
    /// Smoothly lifts along walkable curved multi-triangle slopes and slides cleanly around obtuse/faceted
    /// curved rock walls without collapsing multi-triangle seams to zero, while stopping cleanly in acute/90° corners.
    /// </summary>
    private bool MoveAndSlideHorizontal(
        Scene3DColliderIndex index,
        Vector3 moveVec,
        float radius,
        float stepOffset,
        float cosSlopeLimit,
        ColliderQueryFilter filter)
    {
        int maxPlanes = Math.Clamp(_config.MaxSlidePlanes, 1, 8);
        Span<Vector3> planes = stackalloc Vector3[8];
        Span<Vector3> blocking = stackalloc Vector3[8];
        Span<ColliderContact> contacts = stackalloc ColliderContact[ContactBufferCapacity];
        int planeCount = 0;

        float capsuleHeight = _config.SafeHeight();
        Vector3 remaining = moveVec;
        bool hitAnyWall = false;

        for (int bounce = 0; bounce < maxPlanes; bounce++)
        {
            if (remaining.LengthSquared() < 1e-10f) break;

            Vector3 posBeforeBounce = FeetPosition;
            float moveLen = remaining.Length();
            var moveDir = remaining / moveLen;
            bool hadWallThisBounce = false;
            bool hitCeilingThisBounce = false;

            // Swept capsule volume anti-tunnel guard across feet, knees, chest, head, and lateral rim offsets.
            float clampedMoveLen = moveLen;
            bool antiTunnelHit = false;
            Vector3 antiTunnelNormal = Vector3.Zero;
            var moveHoriz = new Vector3(moveDir.X, 0f, moveDir.Z);
            float moveHorizLenSq = moveHoriz.LengthSquared();
            var sideXZ = moveHorizLenSq > 1e-8f
                ? new Vector3(-moveHoriz.Z, 0f, moveHoriz.X) / MathF.Sqrt(moveHorizLenSq)
                : Vector3.UnitX;
            float sideOffset = radius * 0.55f;
            float sideFrontDepth = MathF.Sqrt(MathF.Max(0f, radius * radius - sideOffset * sideOffset));

            float feetProbeY = posBeforeBounce.Y + radius + 0.02f;
            float kneeProbeY = MathF.Max(feetProbeY + 0.03f, posBeforeBounce.Y + capsuleHeight * 0.35f);
            float chestProbeY = posBeforeBounce.Y + capsuleHeight * 0.62f;
            float headProbeY = MathF.Max(chestProbeY, posBeforeBounce.Y + capsuleHeight - radius * 0.6f);

            for (int probe = 0; probe < 6; probe++)
            {
                float probeY;
                float lat;
                float frontDepth;
                switch (probe)
                {
                    case 0: probeY = feetProbeY; lat = 0f; frontDepth = radius; break;
                    case 1: probeY = kneeProbeY; lat = 0f; frontDepth = radius; break;
                    case 2: probeY = chestProbeY; lat = 0f; frontDepth = radius; break;
                    case 3: probeY = headProbeY; lat = 0f; frontDepth = radius; break;
                    case 4: probeY = chestProbeY; lat = sideOffset; frontDepth = sideFrontDepth; break;
                    default: probeY = chestProbeY; lat = -sideOffset; frontDepth = sideFrontDepth; break;
                }

                var rayOrigin = new Vector3(
                    posBeforeBounce.X + sideXZ.X * lat,
                    probeY,
                    posBeforeBounce.Z + sideXZ.Z * lat);
                if (index.Raycast(rayOrigin, moveDir, clampedMoveLen, out var hit, filter)
                    && hit.Distance > 1e-4f
                    && hit.Distance <= clampedMoveLen
                    && hit.Normal.Y < cosSlopeLimit)
                {
                    var hitHorizN = new Vector3(hit.Normal.X, 0f, hit.Normal.Z);
                    float hitHLenSq = hitHorizN.LengthSquared();
                    if (hitHLenSq > 1e-6f)
                    {
                        float denom = -Vector3.Dot(moveDir, hit.Normal);
                        if (denom > 0.15f)
                        {
                            float tStop = Math.Clamp(hit.Distance - frontDepth / MathF.Max(denom, 0.25f), 0f, clampedMoveLen);
                            clampedMoveLen = tStop;
                            antiTunnelHit = true;
                            antiTunnelNormal = hitHorizN / MathF.Sqrt(hitHLenSq);
                        }
                    }
                }
            }

            if (antiTunnelHit)
            {
                FeetPosition = posBeforeBounce + moveDir * clampedMoveLen;
                hitAnyWall = true;
                hadWallThisBounce = true;
                bool duplicate = false;
                for (int p = 0; p < planeCount; p++)
                {
                    if (Vector3.Dot(planes[p], antiTunnelNormal) > 0.995f)
                    {
                        duplicate = true;
                        break;
                    }
                }
                if (!duplicate && planeCount < maxPlanes)
                {
                    planes[planeCount++] = antiTunnelNormal;
                }
            }
            else
            {
                FeetPosition += remaining;
            }

            // Resolve overlapping contacts at candidate position
            for (int iter = 0; iter < MaxDepenetrationIterations; iter++)
            {
                GetCapsuleSegment(FeetPosition, out var p0, out var p1, out float capR);
                int count = index.ComputeCapsuleContacts(p0, p1, capR, contacts, filter);
                if (count == 0) break;

                for (int c = 0; c < count; c++)
                {
                    if (contacts[c].PenetrationDepth > 1e-5f
                        && !IsEngulfingInteriorContact(in contacts[c], capR, capsuleHeight)
                        && contacts[c].Normal.Y < -0.35f)
                    {
                        hitCeilingThisBounce = true;
                        break;
                    }
                }

                bool pushed = false;
                Vector3 totalDisp = Vector3.Zero;
                for (int c = 0; c < count; c++)
                {
                    ref readonly var ct = ref contacts[c];
                    if (ct.PenetrationDepth <= 1e-5f || IsEngulfingInteriorContact(in ct, capR, capsuleHeight)) continue;

                    float alreadyResolved = MathF.Max(0f, Vector3.Dot(totalDisp, ct.Normal));
                    float remainingDepth = ct.PenetrationDepth - alreadyResolved;

                    if (!hitCeilingThisBounce && IsWalkableSlopeLiftContact(in ct, FeetPosition.Y, cosSlopeLimit))
                    {
                        if (remainingDepth <= 1e-5f) continue;

                        // Walkable slope (including flat-to-ramp & multi-triangle curved ramp seams):
                        // push vertically upward so horizontal travel stays smooth at full speed.
                        float effNy = MathF.Max(ct.Normal.Y, ct.SurfaceNormal.Y);
                        float lift = MathF.Min(remainingDepth / MathF.Max(effNy, 0.35f), remainingDepth * 2.5f);
                        var push = new Vector3(0f, lift, 0f);
                        FeetPosition += push;
                        totalDisp += push;
                        pushed = true;
                    }
                    else
                    {
                        // Non-walkable wall or steep cliff face: separate cleanly without ratcheting upward on steep cliffs.
                        var horizN = new Vector3(ct.Normal.X, 0f, ct.Normal.Z);
                        float hLenSq = horizN.LengthSquared();
                        if (hLenSq > 1e-6f)
                        {
                            float hLen = MathF.Sqrt(hLenSq);
                            var unitHorizN = horizN / hLen;

                            // Accumulate every distinct blocking horizontal plane
                            bool duplicate = false;
                            for (int p = 0; p < planeCount; p++)
                            {
                                if (Vector3.Dot(planes[p], unitHorizN) > 0.995f)
                                {
                                    duplicate = true;
                                    break;
                                }
                            }
                            if (!duplicate && planeCount < maxPlanes)
                            {
                                planes[planeCount++] = unitHorizN;
                            }

                            if (remainingDepth > 1e-5f)
                            {
                                Vector3 push;
                                if (ct.Normal.Y > 0.05f && hLen > 0.25f)
                                {
                                    // Steep non-walkable face: push horizontally out to surface so pushing forward cannot climb cliffs.
                                    float hPush = MathF.Min(remainingDepth / hLen, remainingDepth * 2.5f);
                                    push = unitHorizN * hPush;
                                }
                                else
                                {
                                    push = ct.Normal * remainingDepth;
                                }
                                FeetPosition += push;
                                totalDisp += push;
                                pushed = true;
                            }
                        }
                        else if (remainingDepth > 1e-5f)
                        {
                            var push = ct.Normal * remainingDepth;
                            FeetPosition += push;
                            totalDisp += push;
                            pushed = true;
                        }

                        hitAnyWall = true;
                        hadWallThisBounce = true;
                    }
                }

                if (!pushed) break;
            }

            // Safety guard: never allow degenerate/conflicting depenetration to throw the avatar far backward or out of the map.
            if (!float.IsFinite(FeetPosition.X) || !float.IsFinite(FeetPosition.Y) || !float.IsFinite(FeetPosition.Z))
            {
                FeetPosition = posBeforeBounce;
                hitAnyWall = true;
                hadWallThisBounce = true;
                break;
            }

            var bounceDispXZ = new Vector3(FeetPosition.X - posBeforeBounce.X, 0f, FeetPosition.Z - posBeforeBounce.Z);
            var moveDirXZ = new Vector3(remaining.X, 0f, remaining.Z);
            float moveLenXZ = moveDirXZ.Length();
            if (moveLenXZ > 1e-6f)
            {
                moveDirXZ /= moveLenXZ;
                const float maxAllowedBack = 0.025f;
                float maxAllowedTotal = moveLenXZ + MathF.Max(radius * 0.35f, 0.08f);
                if (Vector3.Dot(bounceDispXZ, moveDirXZ) < -maxAllowedBack
                    || bounceDispXZ.LengthSquared() > maxAllowedTotal * maxAllowedTotal)
                {
                    FeetPosition = posBeforeBounce;
                    hitAnyWall = true;
                    hadWallThisBounce = true;
                    if (planeCount == 0)
                    {
                        break;
                    }
                }
            }

            if (hitCeilingThisBounce)
            {
                // Safety guard: never allow slope lifting to wedge the capsule head into a low ceiling.
                GetCapsuleSegment(FeetPosition, out var cp0, out var cp1, out float cCapR);
                int cCount = index.ComputeCapsuleContacts(cp0, cp1, cCapR, contacts, filter);
                for (int c = 0; c < cCount; c++)
                {
                    if (contacts[c].PenetrationDepth > 0.008f
                        && !IsEngulfingInteriorContact(in contacts[c], cCapR, capsuleHeight)
                        && contacts[c].Normal.Y < -0.35f)
                    {
                        FeetPosition = posBeforeBounce;
                        hitAnyWall = true;
                        hadWallThisBounce = true;
                        break;
                    }
                }
            }

            if (!hadWallThisBounce || planeCount == 0)
            {
                break;
            }

            // Clip remaining horizontal movement against accumulated blocking planes using unobstructed
            // slide selection: ignore opposing back-faces of thin double-sided meshes and only dead-stop
            // when genuinely wedged in an acute/90° closed corner with zero unobstructed forward slide.
            var remainingXZ = new Vector3(remaining.X, 0f, remaining.Z);
            Vector3 clipped = Vector3.Zero;

            int blockingCount = 0;
            for (int p = 0; p < planeCount; p++)
            {
                if (Vector3.Dot(remainingXZ, planes[p]) < -1e-6f)
                {
                    blocking[blockingCount++] = planes[p];
                }
            }

            if (blockingCount == 0)
            {
                clipped = remainingXZ;
            }
            else if (blockingCount == 1)
            {
                float vn = Vector3.Dot(remainingXZ, blocking[0]);
                clipped = remainingXZ - blocking[0] * vn;
            }
            else
            {
                // Prefer the longest unobstructed tangential slide along any active blocking plane
                // that still progresses in the desired movement direction.
                float bestProgressSq = 0f;
                for (int i = 0; i < blockingCount; i++)
                {
                    float vn = Vector3.Dot(remainingXZ, blocking[i]);
                    var cand = remainingXZ - blocking[i] * vn;
                    cand.Y = 0f;
                    if (Vector3.Dot(cand, moveVec) <= 1e-6f)
                    {
                        continue;
                    }

                    bool obstructed = false;
                    for (int j = 0; j < blockingCount; j++)
                    {
                        if (j == i) continue;
                        // Ignore nearly anti-parallel back-face normals from thin double-sided mesh triangles.
                        if (Vector3.Dot(blocking[i], blocking[j]) < -0.90f) continue;
                        if (Vector3.Dot(cand, blocking[j]) < -1e-4f)
                        {
                            obstructed = true;
                            break;
                        }
                    }

                    if (!obstructed)
                    {
                        float lenSq = cand.LengthSquared();
                        if (lenSq > bestProgressSq)
                        {
                            bestProgressSq = lenSq;
                            clipped = cand;
                        }
                    }
                }

                // Fallback for smooth multi-triangle obtuse seams (all planes face broadly the same side):
                // project onto the averaged normal if all blocking planes are obtuse (Dot > 0.1).
                if (bestProgressSq <= 1e-10f)
                {
                    bool anyAcute = false;
                    Vector3 avgN = Vector3.Zero;
                    for (int i = 0; i < blockingCount; i++)
                    {
                        avgN += blocking[i];
                        for (int j = i + 1; j < blockingCount; j++)
                        {
                            float d = Vector3.Dot(blocking[i], blocking[j]);
                            if (d <= 0.1f && d >= -0.90f)
                            {
                                anyAcute = true;
                            }
                        }
                    }
                    if (!anyAcute && avgN.LengthSquared() > 1e-6f)
                    {
                        avgN = Vector3.Normalize(avgN);
                        float vn = Vector3.Dot(remainingXZ, avgN);
                        if (vn < 0f)
                        {
                            clipped = remainingXZ - avgN * vn;
                        }
                    }
                }
            }

            clipped.Y = 0f;
            if (Vector3.Dot(clipped, moveVec) <= 1e-6f)
            {
                break;
            }

            // Compute exact unconsumed tangential slide residual so multi-facet curves glide at true speed without overshooting
            float clippedLenSq = clipped.LengthSquared();
            if (clippedLenSq < 1e-10f)
            {
                break;
            }
            float clippedLen = MathF.Sqrt(clippedLenSq);
            var clippedDir = clipped / clippedLen;
            var actualXZ = new Vector3(FeetPosition.X - posBeforeBounce.X, 0f, FeetPosition.Z - posBeforeBounce.Z);
            float progressed = Vector3.Dot(actualXZ, clippedDir);
            float unconsumed = clippedLen - MathF.Max(0f, progressed);
            if (unconsumed <= 1e-5f)
            {
                break;
            }
            remaining = clippedDir * MathF.Min(unconsumed, clippedLen);
        }

        return hitAnyWall;
    }

    private bool TryStepUpStair(
        Scene3DColliderIndex index,
        Vector3 startPos,
        Vector3 horizMove,
        float radius,
        float height,
        float stepOffset,
        float cosSlopeLimit,
        float slideDistSq,
        ColliderQueryFilter filter,
        out Vector3 steppedPos,
        out Vector3 steppedNormal,
        out int steppedColliderIdx,
        out Scene3DColliderShapeType steppedShape)
    {
        steppedPos = startPos;
        steppedNormal = Vector3.UnitY;
        steppedColliderIdx = -1;
        steppedShape = default;

        float horizLenSq = horizMove.X * horizMove.X + horizMove.Z * horizMove.Z;
        if (horizLenSq < 1e-10f)
        {
            return false;
        }
        float horizLen = MathF.Sqrt(horizLenSq);
        var moveDirXZ = new Vector3(horizMove.X / horizLen, 0f, horizMove.Z / horizLen);

        // 1. Determine available vertical headroom up to stepOffset (with two-tier half-step fallback for low overhangs)
        Span<ColliderContact> contacts = stackalloc ColliderContact[ContactBufferCapacity];
        float maxHeadroomLift = stepOffset;
        Vector3 liftedPos = new Vector3(startPos.X, startPos.Y + maxHeadroomLift, startPos.Z);
        GetCapsuleSegment(liftedPos, out var lp0, out var lp1, out float capR);
        int headContacts = index.ComputeCapsuleContacts(lp0, lp1, capR, contacts, filter);
        for (int i = 0; i < headContacts; i++)
        {
            if (contacts[i].Normal.Y < -0.35f)
            {
                maxHeadroomLift -= contacts[i].PenetrationDepth;
            }
        }

        if (maxHeadroomLift <= 0.02f)
        {
            return false;
        }

        // Try full headroom lift first; if blocked by an angled upper lip/overhang, retry once at a lower half-step lift.
        for (int tier = 0; tier < 2; tier++)
        {
            float lift = tier == 0 ? maxHeadroomLift : maxHeadroomLift * 0.55f;
            if (lift <= 0.02f)
            {
                break;
            }

            if (TryStepUpAtLift(
                    index,
                    startPos,
                    horizMove,
                    moveDirXZ,
                    radius,
                    stepOffset,
                    lift,
                    cosSlopeLimit,
                    slideDistSq,
                    filter,
                    contacts,
                    out steppedPos,
                    out steppedNormal,
                    out steppedColliderIdx,
                    out steppedShape))
            {
                return true;
            }
        }

        return false;
    }

    private bool TryStepUpAtLift(
        Scene3DColliderIndex index,
        Vector3 startPos,
        Vector3 horizMove,
        Vector3 moveDirXZ,
        float radius,
        float stepOffset,
        float lift,
        float cosSlopeLimit,
        float slideDistSq,
        ColliderQueryFilter filter,
        Span<ColliderContact> contacts,
        out Vector3 steppedPos,
        out Vector3 steppedNormal,
        out int steppedColliderIdx,
        out Scene3DColliderShapeType steppedShape)
    {
        steppedPos = startPos;
        steppedNormal = Vector3.UnitY;
        steppedColliderIdx = -1;
        steppedShape = default;

        // 2. Advance horizontally from lifted height
        FeetPosition = new Vector3(startPos.X, startPos.Y + lift, startPos.Z);
        MoveAndSlideHorizontal(index, horizMove, radius, stepOffset, cosSlopeLimit, filter);
        Vector3 advancedPos = FeetPosition;

        float advDx = advancedPos.X - startPos.X;
        float advDz = advancedPos.Z - startPos.Z;
        float advDistSq = advDx * advDx + advDz * advDz;
        if (advDistSq <= slideDistSq + 1e-7f)
        {
            return false;
        }

        // 3. Verify that there is a walkable flat or sloped step surface (normal.Y >= cosSlopeLimit) within stepOffset.
        //    Probe along the actual unobstructed advance direction (advDirXZ) out to radius + 0.04m so small
        //    substeps and diagonal approaches alongside bridge handrails/walls always reach the step deck cleanly.
        float advDist = MathF.Sqrt(advDistSq);
        var advDirXZ = new Vector3(advDx / advDist, 0f, advDz / advDist);
        float rayTopY = startPos.Y + lift + 0.04f;
        float dropMax = lift + 0.04f;
        bool foundWalkableSurface = false;
        float surfaceTopY = startPos.Y;
        Vector3 surfaceNormal = Vector3.UnitY;
        int surfaceColliderIdx = -1;
        Scene3DColliderShapeType surfaceShape = default;
        var sideDirXZ = new Vector3(-advDirXZ.Z, 0f, advDirXZ.X);
        float edgeReach = radius + 0.04f;

        for (int probe = 0; probe < 7; probe++)
        {
            Vector3 probeXZ = probe switch
            {
                0 => Vector3.Zero,
                1 => advDirXZ * (radius * 0.55f),
                2 => advDirXZ * edgeReach,
                3 => advDirXZ * (radius * 0.80f) + sideDirXZ * (radius * 0.40f),
                4 => advDirXZ * (radius * 0.80f) - sideDirXZ * (radius * 0.40f),
                5 => moveDirXZ * edgeReach,
                _ => advDirXZ * (radius * 0.50f) + moveDirXZ * (radius * 0.55f)
            };

            var rayOrigin = new Vector3(
                advancedPos.X + probeXZ.X,
                rayTopY,
                advancedPos.Z + probeXZ.Z);
            // Require hit.Distance > 0.005f so rays originating inside a tall solid wall are rejected!
            if (index.Raycast(rayOrigin, -Vector3.UnitY, dropMax, out var hit, filter)
                && hit.Distance > 0.005f
                && hit.Normal.Y >= cosSlopeLimit)
            {
                float climb = hit.Point.Y - startPos.Y;
                if (climb > 0.005f && climb <= stepOffset + 0.02f)
                {
                    if (!foundWalkableSurface || hit.Point.Y > surfaceTopY)
                    {
                        foundWalkableSurface = true;
                        surfaceTopY = hit.Point.Y;
                        surfaceNormal = hit.Normal;
                        surfaceColliderIdx = hit.ColliderIndex;
                        surfaceShape = hit.ShapeType;
                    }
                }
            }
        }

        if (!foundWalkableSurface)
        {
            return false;
        }

        // 4. Place capsule cleanly at the exact tangent height for flat OR sloped walkable surfaces so the
        //    hemisphere sits cleanly above the riser corner without bevel pushback, verifying full ceiling headroom & clearance.
        float slopeTangentPad = surfaceNormal.Y < 0.999f
            ? radius * (1f / MathF.Max(surfaceNormal.Y, 0.35f) - 1f)
            : 0f;
        float desiredTargetY = surfaceTopY + slopeTangentPad + 0.002f;
        if (desiredTargetY > startPos.Y + lift + 0.01f)
        {
            return false;
        }
        float targetY = MathF.Min(startPos.Y + lift, desiredTargetY);
        if (targetY <= startPos.Y + 0.002f)
        {
            return false;
        }

        FeetPosition = new Vector3(advancedPos.X, targetY, advancedPos.Z);
        GetCapsuleSegment(FeetPosition, out var vp0, out var vp1, out float vr);
        float verifyHeight = _config.SafeHeight();
        int verifyCount = index.ComputeCapsuleContacts(vp0, vp1, vr, contacts, filter);
        for (int i = 0; i < verifyCount; i++)
        {
            if (contacts[i].PenetrationDepth > 0.025f
                && !IsEngulfingInteriorContact(in contacts[i], vr, verifyHeight)
                && contacts[i].Normal.Y < -0.35f)
            {
                return false;
            }
        }

        DepenetrateAtCurrentPosition(index, filter, out bool okGround, out var okN, out int okIdx, out var okShape);

        float finalDx = FeetPosition.X - startPos.X;
        float finalDz = FeetPosition.Z - startPos.Z;
        float finalDistSq = finalDx * finalDx + finalDz * finalDz;
        if (finalDistSq <= slideDistSq + 1e-7f)
        {
            return false;
        }

        steppedPos = FeetPosition;
        steppedNormal = okGround ? okN : surfaceNormal;
        steppedColliderIdx = okGround ? okIdx : surfaceColliderIdx;
        steppedShape = okGround ? okShape : surfaceShape;
        return true;
    }

    private bool TryStickToGroundBelow(
        Scene3DColliderIndex index,
        float radius,
        float maxStickDistance,
        float cosSlopeLimit,
        ColliderQueryFilter filter,
        out float snappedFeetY,
        out Vector3 groundNormal,
        out int colliderIndex,
        out Scene3DColliderShapeType shapeType)
    {
        snappedFeetY = FeetPosition.Y;
        groundNormal = Vector3.UnitY;
        colliderIndex = -1;
        shapeType = default;

        var rayOrigin = new Vector3(FeetPosition.X, FeetPosition.Y + radius, FeetPosition.Z);
        float stickRayDist = radius / MathF.Max(cosSlopeLimit, 0.35f) + maxStickDistance;
        if (!index.Raycast(rayOrigin, -Vector3.UnitY, stickRayDist, out var hit, filter))
        {
            return false;
        }

        if (hit.Normal.Y < cosSlopeLimit)
        {
            return false;
        }

        // Exact feet height for a capsule bottom hemisphere resting tangent to a plane with normal hit.Normal:
        // p0.Y = hit.Point.Y + R / hit.Normal.Y  =>  feetY = p0.Y - R = hit.Point.Y + R * (1 / hit.Normal.Y - 1)
        float tangentFeetY = hit.Point.Y + radius * (1f / MathF.Max(hit.Normal.Y, 0.35f) - 1f);
        float drop = FeetPosition.Y - tangentFeetY;
        if (drop < -0.02f || drop > maxStickDistance)
        {
            return false;
        }

        // Verify snapping down doesn't place the capsule inside ANY solid collider (wall, stair lip, or obstacle)
        var testFeet = new Vector3(FeetPosition.X, tangentFeetY, FeetPosition.Z);
        GetCapsuleSegment(testFeet, out var p0, out var p1, out float capR);
        Span<ColliderContact> contacts = stackalloc ColliderContact[ContactBufferCapacity];
        int count = index.ComputeCapsuleContacts(p0, p1, capR, contacts, filter);
        for (int i = 0; i < count; i++)
        {
            if (contacts[i].PenetrationDepth > 0.006f)
            {
                return false;
            }
        }

        snappedFeetY = tangentFeetY;
        groundNormal = hit.Normal;
        colliderIndex = hit.ColliderIndex;
        shapeType = hit.ShapeType;
        return true;
    }

    private static bool IsWalkableLedgeCorner(
        Scene3DColliderIndex index,
        Vector3 contactPoint,
        Vector3 contactNormal,
        float feetY,
        float radius,
        float stepOffset,
        float cosSlopeLimit,
        ColliderQueryFilter filter)
    {
        // Strictly reject mid-air side grazes where the avatar is hanging below a ledge over empty air:
        // a valid ledge stand must have feet essentially at the top surface height (within 0.08 m)
        // and a reasonably upward bevel contact (not a grazing vertical wall hit).
        if (contactNormal.Y < 0.40f || contactPoint.Y > feetY + MathF.Min(stepOffset, radius * 0.65f))
        {
            return false;
        }

        var horizN = new Vector3(contactNormal.X, 0f, contactNormal.Z);
        float lenSq = horizN.LengthSquared();
        if (lenSq < 1e-6f)
        {
            return false;
        }
        horizN /= MathF.Sqrt(lenSq);

        // Probe slightly past the sharp corner into the collider to inspect the top surface normal
        var probeOrigin = new Vector3(
            contactPoint.X - horizN.X * 0.04f,
            contactPoint.Y + 0.05f,
            contactPoint.Z - horizN.Z * 0.04f);
        if (index.Raycast(probeOrigin, -Vector3.UnitY, 0.12f, out var topHit, filter)
            && topHit.Distance > 0.002f
            && topHit.Normal.Y >= cosSlopeLimit
            && topHit.Point.Y <= feetY + 0.08f)
        {
            return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsEngulfingInteriorContact(in ColliderContact ct, float radius, float height)
    {
        if (ct.ShapeType == Scene3DColliderShapeType.Mesh)
        {
            return false;
        }

        // Solid volumetric primitives (Box/Sphere/Capsule) that completely enclose the avatar
        // (for example map bounds, water volumes, skyboxes, or room boxes) report deep interior
        // penetration distances that would otherwise eject the character out of the map.
        float maxSaneDepth = MathF.Max(height * 1.25f, radius * 4.0f);
        return !float.IsFinite(ct.PenetrationDepth) || ct.PenetrationDepth > maxSaneDepth;
    }

    private void DepenetrateAtCurrentPosition(
        Scene3DColliderIndex index,
        ColliderQueryFilter filter,
        out bool foundGround,
        out Vector3 groundNormal,
        out int groundColliderIndex,
        out Scene3DColliderShapeType groundShapeType)
    {
        foundGround = false;
        groundNormal = Vector3.UnitY;
        groundColliderIndex = -1;
        groundShapeType = default;

        float cosSlopeLimit = _config.SafeCosSlopeLimit();
        float capsuleHeight = _config.SafeHeight();
        float capsuleRadius = _config.SafeRadius();
        Vector3 startFeet = FeetPosition;
        float maxTotalVertShift = MathF.Max(capsuleHeight * 1.25f, capsuleRadius * 4.0f);
        float maxTotalHorizShift = MathF.Max(capsuleRadius * 1.15f, 0.45f);
        Span<ColliderContact> contacts = stackalloc ColliderContact[ContactBufferCapacity];

        for (int iter = 0; iter < MaxDepenetrationIterations; iter++)
        {
            GetCapsuleSegment(FeetPosition, out var p0, out var p1, out float capR);
            int count = index.ComputeCapsuleContacts(p0, p1, capR, contacts, filter);
            if (count == 0) break;

            bool moved = false;
            Vector3 totalDisp = Vector3.Zero;
            for (int i = 0; i < count; i++)
            {
                ref readonly var ct = ref contacts[i];
                if (ct.PenetrationDepth <= 1e-5f || IsEngulfingInteriorContact(in ct, capR, capsuleHeight)) continue;

                float alreadyResolved = MathF.Max(0f, Vector3.Dot(totalDisp, ct.Normal));
                float remainingDepth = ct.PenetrationDepth - alreadyResolved;
                if (remainingDepth > 1e-5f)
                {
                    var push = ct.Normal * remainingDepth;
                    FeetPosition += push;
                    totalDisp += push;
                    moved = true;
                }

                if (ct.Normal.Y >= cosSlopeLimit)
                {
                    if (!foundGround || ct.Normal.Y > groundNormal.Y)
                    {
                        foundGround = true;
                        groundNormal = ct.Normal;
                        groundColliderIndex = ct.ColliderIndex;
                        groundShapeType = ct.ShapeType;
                    }
                }
            }

            if (!float.IsFinite(FeetPosition.X) || !float.IsFinite(FeetPosition.Y) || !float.IsFinite(FeetPosition.Z))
            {
                FeetPosition = startFeet;
                foundGround = false;
                break;
            }
            float depDx = FeetPosition.X - startFeet.X;
            float depDz = FeetPosition.Z - startFeet.Z;
            if (depDx * depDx + depDz * depDz > maxTotalHorizShift * maxTotalHorizShift
                || MathF.Abs(FeetPosition.Y - startFeet.Y) > maxTotalVertShift)
            {
                FeetPosition = startFeet;
                foundGround = false;
                break;
            }

            if (!moved) break;
        }
    }

    private float EvaluateSpringArmCollisionDistance(
        Vector3 pivot,
        Vector3 armDirNormalized,
        float desiredDistance,
        Scene3DColliderIndex? index,
        ColliderQueryFilter filter)
    {
        if (index == null || !index.HasAnyColliders || desiredDistance <= 0.25f)
        {
            return desiredDistance;
        }

        float camRadius = Math.Clamp(_config.ThirdPersonCameraRadius, 0.05f, 0.6f);
        float maxProbe = desiredDistance + camRadius;
        float minDist = desiredDistance;

        // Primary center ray from pivot to desired camera position
        if (index.Raycast(pivot, armDirNormalized, maxProbe, out var centerHit, filter) && centerHit.Distance > 1e-3f)
        {
            float pulled = MathF.Max(0.25f, centerHit.Distance - camRadius);
            if (pulled < minDist) minDist = pulled;
        }

        // 4 whisker rays offset by camera near-plane footprint so corners never clip the viewport edge
        var right = Vector3.Cross(armDirNormalized, Vector3.UnitY);
        if (right.LengthSquared() < 1e-5f)
        {
            right = Vector3.UnitX;
        }
        else
        {
            right = Vector3.Normalize(right);
        }
        var up = Vector3.Normalize(Vector3.Cross(right, armDirNormalized));
        float whisker = camRadius * 0.65f;

        ProbeWhisker(pivot + right * whisker, armDirNormalized, maxProbe, camRadius, index, filter, ref minDist);
        ProbeWhisker(pivot - right * whisker, armDirNormalized, maxProbe, camRadius, index, filter, ref minDist);
        ProbeWhisker(pivot + up * whisker, armDirNormalized, maxProbe, camRadius, index, filter, ref minDist);
        ProbeWhisker(pivot - up * whisker, armDirNormalized, maxProbe, camRadius, index, filter, ref minDist);

        return Math.Clamp(minDist, 0.25f, desiredDistance);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ProbeWhisker(
        Vector3 origin,
        Vector3 dir,
        float maxProbe,
        float camRadius,
        Scene3DColliderIndex index,
        ColliderQueryFilter filter,
        ref float minDist)
    {
        if (index.Raycast(origin, dir, maxProbe, out var hit, filter) && hit.Distance > 1e-3f)
        {
            float pulled = MathF.Max(0.25f, hit.Distance - camRadius);
            if (pulled < minDist) minDist = pulled;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float WrapAngleRadians(float angle)
    {
        float wrapped = angle % (MathF.PI * 2f);
        if (wrapped > MathF.PI) wrapped -= MathF.PI * 2f;
        else if (wrapped < -MathF.PI) wrapped += MathF.PI * 2f;
        return wrapped;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float LerpAngleRadians(float from, float to, float t)
    {
        float diff = WrapAngleRadians(to - from);
        return from + diff * t;
    }
}

/// <summary>
/// Pure-math contact and ground-projected blob shadow parameters aligned to the ground normal,
/// attenuated smoothly with height above ground, biased away from the directional light,
/// and enriched with optional dual foot-sole contact darkening from Foot IK telemetry.
/// </summary>
public readonly struct WalkContactShadowParams
{
    public const float GroundNormalOffsetMeters = 0.008f;
    public const float HeightFadeExponent = 1.8f;
    public const float BaseGroundedOpacity = 0.56f;

    public readonly Matrix4x4 WorldMatrix;
    public readonly Vector3 CenterWorld;
    public readonly Vector3 GroundNormal;
    public readonly float Opacity;
    public readonly float Radius;
    public readonly Vector2 LeftFootLocalXZ;
    public readonly Vector2 RightFootLocalXZ;
    public readonly float LeftFootContactStrength;
    public readonly float RightFootContactStrength;
    public readonly bool IsVisible;

    public WalkContactShadowParams(
        Matrix4x4 worldMatrix,
        Vector3 centerWorld,
        Vector3 groundNormal,
        float opacity,
        float radius,
        Vector2 leftFootLocalXZ,
        Vector2 rightFootLocalXZ,
        float leftFootContactStrength,
        float rightFootContactStrength,
        bool isVisible)
    {
        WorldMatrix = worldMatrix;
        CenterWorld = centerWorld;
        GroundNormal = groundNormal;
        Opacity = opacity;
        Radius = radius;
        LeftFootLocalXZ = leftFootLocalXZ;
        RightFootLocalXZ = rightFootLocalXZ;
        LeftFootContactStrength = leftFootContactStrength;
        RightFootContactStrength = rightFootContactStrength;
        IsVisible = isVisible;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ComputeHeightAttenuation(float heightAboveGround)
    {
        if (!float.IsFinite(heightAboveGround))
        {
            return 0f;
        }

        float h = MathF.Max(0f, heightAboveGround);
        return MathF.Exp(-h * HeightFadeExponent);
    }

    public static WalkContactShadowParams Compute(
        bool hasGroundBeneath,
        Vector3 groundPoint,
        Vector3 groundNormal,
        float heightAboveGround,
        float capsuleRadius,
        float facingYawRadians,
        Vector3 lightDirectionToSun,
        in WalkFootIkTelemetry ikTelemetry = default,
        Vector3? leftFootWorldPosition = null,
        Vector3? rightFootWorldPosition = null,
        bool includeFootContacts = false)
    {
        if (!hasGroundBeneath)
        {
            return default;
        }

        float fade = ComputeHeightAttenuation(heightAboveGround);
        float opacity = BaseGroundedOpacity * fade;
        if (opacity < 0.005f)
        {
            return default;
        }

        Vector3 n = groundNormal.LengthSquared() > 1e-6f
            ? Vector3.Normalize(groundNormal)
            : Vector3.UnitY;

        float safeHeight = float.IsFinite(heightAboveGround) ? MathF.Max(0f, heightAboveGround) : 0f;
        float baseRadius = MathF.Max(Math.Clamp(capsuleRadius, 0.15f, 2.0f) * 1.75f, 0.56f);
        float radius = baseRadius * (1f + MathF.Min(safeHeight, 4.0f) * 0.24f);

        Vector3 sunShift = Vector3.Zero;
        if (lightDirectionToSun.LengthSquared() > 1e-6f)
        {
            Vector3 sunDir = Vector3.Normalize(lightDirectionToSun);
            Vector3 awayFromSun = -sunDir - n * Vector3.Dot(-sunDir, n);
            float awayLenSq = awayFromSun.LengthSquared();
            if (awayLenSq > 1e-6f)
            {
                float sunElev = Math.Clamp(Vector3.Dot(sunDir, n), 0.15f, 1.0f);
                float shiftMag = MathF.Min(0.65f, (0.10f + safeHeight * 0.18f) * (1.0f - sunElev * 0.65f));
                sunShift = (awayFromSun / MathF.Sqrt(awayLenSq)) * shiftMag;
            }
        }

        var avatarFwd = new Vector3(MathF.Sin(facingYawRadians), 0f, MathF.Cos(facingYawRadians));
        var fwdOnPlane = avatarFwd - n * Vector3.Dot(avatarFwd, n);
        if (fwdOnPlane.LengthSquared() < 1e-5f)
        {
            fwdOnPlane = MathF.Abs(n.Z) < 0.9f
                ? Vector3.UnitZ - n * n.Z
                : Vector3.UnitX - n * n.X;
        }
        Vector3 f = Vector3.Normalize(fwdOnPlane);
        Vector3 r = Vector3.Normalize(Vector3.Cross(n, f));

        Vector3 centerWorld = groundPoint + sunShift + n * GroundNormalOffsetMeters;
        var worldMatrix = new Matrix4x4(
            r.X * radius, r.Y * radius, r.Z * radius, 0f,
            n.X,          n.Y,          n.Z,          0f,
            f.X * radius, f.Y * radius, f.Z * radius, 0f,
            centerWorld.X, centerWorld.Y, centerWorld.Z, 1f);

        Vector2 leftFootLocal = new(0.22f, 0f);
        Vector2 rightFootLocal = new(-0.22f, 0f);
        float leftStrength = 0f;
        float rightStrength = 0f;

        if (includeFootContacts && fade > 0.25f)
        {
            float invR = 1f / MathF.Max(radius, 0.1f);
            if (leftFootWorldPosition.HasValue)
            {
                var rel = leftFootWorldPosition.Value - centerWorld;
                leftFootLocal = new Vector2(
                    Math.Clamp(Vector3.Dot(rel, r) * invR, -0.85f, 0.85f),
                    Math.Clamp(Vector3.Dot(rel, f) * invR, -0.85f, 0.85f));
                leftStrength = Math.Clamp(ikTelemetry.LeftFootWeight, 0f, 1f) * fade * (ikTelemetry.LeftFootHit ? 1.0f : 0.35f);
            }
            if (rightFootWorldPosition.HasValue)
            {
                var rel = rightFootWorldPosition.Value - centerWorld;
                rightFootLocal = new Vector2(
                    Math.Clamp(Vector3.Dot(rel, r) * invR, -0.85f, 0.85f),
                    Math.Clamp(Vector3.Dot(rel, f) * invR, -0.85f, 0.85f));
                rightStrength = Math.Clamp(ikTelemetry.RightFootWeight, 0f, 1f) * fade * (ikTelemetry.RightFootHit ? 1.0f : 0.35f);
            }
        }

        return new WalkContactShadowParams(
            worldMatrix,
            centerWorld,
            n,
            opacity,
            radius,
            leftFootLocal,
            rightFootLocal,
            leftStrength,
            rightStrength,
            isVisible: true);
    }
}
