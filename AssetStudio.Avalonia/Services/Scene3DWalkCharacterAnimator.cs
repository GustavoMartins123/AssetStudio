#nullable enable
using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace AssetStudio.Avalonia.Services;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;

public enum WalkLocomotionState
{
    Idle = 0,
    Walk = 1,
    Run = 2,
    Jump = 3
}

public readonly struct WalkCharacterMotionInput
{
    public readonly float HorizontalSpeed;
    public readonly float VerticalSpeed;
    public readonly bool IsGrounded;
    public readonly bool IsSprinting;
    public readonly bool HasMoveIntent;
    public readonly bool JustJumped;
    public readonly bool JustLanded;
    public readonly bool IsOnTooSteepSlope;
    public readonly float SlopeLimitCos;
    public readonly Matrix4x4 AvatarWorldMatrix;
    public readonly float TurnAngularVelocity;

    public WalkCharacterMotionInput(
        float horizontalSpeed,
        float verticalSpeed,
        bool isGrounded,
        bool isSprinting,
        bool hasMoveIntent,
        bool justJumped,
        bool justLanded,
        bool isOnTooSteepSlope,
        float slopeLimitCos,
        Matrix4x4 avatarWorldMatrix,
        float turnAngularVelocity = 0f)
    {
        HorizontalSpeed = horizontalSpeed;
        VerticalSpeed = verticalSpeed;
        IsGrounded = isGrounded;
        IsSprinting = isSprinting;
        HasMoveIntent = hasMoveIntent;
        JustJumped = justJumped;
        JustLanded = justLanded;
        IsOnTooSteepSlope = isOnTooSteepSlope;
        SlopeLimitCos = slopeLimitCos;
        AvatarWorldMatrix = avatarWorldMatrix;
        TurnAngularVelocity = turnAngularVelocity;
    }
}

public readonly struct WalkFootIkTelemetry
{
    public readonly float PelvisOffsetY;
    public readonly float LeftFootTargetOffsetY;
    public readonly float RightFootTargetOffsetY;
    public readonly float LeftFootWeight;
    public readonly float RightFootWeight;
    public readonly bool LeftFootHit;
    public readonly bool RightFootHit;
    public readonly Vector3 LeftGroundNormalLocal;
    public readonly Vector3 RightGroundNormalLocal;

    public WalkFootIkTelemetry(
        float pelvisOffsetY,
        float leftFootTargetOffsetY,
        float rightFootTargetOffsetY,
        float leftFootWeight,
        float rightFootWeight,
        bool leftFootHit,
        bool rightFootHit,
        Vector3 leftGroundNormalLocal,
        Vector3 rightGroundNormalLocal)
    {
        PelvisOffsetY = pelvisOffsetY;
        LeftFootTargetOffsetY = leftFootTargetOffsetY;
        RightFootTargetOffsetY = rightFootTargetOffsetY;
        LeftFootWeight = leftFootWeight;
        RightFootWeight = rightFootWeight;
        LeftFootHit = leftFootHit;
        RightFootHit = rightFootHit;
        LeftGroundNormalLocal = leftGroundNormalLocal;
        RightGroundNormalLocal = rightGroundNormalLocal;
    }
}

/// <summary>
/// Zero-allocation-per-tick connected locomotion state machine and analytical two-bone Foot IK solver
/// for the Scene 3D Walk Mode character avatar.
/// Drives Idle, Walk, Run, Jump and all six matched transition bridges with stride-matched speed,
/// Jump vertical root-motion compensation, smooth pelvis lowering, and ground-normal foot alignment.
/// </summary>
public sealed class Scene3DWalkCharacterAnimator
{
    public const float CalibratedWalkSpeed = 4.50f;
    public const float CalibratedRunSpeed = 9.00f;

    private const float WalkIntentEnterSpeedThreshold = 0.06f;
    private const float WallBlockedSpeedThreshold = 0.05f;
    private const float WallBlockedGraceSeconds = 0.08f;
    private const float WalkStopBridgeMinSpeed = 0.65f;
    private const float RunStopBridgeMinSpeed = 1.80f;

    private const float WalkToIdleBridgeRate = 1.60f;
    private const float RunToIdleBridgeRate = 1.45f;
    private const float IdleToWalkBridgeRate = 1.45f;
    private const float IdleToRunBridgeRate = 1.40f;
    private const float WalkRunSwitchBridgeRate = 1.55f;

    // Jump clip (1.3333s) phase markers: takeoff -> apex/airborne hold -> landing compression
    private const float JumpAirborneHoldStart = 0.48f;
    private const float JumpAirborneHoldEnd = 0.78f;
    private const float JumpLandingStart = 0.84f;

    // Analytical Foot IK tuning
    private const float FootProbeUp = 0.55f;
    private const float FootProbeDown = 0.60f;
    private const float MaxFootOffsetY = 0.42f;
    private const float MaxPelvisDropY = -0.36f;
    private const float MaxPelvisLiftY = 0.04f;
    private const float MaxFootTiltRadians = 35f * (MathF.PI / 180f);
    private const float PlantFullClearance = 0.055f;
    private const float PlantZeroClearance = 0.22f;
    public const float MaxTurnLeanRadians = 8.0f * (MathF.PI / 180f);

    private readonly Scene3DWalkCharacterAsset _asset;
    private readonly int _jointCount;

    private readonly WalkCharacterAnimationClip? _clipIdle;
    private readonly WalkCharacterAnimationClip? _clipWalk;
    private readonly WalkCharacterAnimationClip? _clipRun;
    private readonly WalkCharacterAnimationClip? _clipJump;
    private readonly WalkCharacterAnimationClip? _clipIdleToWalk;
    private readonly WalkCharacterAnimationClip? _clipWalkToIdle;
    private readonly WalkCharacterAnimationClip? _clipIdleToRun;
    private readonly WalkCharacterAnimationClip? _clipRunToIdle;
    private readonly WalkCharacterAnimationClip? _clipWalkToRun;
    private readonly WalkCharacterAnimationClip? _clipRunToWalk;

    // Pre-allocated per-joint scratch buffers (0 heap allocations per Update!)
    private readonly Vector3[] _curPos;
    private readonly Quaternion[] _curRot;
    private readonly Vector3[] _curScale;
    private readonly Vector3[] _prevPos;
    private readonly Quaternion[] _prevRot;
    private readonly Vector3[] _prevScale;
    private readonly Vector3[] _lastPosePos;
    private readonly Quaternion[] _lastPoseRot;
    private readonly Vector3[] _lastPoseScale;
    private readonly Matrix4x4[] _localMats;
    private readonly Matrix4x4[] _worldMats;
    private readonly Matrix4x4[] _skinMats;
    private readonly float[] _glUniformFloats;
    private readonly int[] _pelvisShiftSubtreeJoints;
    private readonly int _pelvisShiftJoint;
    private bool _glUniformsDirty = true;

    // State machine runtime fields
    private WalkCharacterAnimationClip? _activeClip;
    private float _activeTime;
    private bool _activeLoop = true;
    private bool _activeIsBridge;
    private WalkLocomotionState _activeTargetState = WalkLocomotionState.Idle;
    private WalkLocomotionState _currentState = WalkLocomotionState.Idle;
    private float _blockedMoveTimer;

    // Pop-free crossfade pose snapshot state
    private bool _hasPoseSnapshot;
    private bool _isBlending;
    private bool _blendFromJump;
    private float _blendElapsed;
    private float _blendDuration;

    // Smoothed Foot IK & procedural turn lean state
    private float _groundedIkBlend;
    private float _smoothedPelvisOffsetY;
    private float _smoothedLeftFootOffsetY;
    private float _smoothedRightFootOffsetY;
    private Vector3 _smoothedLeftNormal = Vector3.UnitY;
    private Vector3 _smoothedRightNormal = Vector3.UnitY;
    private WalkFootIkTelemetry _lastIkTelemetry;
    private float _smoothedTurnLeanRadians;

    public Scene3DWalkCharacterAsset Asset => _asset;
    public int JointCount => _jointCount;
    public WalkLocomotionState CurrentState => _currentState;
    public string ActiveClipName => _activeClip?.Name ?? "Bind";
    public float ActiveClipTime => _activeTime;
    public bool IsPlayingBridge => _activeIsBridge;
    public bool IsCrossfading => _isBlending;
    public WalkFootIkTelemetry LastIkTelemetry => _lastIkTelemetry;
    public float CurrentTurnLeanRadians => _smoothedTurnLeanRadians;
    public bool EnableFootIk { get; set; } = true;

    public ReadOnlySpan<Matrix4x4> WorldMatrices => _worldMats;
    public ReadOnlySpan<Matrix4x4> SkinMatrices => _skinMats;
    public ReadOnlySpan<float> GlSkinMatrixFloats
    {
        get
        {
            if (_glUniformsDirty)
            {
                PackGlUniformFloats();
            }
            return _glUniformFloats;
        }
    }

    internal bool AreGlUniformsDirty => _glUniformsDirty;

    public Scene3DWalkCharacterAnimator(Scene3DWalkCharacterAsset asset)
    {
        _asset = asset ?? throw new ArgumentNullException(nameof(asset));
        _jointCount = asset.JointCount;

        _curPos = new Vector3[_jointCount];
        _curRot = new Quaternion[_jointCount];
        _curScale = new Vector3[_jointCount];
        _prevPos = new Vector3[_jointCount];
        _prevRot = new Quaternion[_jointCount];
        _prevScale = new Vector3[_jointCount];
        _lastPosePos = new Vector3[_jointCount];
        _lastPoseRot = new Quaternion[_jointCount];
        _lastPoseScale = new Vector3[_jointCount];
        _localMats = new Matrix4x4[_jointCount];
        _worldMats = new Matrix4x4[_jointCount];
        _skinMats = new Matrix4x4[_jointCount];
        _glUniformFloats = new float[_jointCount * 16];

        // Precompute the exact pelvis/root subtree in evaluation order so Foot IK vertical pelvis shift
        // updates _worldMats in O(subtree) without running a redundant second BuildHierarchyFromLocalTrs().
        var rig = asset.HumanoidRig;
        _pelvisShiftJoint = rig.RootJoint >= 0 ? rig.RootJoint : rig.PelvisJoint;
        _pelvisShiftSubtreeJoints = BuildSubtreeJointIndices(asset.JointParents, asset.JointEvaluationOrder, _pelvisShiftJoint);

        asset.Animations.TryGetValue("Idle", out _clipIdle);
        asset.Animations.TryGetValue("Walk", out _clipWalk);
        asset.Animations.TryGetValue("Run", out _clipRun);
        asset.Animations.TryGetValue("Jump", out _clipJump);
        asset.Animations.TryGetValue("Idle_to_Walk", out _clipIdleToWalk);
        asset.Animations.TryGetValue("Walk_to_Idle", out _clipWalkToIdle);
        asset.Animations.TryGetValue("Idle_to_Run", out _clipIdleToRun);
        asset.Animations.TryGetValue("Run_to_Idle", out _clipRunToIdle);
        asset.Animations.TryGetValue("Walk_to_Run", out _clipWalkToRun);
        asset.Animations.TryGetValue("Run_to_Walk", out _clipRunToWalk);

        // Graceful clip fallback for arbitrary custom .glb avatars with non-standard clip names
        if (asset.Animations.Count > 0 && (_clipIdle == null || _clipWalk == null || _clipRun == null || _clipJump == null))
        {
            WalkCharacterAnimationClip? firstClip = null;
            foreach (var kv in asset.Animations)
            {
                firstClip ??= kv.Value;
                if (_clipIdle == null && kv.Key.Contains("idle", StringComparison.OrdinalIgnoreCase)) _clipIdle = kv.Value;
                if (_clipWalk == null && kv.Key.Contains("walk", StringComparison.OrdinalIgnoreCase)) _clipWalk = kv.Value;
                if (_clipRun == null && (kv.Key.Contains("run", StringComparison.OrdinalIgnoreCase) || kv.Key.Contains("sprint", StringComparison.OrdinalIgnoreCase))) _clipRun = kv.Value;
                if (_clipJump == null && kv.Key.Contains("jump", StringComparison.OrdinalIgnoreCase)) _clipJump = kv.Value;
            }
            _clipIdle ??= firstClip;
        }

        Reset();
    }

    public void Reset()
    {
        _currentState = WalkLocomotionState.Idle;
        _activeTargetState = WalkLocomotionState.Idle;
        _activeClip = _clipIdle;
        _activeTime = 0f;
        _activeLoop = true;
        _activeIsBridge = false;
        _blockedMoveTimer = 0f;
        _hasPoseSnapshot = false;
        _isBlending = false;
        _blendFromJump = false;
        _blendElapsed = 0f;
        _blendDuration = 0f;
        _groundedIkBlend = 1f;
        _smoothedPelvisOffsetY = 0f;
        _smoothedLeftFootOffsetY = 0f;
        _smoothedRightFootOffsetY = 0f;
        _smoothedLeftNormal = Vector3.UnitY;
        _smoothedRightNormal = Vector3.UnitY;
        _lastIkTelemetry = default;
        _smoothedTurnLeanRadians = 0f;

        if (_clipIdle != null)
        {
            SampleLocalTrs(_clipIdle, 0f, loop: true, _curPos, _curRot, _curScale);
            SnapshotCurrentPoseToLast();
            BuildHierarchyFromLocalTrs();
            ComputeSkinMatricesAndUniforms();
        }
        else
        {
            EvaluateBindPose();
        }
    }

    /// <summary>
    /// Evaluates the exact rest/bind pose with zero allocations (SkinMatrices == Identity).
    /// </summary>
    public void EvaluateBindPose()
    {
        var restT = _asset.RestTranslations;
        var restR = _asset.RestRotations;
        var restS = _asset.RestScales;
        for (int j = 0; j < _jointCount; j++)
        {
            _curPos[j] = restT[j];
            _curRot[j] = restR[j];
            _curScale[j] = restS[j];
        }

        SnapshotCurrentPoseToLast();
        BuildHierarchyFromLocalTrs();
        ComputeSkinMatricesAndUniforms();
    }

    /// <summary>
    /// Advances animation state machine, crossfade blending, Jump vertical compensation,
    /// analytical two-bone Foot IK, and GPU skinning palette with zero heap allocations.
    /// </summary>
    public void Update(
        float dtSeconds,
        in WalkCharacterMotionInput motion,
        Scene3DColliderIndex? colliderIndex,
        ColliderQueryFilter colliderFilter)
    {
        if (_asset.IsDisposed || _jointCount == 0)
        {
            return;
        }

        float dt = float.IsFinite(dtSeconds) ? Math.Clamp(dtSeconds, 0f, 0.05f) : 0f;

        // 1. Determine desired locomotion state (intent-driven for crisp starts and immediate stops)
        WalkLocomotionState desired = ResolveDesiredLocomotionState(dt, in motion);

        // 2. Drive state transitions (matched bridges without chaining, instant interrupts on resume/jump)
        UpdateStateMachineTransitions(desired, in motion);

        // 3. Advance active clip playback time (stride-matched for Walk/Run, snappy bridges, airborne hold for Jump)
        AdvanceClipPlayback(dt, in motion);

        // 4. Sample active pose (+ pop-free SLERP crossfade from snapped previous pose)
        SampleLocalTrs(_activeClip, _activeTime, _activeLoop, _curPos, _curRot, _curScale);
        if (_isBlending && _blendDuration > 1e-4f)
        {
            _blendElapsed += dt;
            if (_blendElapsed >= _blendDuration)
            {
                _isBlending = false;
                _blendFromJump = false;
                _blendDuration = 0f;
            }
            else
            {
                float alpha = SmoothStep01(_blendElapsed / _blendDuration);
                for (int j = 0; j < _jointCount; j++)
                {
                    _curPos[j] = Vector3.Lerp(_prevPos[j], _curPos[j], alpha);
                    _curRot[j] = Quaternion.Slerp(_prevRot[j], _curRot[j], alpha);
                    _curScale[j] = Vector3.Lerp(_prevScale[j], _curScale[j], alpha);
                }
            }
        }

        SnapshotCurrentPoseToLast();

        // 5. Jump vertical root compensation:
        // Jump clip contains baked Root.Y upward arc up to +0.35m; physics already drives the real ballistic jump height.
        // Strip positive upward lift while preserving negative crouch anticipation & landing knee compression!
        int rootIdx = _asset.HumanoidRig.RootJoint;
        if (rootIdx >= 0 && rootIdx < _jointCount)
        {
            if (_currentState == WalkLocomotionState.Jump || _activeClip == _clipJump || (_isBlending && _blendFromJump))
            {
                if (_curPos[rootIdx].Y > 0f)
                {
                    _curPos[rootIdx] = new Vector3(_curPos[rootIdx].X, 0f, _curPos[rootIdx].Z);
                }
            }
        }

        // 5.5. Update smooth procedural upper-body / pelvis turn lean (clamped strictly to +/-8 deg)
        float targetLean = 0f;
        if (motion.IsGrounded && !motion.IsOnTooSteepSlope && float.IsFinite(motion.TurnAngularVelocity))
        {
            float speedScale = Math.Clamp(motion.HorizontalSpeed / CalibratedWalkSpeed, 0f, 1f);
            targetLean = Math.Clamp(motion.TurnAngularVelocity * 0.045f * speedScale, -MaxTurnLeanRadians, MaxTurnLeanRadians);
        }
        float leanT = dt > 0f ? (1f - MathF.Exp(-dt * 10.0f)) : 1f;
        _smoothedTurnLeanRadians = Math.Clamp(_smoothedTurnLeanRadians + (targetLean - _smoothedTurnLeanRadians) * leanT, -MaxTurnLeanRadians, MaxTurnLeanRadians);
        if (MathF.Abs(_smoothedTurnLeanRadians) < 1e-4f && MathF.Abs(targetLean) < 1e-4f)
        {
            _smoothedTurnLeanRadians = 0f;
        }

        // 6. Build forward kinematics local & character-space world matrices (including subtle turn lean)
        BuildHierarchyFromLocalTrs(_smoothedTurnLeanRadians);

        // 7. Apply analytical Two-Bone Leg & Foot IK + Pelvis Vertical Drop + Surface Normal Tilt
        if (EnableFootIk && _asset.IsSkinned && _asset.HumanoidRig.HasValidLegs)
        {
            ApplyAnalyticalFootIk(dt, in motion, colliderIndex, colliderFilter);
        }
        else
        {
            _lastIkTelemetry = default;
        }

        // 8. Compute GPU matrix palette (IBM * WorldMat) and pack into flat OpenGL uniform buffer
        ComputeSkinMatricesAndUniforms();
    }

    public void GetSolvedFootWorldPositions(
        in Matrix4x4 avatarWorldMatrix,
        out Vector3? leftFootWorld,
        out Vector3? rightFootWorld)
    {
        leftFootWorld = null;
        rightFootWorld = null;
        if (_asset.IsDisposed || !_asset.IsSkinned || !_asset.HumanoidRig.HasValidLegs)
        {
            return;
        }

        var rig = _asset.HumanoidRig;
        var effectiveWorld = _asset.LocalNormalizationMatrix * avatarWorldMatrix;
        if ((uint)rig.LeftFootJoint < (uint)_jointCount)
        {
            leftFootWorld = Vector3.Transform(_worldMats[rig.LeftFootJoint].Translation, effectiveWorld);
        }
        if ((uint)rig.RightFootJoint < (uint)_jointCount)
        {
            rightFootWorld = Vector3.Transform(_worldMats[rig.RightFootJoint].Translation, effectiveWorld);
        }
    }

    private WalkLocomotionState ResolveDesiredLocomotionState(float dt, in WalkCharacterMotionInput motion)
    {
        if (motion.JustJumped || (!motion.IsGrounded && (motion.VerticalSpeed > 0.35f || motion.VerticalSpeed < -1.25f || _currentState == WalkLocomotionState.Jump)))
        {
            _blockedMoveTimer = 0f;
            return WalkLocomotionState.Jump;
        }

        if (_currentState == WalkLocomotionState.Jump && _clipJump != null && _activeClip == _clipJump)
        {
            if (!motion.IsGrounded)
            {
                _blockedMoveTimer = 0f;
                return WalkLocomotionState.Jump;
            }
            // Allow brisk landing compression to finish when stationary, but exit immediately when pressing movement keys.
            if (!motion.HasMoveIntent && _activeTime < _clipJump.DurationSeconds - 0.04f)
            {
                _blockedMoveTimer = 0f;
                return WalkLocomotionState.Jump;
            }
        }

        // Intent-driven stop: the instant movement input is released on ground, begin transitioning straight to Idle
        // (overlapping physical deceleration with the stop animation instead of waiting for velocity to hit zero).
        if (!motion.HasMoveIntent)
        {
            _blockedMoveTimer = 0f;
            return WalkLocomotionState.Idle;
        }

        float speed = motion.HorizontalSpeed;
        if (_currentState is WalkLocomotionState.Walk or WalkLocomotionState.Run)
        {
            if (speed < WallBlockedSpeedThreshold)
            {
                _blockedMoveTimer += dt;
                if (_blockedMoveTimer >= WallBlockedGraceSeconds)
                {
                    return WalkLocomotionState.Idle;
                }
            }
            else
            {
                _blockedMoveTimer = 0f;
            }

            return motion.IsSprinting ? WalkLocomotionState.Run : WalkLocomotionState.Walk;
        }

        _blockedMoveTimer = 0f;
        if (speed >= WalkIntentEnterSpeedThreshold)
        {
            return motion.IsSprinting ? WalkLocomotionState.Run : WalkLocomotionState.Walk;
        }

        return WalkLocomotionState.Idle;
    }

    private void UpdateStateMachineTransitions(WalkLocomotionState desired, in WalkCharacterMotionInput motion)
    {
        // Immediate Jump entry (never delay jump responsiveness!)
        if (desired == WalkLocomotionState.Jump && _currentState != WalkLocomotionState.Jump)
        {
            if (_clipJump != null)
            {
                bool wasMoving = _currentState is WalkLocomotionState.Walk or WalkLocomotionState.Run;
                StartClip(_clipJump, loop: false, isBridge: false, targetState: WalkLocomotionState.Jump, crossfadeSeconds: 0.08f);
                if (wasMoving)
                {
                    _activeTime = 0.14f;
                }
                _currentState = WalkLocomotionState.Jump;
                return;
            }
        }

        // Exiting Jump upon landing with movement intent or completion
        if (_currentState == WalkLocomotionState.Jump && desired != WalkLocomotionState.Jump)
        {
            _currentState = desired;
            var targetClip = ResolveLoopClip(desired);
            if (desired == WalkLocomotionState.Idle)
            {
                if (targetClip != null)
                {
                    StartClip(targetClip, loop: true, isBridge: false, targetState: WalkLocomotionState.Idle, crossfadeSeconds: 0.10f);
                }
                return;
            }

            var bridge = desired == WalkLocomotionState.Run ? _clipIdleToRun : _clipIdleToWalk;
            if (bridge != null && motion.HorizontalSpeed < 1.2f)
            {
                StartClip(bridge, loop: false, isBridge: true, targetState: desired, crossfadeSeconds: 0.10f);
            }
            else if (targetClip != null)
            {
                StartClip(targetClip, loop: true, isBridge: false, targetState: desired, crossfadeSeconds: 0.10f);
            }
            return;
        }

        if (desired == _currentState && (!_activeIsBridge || desired == _activeTargetState))
        {
            return;
        }

        // Interrupting an active bridge: never chain two bridges back-to-back.
        // Interrupting Walk_to_Idle / Run_to_Idle on movement resume crossfades briskly (0.09s) into Walk/Run.
        if (_activeIsBridge)
        {
            bool interruptingStopBridge = _activeTargetState == WalkLocomotionState.Idle
                && desired is WalkLocomotionState.Walk or WalkLocomotionState.Run;
            _currentState = desired;
            var loopClip = ResolveLoopClip(desired);
            if (loopClip != null)
            {
                float fade = interruptingStopBridge ? 0.09f : (desired == WalkLocomotionState.Idle ? 0.12f : 0.10f);
                StartClip(loopClip, loop: true, isBridge: false, targetState: desired, crossfadeSeconds: fade);
            }
            return;
        }

        // Direct ground-to-ground locomotion transitions (Idle <-> Walk <-> Run)
        WalkLocomotionState previousState = _currentState;
        _currentState = desired;

        if (desired == WalkLocomotionState.Idle)
        {
            if (previousState == WalkLocomotionState.Run)
            {
                // Go straight Run -> Run_to_Idle -> Idle (never Run -> Run_to_Walk -> Walk_to_Idle),
                // or crisp 0.14s crossfade into Idle when already decelerated slowly.
                if (_clipRunToIdle != null && motion.HorizontalSpeed >= RunStopBridgeMinSpeed)
                {
                    StartClip(_clipRunToIdle, loop: false, isBridge: true, targetState: WalkLocomotionState.Idle, crossfadeSeconds: 0.07f);
                }
                else if (_clipIdle != null)
                {
                    StartClip(_clipIdle, loop: true, isBridge: false, targetState: WalkLocomotionState.Idle, crossfadeSeconds: 0.14f);
                }
                return;
            }

            if (previousState == WalkLocomotionState.Walk)
            {
                if (_clipWalkToIdle != null && motion.HorizontalSpeed >= WalkStopBridgeMinSpeed)
                {
                    StartClip(_clipWalkToIdle, loop: false, isBridge: true, targetState: WalkLocomotionState.Idle, crossfadeSeconds: 0.07f);
                }
                else if (_clipIdle != null)
                {
                    StartClip(_clipIdle, loop: true, isBridge: false, targetState: WalkLocomotionState.Idle, crossfadeSeconds: 0.12f);
                }
                return;
            }

            if (_clipIdle != null)
            {
                StartClip(_clipIdle, loop: true, isBridge: false, targetState: WalkLocomotionState.Idle, crossfadeSeconds: 0.12f);
            }
            return;
        }

        var matchedBridge = ResolveBridgeClip(previousState, desired);
        if (matchedBridge != null)
        {
            StartClip(matchedBridge, loop: false, isBridge: true, targetState: desired, crossfadeSeconds: 0.08f);
        }
        else
        {
            var loopClip = ResolveLoopClip(desired);
            if (loopClip != null)
            {
                StartClip(loopClip, loop: true, isBridge: false, targetState: desired, crossfadeSeconds: 0.10f);
            }
        }
    }

    private void AdvanceClipPlayback(float dt, in WalkCharacterMotionInput motion)
    {
        if (_activeClip == null)
        {
            return;
        }

        float dur = _activeClip.DurationSeconds;
        if (dur <= 1e-4f)
        {
            _activeTime = 0f;
            return;
        }

        float rate = 1f;
        if (_activeClip == _clipWalk)
        {
            rate = Math.Clamp(motion.HorizontalSpeed / CalibratedWalkSpeed, 0.72f, 1.22f);
        }
        else if (_activeClip == _clipRun)
        {
            rate = Math.Clamp(motion.HorizontalSpeed / CalibratedRunSpeed, 0.80f, 1.18f);
        }
        else if (_activeIsBridge)
        {
            rate = ResolveBridgePlaybackRate(_activeClip);
        }
        else if (_activeClip == _clipJump)
        {
            if (!motion.IsGrounded)
            {
                if (_activeTime < JumpAirborneHoldStart)
                {
                    rate = 1.25f;
                }
                else if (_activeTime < JumpAirborneHoldEnd)
                {
                    rate = 0.28f;
                }
                else
                {
                    rate = 0.05f;
                }
            }
            else
            {
                if (motion.JustLanded && _activeTime < JumpLandingStart)
                {
                    _activeTime = JumpLandingStart;
                }
                rate = 1.65f;
            }
        }

        _activeTime += dt * rate;

        if (_activeLoop)
        {
            _activeTime %= dur;
            if (_activeTime < 0f) _activeTime += dur;
        }
        else if (_activeTime >= dur)
        {
            if (_activeIsBridge)
            {
                // Seamless handoff from matched bridge end -> target loop start (0.04 deg boundary continuity)
                var targetLoop = ResolveLoopClip(_activeTargetState);
                if (targetLoop != null)
                {
                    float overflow = _activeTime - dur;
                    _activeClip = targetLoop;
                    _activeLoop = true;
                    _activeIsBridge = false;
                    _activeTime = targetLoop.DurationSeconds > 1e-4f ? overflow % targetLoop.DurationSeconds : 0f;
                    _isBlending = false;
                    _blendFromJump = false;
                    _blendDuration = 0f;
                }
                else
                {
                    _activeTime = dur;
                }
            }
            else if (_activeClip == _clipJump && motion.IsGrounded)
            {
                _currentState = WalkLocomotionState.Idle;
                var idle = _clipIdle;
                if (idle != null)
                {
                    StartClip(idle, loop: true, isBridge: false, targetState: WalkLocomotionState.Idle, crossfadeSeconds: 0.06f);
                }
            }
            else
            {
                _activeTime = dur;
            }
        }
    }

    private float ResolveBridgePlaybackRate(WalkCharacterAnimationClip clip)
    {
        if (clip == _clipWalkToIdle) return WalkToIdleBridgeRate;
        if (clip == _clipRunToIdle) return RunToIdleBridgeRate;
        if (clip == _clipIdleToWalk) return IdleToWalkBridgeRate;
        if (clip == _clipIdleToRun) return IdleToRunBridgeRate;
        if (clip == _clipWalkToRun || clip == _clipRunToWalk) return WalkRunSwitchBridgeRate;
        return 1.25f;
    }

    private void StartClip(
        WalkCharacterAnimationClip clip,
        bool loop,
        bool isBridge,
        WalkLocomotionState targetState,
        float crossfadeSeconds)
    {
        if (_activeClip != null && crossfadeSeconds > 1e-4f)
        {
            if (!_hasPoseSnapshot)
            {
                SampleLocalTrs(_activeClip, _activeTime, _activeLoop, _lastPosePos, _lastPoseRot, _lastPoseScale);
                _hasPoseSnapshot = true;
            }

            Array.Copy(_lastPosePos, _prevPos, _jointCount);
            Array.Copy(_lastPoseRot, _prevRot, _jointCount);
            Array.Copy(_lastPoseScale, _prevScale, _jointCount);
            _isBlending = true;
            _blendFromJump = _activeClip == _clipJump;
            _blendElapsed = 0f;
            _blendDuration = crossfadeSeconds;
        }
        else
        {
            _isBlending = false;
            _blendFromJump = false;
            _blendElapsed = 0f;
            _blendDuration = 0f;
        }

        _activeClip = clip;
        _activeTime = 0f;
        _activeLoop = loop;
        _activeIsBridge = isBridge;
        _activeTargetState = targetState;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SnapshotCurrentPoseToLast()
    {
        Array.Copy(_curPos, _lastPosePos, _jointCount);
        Array.Copy(_curRot, _lastPoseRot, _jointCount);
        Array.Copy(_curScale, _lastPoseScale, _jointCount);
        _hasPoseSnapshot = true;
    }

    private WalkCharacterAnimationClip? ResolveLoopClip(WalkLocomotionState state) => state switch
    {
        WalkLocomotionState.Walk => _clipWalk ?? _clipIdle,
        WalkLocomotionState.Run => _clipRun ?? _clipWalk ?? _clipIdle,
        WalkLocomotionState.Jump => _clipJump ?? _clipIdle,
        _ => _clipIdle
    };

    private WalkCharacterAnimationClip? ResolveBridgeClip(WalkLocomotionState from, WalkLocomotionState to) => (from, to) switch
    {
        (WalkLocomotionState.Idle, WalkLocomotionState.Walk) => _clipIdleToWalk,
        (WalkLocomotionState.Walk, WalkLocomotionState.Idle) => _clipWalkToIdle,
        (WalkLocomotionState.Idle, WalkLocomotionState.Run) => _clipIdleToRun,
        (WalkLocomotionState.Run, WalkLocomotionState.Idle) => _clipRunToIdle,
        (WalkLocomotionState.Walk, WalkLocomotionState.Run) => _clipWalkToRun,
        (WalkLocomotionState.Run, WalkLocomotionState.Walk) => _clipRunToWalk,
        _ => null
    };

    private void SampleLocalTrs(
        WalkCharacterAnimationClip? clip,
        float time,
        bool loop,
        Vector3[] dstPos,
        Quaternion[] dstRot,
        Vector3[] dstScale)
    {
        var restT = _asset.RestTranslations;
        var restR = _asset.RestRotations;
        var restS = _asset.RestScales;

        if (clip == null)
        {
            for (int j = 0; j < _jointCount; j++)
            {
                dstPos[j] = restT[j];
                dstRot[j] = restR[j];
                dstScale[j] = restS[j];
            }
            return;
        }

        float dur = clip.DurationSeconds;
        float t = dur > 1e-4f
            ? (loop ? ((time % dur) + dur) % dur : Math.Clamp(time, 0f, dur))
            : 0f;

        var tracks = clip.TracksByJoint;
        for (int j = 0; j < _jointCount; j++)
        {
            var tr = tracks[j];
            if (tr == null)
            {
                dstPos[j] = restT[j];
                dstRot[j] = restR[j];
                dstScale[j] = restS[j];
                continue;
            }

            dstPos[j] = tr.TranslationTimes != null && tr.Translations != null
                ? SampleVec3(tr.TranslationTimes, tr.Translations, t)
                : restT[j];
            dstRot[j] = tr.RotationTimes != null && tr.Rotations != null
                ? SampleQuat(tr.RotationTimes, tr.Rotations, t)
                : restR[j];
            dstScale[j] = tr.ScaleTimes != null && tr.Scales != null
                ? SampleVec3(tr.ScaleTimes, tr.Scales, t)
                : restS[j];
        }
    }

    private void BuildHierarchyFromLocalTrs(float turnLeanRadians = 0f)
    {
        var parents = _asset.JointParents;
        var order = _asset.JointEvaluationOrder;
        var rig = _asset.HumanoidRig;
        bool applyLean = _asset.IsSkinned && MathF.Abs(turnLeanRadians) > 1e-4f
            && (rig.PelvisJoint >= 0 || rig.SpineJoint >= 0);

        Quaternion pelvisLeanQ = Quaternion.Identity;
        Quaternion spineLeanQ = Quaternion.Identity;
        int pelvisJoint = -1;
        int spineJoint = -1;
        if (applyLean)
        {
            float clampedLean = Math.Clamp(turnLeanRadians, -MaxTurnLeanRadians, MaxTurnLeanRadians);
            if (rig.PelvisJoint >= 0 && rig.SpineJoint >= 0)
            {
                pelvisJoint = rig.PelvisJoint;
                spineJoint = rig.SpineJoint;
                pelvisLeanQ = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -clampedLean * 0.35f);
                spineLeanQ = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -clampedLean * 0.65f);
            }
            else if (rig.SpineJoint >= 0)
            {
                spineJoint = rig.SpineJoint;
                spineLeanQ = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -clampedLean);
            }
            else if (rig.PelvisJoint >= 0)
            {
                pelvisJoint = rig.PelvisJoint;
                pelvisLeanQ = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -clampedLean);
            }
        }

        for (int i = 0; i < _jointCount; i++)
        {
            int j = order[i];
            var local = Matrix4x4.CreateScale(_curScale[j])
                * Matrix4x4.CreateFromQuaternion(_curRot[j])
                * Matrix4x4.CreateTranslation(_curPos[j]);
            _localMats[j] = local;
            int p = parents[j];
            var world = p >= 0 ? local * _worldMats[p] : local;
            if (applyLean)
            {
                if (j == pelvisJoint)
                {
                    world = RotateMatrixAroundPivot(world, world.Translation, pelvisLeanQ);
                }
                else if (j == spineJoint)
                {
                    world = RotateMatrixAroundPivot(world, world.Translation, spineLeanQ);
                }
            }
            _worldMats[j] = world;
        }
    }

    private void ApplyAnalyticalFootIk(
        float dt,
        in WalkCharacterMotionInput motion,
        Scene3DColliderIndex? colliderIndex,
        ColliderQueryFilter colliderFilter)
    {
        var rig = _asset.HumanoidRig;

        // Smoothly fade overall Foot IK in when grounded and out when airborne
        bool allowIk = motion.IsGrounded && !motion.IsOnTooSteepSlope && colliderIndex is { HasAnyColliders: true };
        float targetBlend = allowIk ? 1f : 0f;
        float blendRate = allowIk ? 14f : 22f;
        float blendT = dt > 0f ? (1f - MathF.Exp(-dt * blendRate)) : 1f;
        _groundedIkBlend += (targetBlend - _groundedIkBlend) * blendT;
        if (_groundedIkBlend < 0.002f)
        {
            _groundedIkBlend = 0f;
            _smoothedPelvisOffsetY = 0f;
            _smoothedLeftFootOffsetY = 0f;
            _smoothedRightFootOffsetY = 0f;
            _smoothedLeftNormal = Vector3.UnitY;
            _smoothedRightNormal = Vector3.UnitY;
            _lastIkTelemetry = default;
            return;
        }

        var effectiveAvatarWorld = _asset.LocalNormalizationMatrix * motion.AvatarWorldMatrix;
        if (!Matrix4x4.Invert(effectiveAvatarWorld, out var invAvatarWorld))
        {
            return;
        }

        float normScale = _asset.NormalizationScale > 1e-4f ? _asset.NormalizationScale : 1f;
        float cosSlope = float.IsFinite(motion.SlopeLimitCos) ? Math.Clamp(motion.SlopeLimitCos, 0.25f, 0.99f) : 0.5735f;
        float smoothT = dt > 0f ? (1f - MathF.Exp(-dt * 18f)) : 1f;

        // Compute stride-aware per-foot plant weights from animated foot clearance above ground
        Vector3 lAnkleAnim = _worldMats[rig.LeftFootJoint].Translation;
        Vector3 rAnkleAnim = _worldMats[rig.RightFootJoint].Translation;
        float lPlant = ComputeFootPlantWeight(lAnkleAnim.Y - rig.LeftFootRestAnkleHeight) * _groundedIkBlend;
        float rPlant = ComputeFootPlantWeight(rAnkleAnim.Y - rig.RightFootRestAnkleHeight) * _groundedIkBlend;

        // Probe ground beneath both feet in world space
        bool lHit = ProbeFootGround(
            colliderIndex,
            colliderFilter,
            effectiveAvatarWorld,
            invAvatarWorld,
            motion.AvatarWorldMatrix.Translation.Y,
            normScale,
            lAnkleAnim,
            cosSlope,
            out float rawLeftOffsetY,
            out Vector3 rawLeftNormalLocal);
        bool rHit = ProbeFootGround(
            colliderIndex,
            colliderFilter,
            effectiveAvatarWorld,
            invAvatarWorld,
            motion.AvatarWorldMatrix.Translation.Y,
            normScale,
            rAnkleAnim,
            cosSlope,
            out float rawRightOffsetY,
            out Vector3 rawRightNormalLocal);

        float targetLeftY = lHit ? rawLeftOffsetY : 0f;
        float targetRightY = rHit ? rawRightOffsetY : 0f;
        Vector3 targetLeftN = lHit ? rawLeftNormalLocal : Vector3.UnitY;
        Vector3 targetRightN = rHit ? rawRightNormalLocal : Vector3.UnitY;

        _smoothedLeftFootOffsetY += (targetLeftY - _smoothedLeftFootOffsetY) * smoothT;
        _smoothedRightFootOffsetY += (targetRightY - _smoothedRightFootOffsetY) * smoothT;
        _smoothedLeftNormal = NormalizeSafe(Vector3.Lerp(_smoothedLeftNormal, targetLeftN, smoothT), Vector3.UnitY);
        _smoothedRightNormal = NormalizeSafe(Vector3.Lerp(_smoothedRightNormal, targetRightN, smoothT), Vector3.UnitY);

        // Pelvis vertical drop: lower hips to the lower planted foot so neither leg hyperextends on stairs or slopes
        float desiredPelvisY = 0f;
        if (lHit && rHit)
        {
            desiredPelvisY = MathF.Min(_smoothedLeftFootOffsetY, _smoothedRightFootOffsetY);
        }
        else if (lHit)
        {
            desiredPelvisY = _smoothedLeftFootOffsetY;
        }
        else if (rHit)
        {
            desiredPelvisY = _smoothedRightFootOffsetY;
        }

        desiredPelvisY = Math.Clamp(desiredPelvisY, MaxPelvisDropY, MaxPelvisLiftY) * _groundedIkBlend;
        _smoothedPelvisOffsetY += (desiredPelvisY - _smoothedPelvisOffsetY) * smoothT;

        if (MathF.Abs(_smoothedPelvisOffsetY) > 1e-4f && _pelvisShiftJoint >= 0)
        {
            ApplyPelvisVerticalShiftToWorldHierarchy(_smoothedPelvisOffsetY);
        }

        // Solve analytical two-bone IK for each leg independently
        if (lPlant > 0.005f && lHit)
        {
            SolveTwoBoneLegIk(
                rig.LeftThighJoint,
                rig.LeftShinJoint,
                rig.LeftFootJoint,
                rig.LeftToeJoint,
                rig.LeftFootRestAnkleHeight,
                _smoothedLeftFootOffsetY,
                _smoothedLeftNormal,
                lPlant);
        }

        if (rPlant > 0.005f && rHit)
        {
            SolveTwoBoneLegIk(
                rig.RightThighJoint,
                rig.RightShinJoint,
                rig.RightFootJoint,
                rig.RightToeJoint,
                rig.RightFootRestAnkleHeight,
                _smoothedRightFootOffsetY,
                _smoothedRightNormal,
                rPlant);
        }

        _lastIkTelemetry = new WalkFootIkTelemetry(
            _smoothedPelvisOffsetY,
            _smoothedLeftFootOffsetY,
            _smoothedRightFootOffsetY,
            lPlant,
            rPlant,
            lHit,
            rHit,
            _smoothedLeftNormal,
            _smoothedRightNormal);
    }

    private static bool ProbeFootGround(
        Scene3DColliderIndex? index,
        ColliderQueryFilter filter,
        in Matrix4x4 effectiveAvatarWorld,
        in Matrix4x4 invAvatarWorld,
        float baseFeetWorldY,
        float normalizationScale,
        Vector3 footLocalPos,
        float cosSlopeLimit,
        out float localSoleOffsetY,
        out Vector3 localGroundNormal)
    {
        localSoleOffsetY = 0f;
        localGroundNormal = Vector3.UnitY;

        if (index == null || !index.HasAnyColliders)
        {
            return false;
        }

        var footWorld = Vector3.Transform(footLocalPos, effectiveAvatarWorld);
        var rayOrigin = new Vector3(footWorld.X, baseFeetWorldY + FootProbeUp, footWorld.Z);
        float maxDist = FootProbeUp + FootProbeDown;

        if (!index.Raycast(rayOrigin, -Vector3.UnitY, maxDist, out var hit, filter))
        {
            return false;
        }

        if (hit.Normal.Y < cosSlopeLimit)
        {
            return false;
        }

        float deltaY = (hit.Point.Y - baseFeetWorldY) / normalizationScale;
        localSoleOffsetY = Math.Clamp(deltaY, -MaxFootOffsetY, MaxFootOffsetY);
        localGroundNormal = NormalizeSafe(Vector3.TransformNormal(hit.Normal, invAvatarWorld), Vector3.UnitY);
        return true;
    }

    private void SolveTwoBoneLegIk(
        int thighJoint,
        int shinJoint,
        int footJoint,
        int toeJoint,
        float restAnkleHeight,
        float targetSoleOffsetY,
        Vector3 localGroundNormal,
        float weight)
    {
        Vector3 hipPos = _worldMats[thighJoint].Translation;
        Vector3 kneePos = _worldMats[shinJoint].Translation;
        Vector3 anklePos = _worldMats[footJoint].Translation;

        float l1 = Vector3.Distance(hipPos, kneePos);
        float l2 = Vector3.Distance(kneePos, anklePos);
        if (l1 < 0.02f || l2 < 0.02f)
        {
            return;
        }

        // Preserve animated foot lift clearance above target sole ground
        float animClearance = MathF.Max(0f, (anklePos.Y - _smoothedPelvisOffsetY) - restAnkleHeight);
        float desiredAnkleY = targetSoleOffsetY + restAnkleHeight + animClearance;
        var targetAnkle = new Vector3(
            anklePos.X,
            anklePos.Y + (desiredAnkleY - anklePos.Y) * weight,
            anklePos.Z);

        var hipToTarget = targetAnkle - hipPos;
        float rawDist = hipToTarget.Length();
        if (rawDist < 1e-4f)
        {
            return;
        }

        float minReach = MathF.Abs(l1 - l2) + 0.01f;
        float maxReach = (l1 + l2) * 0.992f;
        float clampedDist = Math.Clamp(rawDist, minReach, maxReach);
        Vector3 dir = hipToTarget / rawDist;
        targetAnkle = hipPos + dir * clampedDist;

        // Law of cosines for upper-leg bend angle at the hip
        float cosAlpha = Math.Clamp((l1 * l1 + clampedDist * clampedDist - l2 * l2) / (2f * l1 * clampedDist), -1f, 1f);
        float sinAlpha = MathF.Sqrt(MathF.Max(0f, 1f - cosAlpha * cosAlpha));

        // Anatomical knee bend pole: combine current animated bend plane with character +Z forward hint
        Vector3 hipToAnkleCur = anklePos - hipPos;
        Vector3 kneeProj = Vector3.Zero;
        float curLenSq = hipToAnkleCur.LengthSquared();
        if (curLenSq > 1e-6f)
        {
            Vector3 hipToKnee = kneePos - hipPos;
            kneeProj = hipToKnee - hipToAnkleCur * (Vector3.Dot(hipToKnee, hipToAnkleCur) / curLenSq);
        }

        // Bias gently toward local +Z (anatomical forward knee direction) so straight legs never snap backward
        Vector3 poleHint = kneeProj * 2.5f + Vector3.UnitZ * 0.35f;
        Vector3 bendAxis = poleHint - dir * Vector3.Dot(poleHint, dir);
        if (bendAxis.LengthSquared() < 1e-6f)
        {
            bendAxis = Vector3.UnitZ - dir * Vector3.Dot(Vector3.UnitZ, dir);
        }
        bendAxis = NormalizeSafe(bendAxis, Vector3.UnitZ);

        Vector3 targetKnee = hipPos + dir * (l1 * cosAlpha) + bendAxis * (l1 * sinAlpha);

        // 1. Rotate thigh world matrix around hipPos so shin moves to targetKnee
        Vector3 curThighDir = NormalizeSafe(kneePos - hipPos, -Vector3.UnitY);
        Vector3 newThighDir = NormalizeSafe(targetKnee - hipPos, -Vector3.UnitY);
        Quaternion deltaThigh = FromToRotation(curThighDir, newThighDir);
        _worldMats[thighJoint] = RotateMatrixAroundPivot(_worldMats[thighJoint], hipPos, deltaThigh);
        _worldMats[shinJoint] = _localMats[shinJoint] * _worldMats[thighJoint];

        // 2. Rotate shin world matrix around new kneePos so ankle moves to targetAnkle
        Vector3 solvedKneePos = _worldMats[shinJoint].Translation;
        _worldMats[footJoint] = _localMats[footJoint] * _worldMats[shinJoint];
        Vector3 intermediateAnkle = _worldMats[footJoint].Translation;

        Vector3 curShinDir = NormalizeSafe(intermediateAnkle - solvedKneePos, -Vector3.UnitY);
        Vector3 newShinDir = NormalizeSafe(targetAnkle - solvedKneePos, -Vector3.UnitY);
        Quaternion deltaShin = FromToRotation(curShinDir, newShinDir);
        _worldMats[shinJoint] = RotateMatrixAroundPivot(_worldMats[shinJoint], solvedKneePos, deltaShin);
        _worldMats[footJoint] = _localMats[footJoint] * _worldMats[shinJoint];

        // 3. Align foot sole orientation to sloped ground surface normal (clamped to +/-35 deg)
        Vector3 solvedAnklePos = _worldMats[footJoint].Translation;
        Quaternion fullTilt = FromToRotationClamped(Vector3.UnitY, localGroundNormal, MaxFootTiltRadians);
        Quaternion weightedTilt = Quaternion.Slerp(Quaternion.Identity, fullTilt, weight);
        _worldMats[footJoint] = RotateMatrixAroundPivot(_worldMats[footJoint], solvedAnklePos, weightedTilt);

        // 4. Propagate solved foot transform cleanly to child toe bone
        if (toeJoint >= 0 && toeJoint < _jointCount)
        {
            _worldMats[toeJoint] = _localMats[toeJoint] * _worldMats[footJoint];
        }
    }

    private void ApplyPelvisVerticalShiftToWorldHierarchy(float offsetY)
    {
        int shiftJoint = _pelvisShiftJoint;
        int shiftParent = _asset.JointParents[shiftJoint];
        if (shiftParent >= 0 && Matrix4x4.Invert(_worldMats[shiftParent], out var invShiftParent))
        {
            Vector3 localShift = Vector3.TransformNormal(new Vector3(0f, offsetY, 0f), invShiftParent);
            _curPos[shiftJoint] += localShift;
            _localMats[shiftJoint].M41 += localShift.X;
            _localMats[shiftJoint].M42 += localShift.Y;
            _localMats[shiftJoint].M43 += localShift.Z;
        }
        else
        {
            _curPos[shiftJoint] = new Vector3(
                _curPos[shiftJoint].X,
                _curPos[shiftJoint].Y + offsetY,
                _curPos[shiftJoint].Z);
            _localMats[shiftJoint].M42 += offsetY;
        }

        // Translating shiftJoint by (0, offsetY, 0) in world space translates every descendant's world matrix
        // by (0, offsetY, 0) identically (including around-pivot turn lean on pelvis/spine, because
        // RotateMatrixAroundPivot rotates around each joint's own world translation).
        var subtree = _pelvisShiftSubtreeJoints;
        for (int i = 0; i < subtree.Length; i++)
        {
            _worldMats[subtree[i]].M42 += offsetY;
        }
    }

    private static int[] BuildSubtreeJointIndices(ReadOnlySpan<int> parents, ReadOnlySpan<int> evaluationOrder, int rootJoint)
    {
        if (rootJoint < 0 || rootJoint >= parents.Length)
        {
            return Array.Empty<int>();
        }

        var inSubtree = new bool[parents.Length];
        inSubtree[rootJoint] = true;
        int count = 1;
        for (int i = 0; i < evaluationOrder.Length; i++)
        {
            int j = evaluationOrder[i];
            if (j == rootJoint)
            {
                continue;
            }

            int p = parents[j];
            if (p >= 0 && inSubtree[p])
            {
                inSubtree[j] = true;
                count++;
            }
        }

        var result = new int[count];
        int dst = 0;
        for (int i = 0; i < evaluationOrder.Length; i++)
        {
            int j = evaluationOrder[i];
            if (inSubtree[j])
            {
                result[dst++] = j;
            }
        }
        return result;
    }

    private void ComputeSkinMatricesAndUniforms()
    {
        var ibms = _asset.InverseBindMatrices;
        for (int j = 0; j < _jointCount; j++)
        {
            _skinMats[j] = ibms[j] * _worldMats[j];
        }
        _glUniformsDirty = true;
    }

    private void PackGlUniformFloats()
    {
        for (int j = 0; j < _jointCount; j++)
        {
            var m = _skinMats[j];
            int o = j * 16;
            _glUniformFloats[o + 0] = m.M11;
            _glUniformFloats[o + 1] = m.M12;
            _glUniformFloats[o + 2] = m.M13;
            _glUniformFloats[o + 3] = m.M14;
            _glUniformFloats[o + 4] = m.M21;
            _glUniformFloats[o + 5] = m.M22;
            _glUniformFloats[o + 6] = m.M23;
            _glUniformFloats[o + 7] = m.M24;
            _glUniformFloats[o + 8] = m.M31;
            _glUniformFloats[o + 9] = m.M32;
            _glUniformFloats[o + 10] = m.M33;
            _glUniformFloats[o + 11] = m.M34;
            _glUniformFloats[o + 12] = m.M41;
            _glUniformFloats[o + 13] = m.M42;
            _glUniformFloats[o + 14] = m.M43;
            _glUniformFloats[o + 15] = m.M44;
        }
        _glUniformsDirty = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Matrix4x4 RotateMatrixAroundPivot(in Matrix4x4 m, Vector3 pivot, Quaternion q)
    {
        return Matrix4x4.CreateTranslation(-pivot)
            * Matrix4x4.CreateFromQuaternion(q)
            * Matrix4x4.CreateTranslation(pivot)
            is var pivotRot
            ? m * pivotRot
            : m;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float ComputeFootPlantWeight(float clearanceAboveGround)
    {
        if (clearanceAboveGround <= PlantFullClearance) return 1f;
        if (clearanceAboveGround >= PlantZeroClearance) return 0f;
        float t = (clearanceAboveGround - PlantFullClearance) / (PlantZeroClearance - PlantFullClearance);
        return 1f - SmoothStep01(t);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SmoothStep01(float x)
    {
        x = Math.Clamp(x, 0f, 1f);
        return x * x * (3f - 2f * x);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector3 NormalizeSafe(Vector3 v, Vector3 fallback)
    {
        float lenSq = v.LengthSquared();
        return lenSq > 1e-10f ? v / MathF.Sqrt(lenSq) : fallback;
    }

    private static Quaternion FromToRotation(Vector3 fromUnit, Vector3 toUnit)
    {
        float dot = Math.Clamp(Vector3.Dot(fromUnit, toUnit), -1f, 1f);
        if (dot > 0.99999f)
        {
            return Quaternion.Identity;
        }

        if (dot < -0.99999f)
        {
            Vector3 ortho = MathF.Abs(fromUnit.X) < 0.9f ? Vector3.UnitX : Vector3.UnitZ;
            Vector3 axis = NormalizeSafe(Vector3.Cross(fromUnit, ortho), Vector3.UnitX);
            return Quaternion.CreateFromAxisAngle(axis, MathF.PI);
        }

        Vector3 cross = Vector3.Cross(fromUnit, toUnit);
        return Quaternion.Normalize(new Quaternion(cross.X, cross.Y, cross.Z, 1f + dot));
    }

    private static Quaternion FromToRotationClamped(Vector3 fromUnit, Vector3 toUnit, float maxAngleRadians)
    {
        float dot = Math.Clamp(Vector3.Dot(fromUnit, toUnit), -1f, 1f);
        float angle = MathF.Acos(dot);
        if (angle < 1e-4f)
        {
            return Quaternion.Identity;
        }

        Vector3 cross = Vector3.Cross(fromUnit, toUnit);
        if (cross.LengthSquared() < 1e-10f)
        {
            return Quaternion.Identity;
        }

        Vector3 axis = Vector3.Normalize(cross);
        return Quaternion.CreateFromAxisAngle(axis, MathF.Min(angle, maxAngleRadians));
    }

    private static int FindKeyframeInterval(float[] times, float t, out float alpha)
    {
        int n = times.Length;
        if (n <= 1 || t <= times[0])
        {
            alpha = 0f;
            return 0;
        }

        if (t >= times[n - 1])
        {
            alpha = 1f;
            return n - 2;
        }

        int lo = 0;
        int hi = n - 1;
        while (lo + 1 < hi)
        {
            int mid = (lo + hi) >> 1;
            if (times[mid] <= t) lo = mid;
            else hi = mid;
        }

        float dt = times[hi] - times[lo];
        alpha = dt > 1e-6f ? Math.Clamp((t - times[lo]) / dt, 0f, 1f) : 0f;
        return lo;
    }

    private static Vector3 SampleVec3(float[] times, Vector3[] values, float t)
    {
        if (values.Length == 1) return values[0];
        int i = FindKeyframeInterval(times, t, out float a);
        int j = Math.Min(i + 1, values.Length - 1);
        return Vector3.Lerp(values[i], values[j], a);
    }

    private static Quaternion SampleQuat(float[] times, Quaternion[] values, float t)
    {
        if (values.Length == 1) return values[0];
        int i = FindKeyframeInterval(times, t, out float a);
        int j = Math.Min(i + 1, values.Length - 1);
        return Quaternion.Slerp(values[i], values[j], a);
    }
}
