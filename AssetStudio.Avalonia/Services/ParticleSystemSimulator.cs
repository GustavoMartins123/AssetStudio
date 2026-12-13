#nullable enable
using System;

namespace AssetStudio.Avalonia.Services;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

public struct SimulatedParticle
{
    public Vector3 Position;
    public Vector3 Velocity;
    public Vector3 EffectiveVelocity;
    public Vector3 BaseSize;
    public Vector3 Size;
    public float RotationXRad;
    public float RotationYRad;
    public float RotationZRad;
    public float Age;
    public float Lifetime;
    public Vector4 StartColor;
    public Vector4 CurrentColor;
    public float ColorRand;
    public float SizeRand;
    public float RotRand;
    public float UvRand;
    public int CurrentTileIndex;
    public bool Alive;
}

public sealed class ParticleSystemSimulator
{
    private const int MaxParticlesPerEmitterCap = 4096;
    private const float MaxSubStepSeconds = 1f / 30f;
    private const int MaxSeekSteps = 600;
    private const int MaxPrewarmSteps = 300;
    private const float Deg2Rad = MathF.PI / 180f;

    private sealed class EmitterRuntimeState
    {
        public readonly ParticleEmitterSpec Spec;
        public readonly SimulatedParticle[] Particles;
        public readonly int[] BurstCyclesFired;
        public readonly uint InitialSeed;
        public readonly Matrix4x4 ShapeToWorld;
        public readonly Quaternion EmitterWorldRotation;
        public readonly Quaternion ShapeToWorldRotation;
        public readonly Vector3 EmitterWorldOrigin;
        public readonly float EmitterWorldScale;
        public readonly float ParticleScale;

        public uint RngState;
        public int ActiveCount;
        public float EmitterElapsed;
        public float CycleTime;
        public float StartDelayResolved;
        public float EmitAccumulator;
        public bool HasCompletedNonLooping;

        public EmitterRuntimeState(ParticleEmitterSpec spec, int emitterIndex)
        {
            Spec = spec;
            int capacity = Math.Clamp(spec.MaxParticles, 1, MaxParticlesPerEmitterCap);
            Particles = new SimulatedParticle[capacity];
            BurstCyclesFired = new int[spec.Bursts.Count];
            InitialSeed = ComputeDeterministicSeed(spec, emitterIndex);

            EmitterWorldOrigin = Vector3.Transform(Vector3.Zero, spec.WorldMatrix);
            if (!Matrix4x4.Decompose(spec.WorldMatrix, out var wScale, out var wRot, out _))
            {
                wScale = Vector3.One;
                wRot = Quaternion.Identity;
            }
            EmitterWorldRotation = wRot.LengthSquared() > 1e-8f ? Quaternion.Normalize(wRot) : Quaternion.Identity;
            EmitterWorldScale = MathF.Max(0.001f, (MathF.Abs(wScale.X) + MathF.Abs(wScale.Y) + MathF.Abs(wScale.Z)) / 3f);
            float localScaleAvg = MathF.Max(0.001f, (MathF.Abs(spec.LocalScale.X) + MathF.Abs(spec.LocalScale.Y) + MathF.Abs(spec.LocalScale.Z)) / 3f);
            ParticleScale = spec.ScalingMode switch
            {
                1 => localScaleAvg,       // Local
                2 => 1f,                  // Shape only
                _ => EmitterWorldScale    // Hierarchy (default)
            };

            var shapeRot = CreateUnityEulerQuaternion(spec.ShapeRotationDegrees);
            var shapeLocalMatrix = Matrix4x4.CreateScale(spec.ShapeScale)
                * Matrix4x4.CreateFromQuaternion(shapeRot)
                * Matrix4x4.CreateTranslation(spec.ShapePosition);
            if (spec.ScalingMode == 1)
            {
                var localOnlyWorld = Matrix4x4.CreateScale(spec.LocalScale)
                    * Matrix4x4.CreateFromQuaternion(EmitterWorldRotation)
                    * Matrix4x4.CreateTranslation(EmitterWorldOrigin);
                ShapeToWorld = shapeLocalMatrix * localOnlyWorld;
            }
            else
            {
                ShapeToWorld = shapeLocalMatrix * spec.WorldMatrix;
            }
            var combinedRot = Quaternion.Multiply(EmitterWorldRotation, shapeRot);
            ShapeToWorldRotation = combinedRot.LengthSquared() > 1e-8f ? Quaternion.Normalize(combinedRot) : Quaternion.Identity;
        }

        public float NextFloat()
        {
            uint x = RngState;
            if (x == 0u) x = 2463534242u;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            RngState = x;
            return (x & 0x00FFFFFFu) * (1f / 16777216f);
        }

        private static uint ComputeDeterministicSeed(ParticleEmitterSpec spec, int index)
        {
            if (spec.RandomSeed != 0u)
            {
                return spec.RandomSeed;
            }

            unchecked
            {
                uint h = 2166136261u;
                h = (h ^ (uint)(index + 1)) * 16777619u;
                h = (h ^ (uint)spec.ParticleSystemPathId) * 16777619u;
                h = (h ^ (uint)(spec.ParticleSystemPathId >> 32)) * 16777619u;
                if (!string.IsNullOrEmpty(spec.Name))
                {
                    for (int i = 0; i < spec.Name.Length; i++)
                    {
                        h = (h ^ spec.Name[i]) * 16777619u;
                    }
                }
                return h == 0u ? 1337u : h;
            }
        }
    }

    private readonly EmitterRuntimeState[] _emitters;
    private readonly bool[] _enabledMask;

    public ParticleSystemSimulator(ParticleEffectDocument document)
    {
        Document = document ?? throw new ArgumentNullException(nameof(document));
        int count = document.Emitters.Count;
        _emitters = new EmitterRuntimeState[count];
        _enabledMask = new bool[count];

        bool anyActiveAndRendered = false;
        for (int i = 0; i < count; i++)
        {
            var spec = document.Emitters[i];
            _emitters[i] = new EmitterRuntimeState(spec, i);
            if (spec.IsActiveInHierarchy && spec.IsRendererEnabled)
            {
                anyActiveAndRendered = true;
            }
        }

        for (int i = 0; i < count; i++)
        {
            var spec = document.Emitters[i];
            _enabledMask[i] = anyActiveAndRendered
                ? (spec.IsActiveInHierarchy && spec.IsRendererEnabled)
                : true;
        }

        Reset();
    }

    public ParticleEffectDocument Document { get; }
    public bool[] EnabledEmitterMask => _enabledMask;
    public bool IsLooping { get; set; } = true;
    public int ActiveParticleCount { get; private set; }
    public long TotalSpawnedCount { get; private set; }
    public float SimulationTime { get; private set; }

    public int EmitterCount => _emitters.Length;

    public bool IsEmitterEnabled(int index)
    {
        return (uint)index < (uint)_enabledMask.Length && _enabledMask[index];
    }

    public void SetEmitterEnabled(int index, bool enabled)
    {
        if ((uint)index >= (uint)_enabledMask.Length)
        {
            return;
        }

        if (_enabledMask[index] == enabled)
        {
            return;
        }

        _enabledMask[index] = enabled;
        RecountActiveParticles();
    }

    public int GetActiveParticleCount(int emitterIndex)
    {
        if ((uint)emitterIndex >= (uint)_emitters.Length || !_enabledMask[emitterIndex])
        {
            return 0;
        }
        return _emitters[emitterIndex].ActiveCount;
    }

    public ReadOnlySpan<SimulatedParticle> GetEmitterParticles(int emitterIndex)
    {
        if ((uint)emitterIndex >= (uint)_emitters.Length)
        {
            return ReadOnlySpan<SimulatedParticle>.Empty;
        }
        return _emitters[emitterIndex].Particles;
    }

    public void Reset()
    {
        SimulationTime = 0f;
        TotalSpawnedCount = 0;

        for (int i = 0; i < _emitters.Length; i++)
        {
            var state = _emitters[i];
            Array.Clear(state.Particles);
            Array.Clear(state.BurstCyclesFired);
            state.RngState = state.InitialSeed;
            state.ActiveCount = 0;
            state.EmitterElapsed = 0f;
            state.CycleTime = 0f;
            state.EmitAccumulator = 0f;
            state.HasCompletedNonLooping = false;
            state.StartDelayResolved = Math.Max(0f, state.Spec.StartDelay.Evaluate(0f, state.NextFloat()));

            if (state.Spec.Prewarm && (state.Spec.Looping || IsLooping) && state.Spec.Duration > 0.01f)
            {
                PrewarmEmitter(state);
            }
        }

        RecountActiveParticles();
    }

    public void Step(float dt)
    {
        if (!float.IsFinite(dt) || dt <= 0f)
        {
            return;
        }

        float remaining = dt;
        while (remaining > 1e-6f)
        {
            float subDt = remaining > MaxSubStepSeconds ? MaxSubStepSeconds : remaining;
            StepSingle(subDt);
            remaining -= subDt;
        }
    }

    public void SeekTo(float targetTimeSeconds)
    {
        float clamped = float.IsFinite(targetTimeSeconds) ? Math.Max(0f, targetTimeSeconds) : 0f;
        Reset();
        if (clamped <= 1e-5f)
        {
            return;
        }

        int steps = (int)MathF.Ceiling(clamped * 60f);
        if (steps < 1) steps = 1;
        if (steps > MaxSeekSteps) steps = MaxSeekSteps;
        float stepDt = clamped / steps;

        for (int s = 0; s < steps; s++)
        {
            StepSingle(stepDt);
        }

        SimulationTime = clamped;
    }

    private void PrewarmEmitter(EmitterRuntimeState state)
    {
        float duration = Math.Clamp(state.Spec.Duration, 0.1f, 30f);
        float savedDelay = state.StartDelayResolved;
        state.StartDelayResolved = 0f;

        int steps = Math.Clamp((int)MathF.Ceiling(duration * 30f), 1, MaxPrewarmSteps);
        float stepDt = duration / steps;
        for (int s = 0; s < steps; s++)
        {
            StepEmitter(state, stepDt, forceLoop: true);
        }

        state.StartDelayResolved = savedDelay;
        state.EmitterElapsed = 0f;
        state.CycleTime = 0f;
        Array.Clear(state.BurstCyclesFired);
    }

    private void StepSingle(float dt)
    {
        SimulationTime += dt;
        int totalActive = 0;
        for (int i = 0; i < _emitters.Length; i++)
        {
            if (!_enabledMask[i])
            {
                continue;
            }
            StepEmitter(_emitters[i], dt, forceLoop: false);
            totalActive += _emitters[i].ActiveCount;
        }
        ActiveParticleCount = totalActive;
    }

    private void StepEmitter(EmitterRuntimeState state, float dt, bool forceLoop)
    {
        var spec = state.Spec;
        float edt = dt * Math.Clamp(spec.SimulationSpeed, 0.01f, 50f);
        if (edt <= 0f)
        {
            return;
        }

        // 1. Update existing alive particles
        UpdateEmitterParticles(state, edt);

        // 2. Advance emitter clock and spawn new particles
        state.EmitterElapsed += edt;
        if (state.EmitterElapsed < state.StartDelayResolved)
        {
            return;
        }

        float effectiveDt = MathF.Min(edt, state.EmitterElapsed - state.StartDelayResolved);
        if (effectiveDt <= 0f || !spec.EmissionEnabled)
        {
            return;
        }

        bool canLoop = forceLoop || spec.Looping || IsLooping;
        if (state.HasCompletedNonLooping && !canLoop)
        {
            return;
        }

        float duration = MathF.Max(0.05f, spec.Duration);
        float prevCycle = state.CycleTime;
        float nextCycle = prevCycle + effectiveDt;

        if (nextCycle >= duration)
        {
            // Finish emission up to duration boundary
            float tailDt = MathF.Max(0f, duration - prevCycle);
            EmitDuringWindow(state, prevCycle, duration, tailDt, duration);

            if (canLoop)
            {
                float overflow = nextCycle - duration;
                while (overflow >= duration)
                {
                    Array.Clear(state.BurstCyclesFired);
                    EmitDuringWindow(state, 0f, duration, duration, duration);
                    overflow -= duration;
                }
                Array.Clear(state.BurstCyclesFired);
                state.CycleTime = overflow;
                if (overflow > 1e-6f)
                {
                    EmitDuringWindow(state, 0f, overflow, overflow, duration);
                }
            }
            else
            {
                state.CycleTime = duration;
                state.HasCompletedNonLooping = true;
            }
        }
        else
        {
            state.CycleTime = nextCycle;
            EmitDuringWindow(state, prevCycle, nextCycle, effectiveDt, duration);
        }
    }

    private void EmitDuringWindow(EmitterRuntimeState state, float windowStart, float windowEnd, float windowDt, float duration)
    {
        var spec = state.Spec;
        float normTime = Math.Clamp(windowEnd / duration, 0f, 1f);

        // Continuous RateOverTime
        float rate = Math.Max(0f, spec.RateOverTime.Evaluate(normTime, state.NextFloat()));
        if (rate > 0f && windowDt > 0f)
        {
            state.EmitAccumulator += rate * windowDt;
            int toSpawn = (int)MathF.Floor(state.EmitAccumulator);
            if (toSpawn > 0)
            {
                state.EmitAccumulator -= toSpawn;
                int clamped = Math.Min(toSpawn, 256);
                for (int k = 0; k < clamped; k++)
                {
                    SpawnParticle(state, normTime);
                }
            }
        }

        // Bursts
        var bursts = spec.Bursts;
        for (int b = 0; b < bursts.Count; b++)
        {
            var burst = bursts[b];
            int fired = state.BurstCyclesFired[b];
            int maxCycles = burst.CycleCount <= 0 ? 1000 : burst.CycleCount;
            float repeatInterval = MathF.Max(0.01f, burst.RepeatInterval);

            while (fired < maxCycles)
            {
                float triggerTime = burst.Time + fired * repeatInterval;
                if (triggerTime > duration + 1e-5f)
                {
                    break;
                }

                if (triggerTime <= windowEnd + 1e-5f)
                {
                    fired++;
                    state.BurstCyclesFired[b] = fired;

                    if (triggerTime >= windowStart - 1e-5f && state.NextFloat() <= burst.Probability)
                    {
                        float burstNorm = Math.Clamp(triggerTime / duration, 0f, 1f);
                        int burstCount = (int)MathF.Round(burst.Count.Evaluate(burstNorm, state.NextFloat()));
                        burstCount = Math.Clamp(burstCount, 0, 512);
                        for (int k = 0; k < burstCount; k++)
                        {
                            SpawnParticle(state, burstNorm);
                        }
                    }
                }
                else
                {
                    break;
                }
            }
        }
    }

    private void SpawnParticle(EmitterRuntimeState state, float emitterNormTime)
    {
        var particles = state.Particles;
        if (state.ActiveCount >= particles.Length)
        {
            return;
        }

        int slot = -1;
        for (int i = 0; i < particles.Length; i++)
        {
            if (!particles[i].Alive)
            {
                slot = i;
                break;
            }
        }
        if (slot < 0)
        {
            return;
        }

        var spec = state.Spec;
        SampleShape(state, out var worldPos, out var worldDir);

        float lifetime = Math.Clamp(spec.StartLifetime.Evaluate(emitterNormTime, state.NextFloat()), 0.05f, 120f);
        float startSpeed = spec.StartSpeed.Evaluate(emitterNormTime, state.NextFloat());

        Vector3 baseSize;
        if (spec.Size3D)
        {
            baseSize = new Vector3(
                MathF.Max(0.005f, spec.StartSizeX.Evaluate(emitterNormTime, state.NextFloat())),
                MathF.Max(0.005f, spec.StartSizeY.Evaluate(emitterNormTime, state.NextFloat())),
                MathF.Max(0.005f, spec.StartSizeZ.Evaluate(emitterNormTime, state.NextFloat())));
        }
        else
        {
            float s = MathF.Max(0.005f, spec.StartSizeX.Evaluate(emitterNormTime, state.NextFloat()));
            baseSize = new Vector3(s, s, s);
        }
        baseSize *= state.ParticleScale;

        float rotX = spec.Rotation3D ? spec.StartRotationX.Evaluate(emitterNormTime, state.NextFloat()) : 0f;
        float rotY = spec.Rotation3D ? spec.StartRotationY.Evaluate(emitterNormTime, state.NextFloat()) : 0f;
        float rotZ = spec.StartRotationZ.Evaluate(emitterNormTime, state.NextFloat());
        var startColor = spec.StartColor.Evaluate(emitterNormTime, state.NextFloat());

        float colorRand = state.NextFloat();
        float sizeRand = state.NextFloat();
        float rotRand = state.NextFloat();
        float uvRand = state.NextFloat();

        var initialColor = spec.ColorOverLifetime.Enabled
            ? startColor * spec.ColorOverLifetime.Gradient.Evaluate(0f, colorRand)
            : startColor;

        var initialSize = EvaluateSizeOverLifetime(spec, baseSize, 0f, sizeRand);
        int initialTile = EvaluateUvTileIndex(spec, 0f, uvRand);
        var initialVelocity = worldDir * (startSpeed * state.ParticleScale);
        var initialEffectiveVel = initialVelocity;
        if (spec.Velocity.Enabled)
        {
            float speedMod0 = spec.Velocity.SpeedModifier.Evaluate(0f, sizeRand);
            initialEffectiveVel *= speedMod0;
            var linear0 = new Vector3(
                spec.Velocity.X.Evaluate(0f, sizeRand),
                spec.Velocity.Y.Evaluate(0f, sizeRand),
                spec.Velocity.Z.Evaluate(0f, sizeRand));
            if (!spec.Velocity.InWorldSpace)
            {
                linear0 = Vector3.Transform(linear0, state.EmitterWorldRotation);
            }
            if (!spec.Velocity.InWorldSpace || !spec.WorldSimulationSpace)
            {
                linear0 *= state.ParticleScale;
            }
            initialEffectiveVel += linear0;
        }

        particles[slot] = new SimulatedParticle
        {
            Position = worldPos,
            Velocity = initialVelocity,
            EffectiveVelocity = initialEffectiveVel,
            BaseSize = baseSize,
            Size = initialSize,
            RotationXRad = rotX,
            RotationYRad = rotY,
            RotationZRad = rotZ,
            Age = 0f,
            Lifetime = lifetime,
            StartColor = startColor,
            CurrentColor = initialColor,
            ColorRand = colorRand,
            SizeRand = sizeRand,
            RotRand = rotRand,
            UvRand = uvRand,
            CurrentTileIndex = initialTile,
            Alive = true
        };

        state.ActiveCount++;
        TotalSpawnedCount++;
    }

    private static void UpdateEmitterParticles(EmitterRuntimeState state, float edt)
    {
        var spec = state.Spec;
        var particles = state.Particles;
        int aliveCount = 0;

        bool hasVel = spec.Velocity.Enabled;
        bool hasClamp = spec.ClampVelocity.Enabled;
        bool hasForce = spec.Force.Enabled;
        bool hasColor = spec.ColorOverLifetime.Enabled;
        bool hasSize = spec.SizeOverLifetime.Enabled;
        bool hasRot = spec.RotationOverLifetime.Enabled;
        bool hasNoise = spec.Noise.Enabled;
        bool hasUv = spec.TextureSheetAnimation.Enabled;

        float noiseScroll = hasNoise ? state.EmitterElapsed * spec.Noise.ScrollSpeed : 0f;
        float noiseFreq = hasNoise ? spec.Noise.Frequency : 0.5f;

        for (int i = 0; i < particles.Length; i++)
        {
            ref var p = ref particles[i];
            if (!p.Alive)
            {
                continue;
            }

            p.Age += edt;
            if (p.Age >= p.Lifetime)
            {
                p.Alive = false;
                continue;
            }

            aliveCount++;
            float lifeT = Math.Clamp(p.Age / p.Lifetime, 0f, 1f);

            // Gravity
            float grav = spec.GravityModifier.Evaluate(lifeT, p.RotRand);
            if (MathF.Abs(grav) > 1e-5f)
            {
                float gravScale = spec.WorldSimulationSpace ? 1f : state.ParticleScale;
                p.Velocity.Y -= 9.81f * grav * gravScale * edt;
            }

            // Force over Lifetime
            if (hasForce)
            {
                var force = new Vector3(
                    spec.Force.X.Evaluate(lifeT, p.SizeRand),
                    spec.Force.Y.Evaluate(lifeT, p.SizeRand),
                    spec.Force.Z.Evaluate(lifeT, p.SizeRand));
                if (!spec.Force.InWorldSpace)
                {
                    force = Vector3.Transform(force, state.EmitterWorldRotation);
                }
                if (!spec.Force.InWorldSpace || !spec.WorldSimulationSpace)
                {
                    force *= state.ParticleScale;
                }
                p.Velocity += force * edt;
            }

            // Limit Velocity / Drag
            if (hasClamp)
            {
                float drag = Math.Max(0f, spec.ClampVelocity.Drag.Evaluate(lifeT, p.SizeRand));
                if (drag > 1e-5f)
                {
                    p.Velocity *= MathF.Exp(-drag * edt);
                }

                float dampen = spec.ClampVelocity.Dampen;
                if (dampen > 1e-5f)
                {
                    float maxSpeed = Math.Max(0f, spec.ClampVelocity.Magnitude.Evaluate(lifeT, p.SizeRand)) * state.ParticleScale;
                    float speedSq = p.Velocity.LengthSquared();
                    if (speedSq > maxSpeed * maxSpeed && speedSq > 1e-8f)
                    {
                        float speed = MathF.Sqrt(speedSq);
                        float factor = 1f - MathF.Pow(1f - Math.Clamp(dampen, 0f, 0.9999f), MathF.Max(0.25f, edt * 30f));
                        float nextSpeed = speed + (maxSpeed - speed) * factor;
                        p.Velocity *= nextSpeed / speed;
                    }
                }
            }

            // Velocity over Lifetime (linear + radial + orbital + speedModifier)
            Vector3 effectiveVelocity = p.Velocity;
            if (hasVel)
            {
                float speedMod = spec.Velocity.SpeedModifier.Evaluate(lifeT, p.SizeRand);
                effectiveVelocity *= speedMod;

                var linear = new Vector3(
                    spec.Velocity.X.Evaluate(lifeT, p.SizeRand),
                    spec.Velocity.Y.Evaluate(lifeT, p.SizeRand),
                    spec.Velocity.Z.Evaluate(lifeT, p.SizeRand));
                if (!spec.Velocity.InWorldSpace)
                {
                    linear = Vector3.Transform(linear, state.EmitterWorldRotation);
                }
                if (!spec.Velocity.InWorldSpace || !spec.WorldSimulationSpace)
                {
                    linear *= state.ParticleScale;
                }
                effectiveVelocity += linear;

                Vector3 relPos = p.Position - state.EmitterWorldOrigin;
                float radial = spec.Velocity.Radial.Evaluate(lifeT, p.SizeRand);
                if (MathF.Abs(radial) > 1e-5f && relPos.LengthSquared() > 1e-8f)
                {
                    effectiveVelocity += Vector3.Normalize(relPos) * (radial * state.ParticleScale);
                }

                var orbital = new Vector3(
                    spec.Velocity.OrbitalX.Evaluate(lifeT, p.RotRand),
                    spec.Velocity.OrbitalY.Evaluate(lifeT, p.RotRand),
                    spec.Velocity.OrbitalZ.Evaluate(lifeT, p.RotRand));
                if (orbital.LengthSquared() > 1e-8f)
                {
                    if (!spec.Velocity.InWorldSpace)
                    {
                        orbital = Vector3.Transform(orbital, state.EmitterWorldRotation);
                    }
                    effectiveVelocity += Vector3.Cross(orbital, relPos);
                }
            }

            p.EffectiveVelocity = effectiveVelocity;

            // Integrate position
            p.Position += effectiveVelocity * edt;

            // Noise turbulence
            if (hasNoise)
            {
                float strength = spec.Noise.Strength.Evaluate(lifeT, p.SizeRand);
                if (MathF.Abs(strength) > 1e-5f)
                {
                    var turbulence = EvaluateCurlNoise(p.Position * noiseFreq, noiseScroll);
                    p.Position += turbulence * (strength * state.ParticleScale * edt);
                }
            }

            // Color over Lifetime
            p.CurrentColor = hasColor
                ? p.StartColor * spec.ColorOverLifetime.Gradient.Evaluate(lifeT, p.ColorRand)
                : p.StartColor;

            // Size over Lifetime
            if (hasSize)
            {
                p.Size = EvaluateSizeOverLifetime(spec, p.BaseSize, lifeT, p.SizeRand);
            }

            // Rotation over Lifetime
            if (hasRot)
            {
                if (spec.RotationOverLifetime.SeparateAxes)
                {
                    p.RotationXRad += spec.RotationOverLifetime.X.Evaluate(lifeT, p.RotRand) * edt;
                    p.RotationYRad += spec.RotationOverLifetime.Y.Evaluate(lifeT, p.RotRand) * edt;
                }
                float angVel = spec.RotationOverLifetime.Z.Evaluate(lifeT, p.RotRand);
                p.RotationZRad += angVel * edt;
            }

            // Texture Sheet Animation
            if (hasUv)
            {
                p.CurrentTileIndex = EvaluateUvTileIndex(spec, lifeT, p.UvRand);
            }
        }

        state.ActiveCount = aliveCount;
    }

    private static Vector3 EvaluateSizeOverLifetime(ParticleEmitterSpec spec, Vector3 baseSize, float lifeT, float sizeRand)
    {
        if (!spec.SizeOverLifetime.Enabled)
        {
            return baseSize;
        }

        if (spec.SizeOverLifetime.SeparateAxes)
        {
            return new Vector3(
                MathF.Max(0.001f, baseSize.X * spec.SizeOverLifetime.X.Evaluate(lifeT, sizeRand)),
                MathF.Max(0.001f, baseSize.Y * spec.SizeOverLifetime.Y.Evaluate(lifeT, sizeRand)),
                MathF.Max(0.001f, baseSize.Z * spec.SizeOverLifetime.Z.Evaluate(lifeT, sizeRand)));
        }

        float m = MathF.Max(0.001f, spec.SizeOverLifetime.X.Evaluate(lifeT, sizeRand));
        return baseSize * m;
    }

    private static int EvaluateUvTileIndex(ParticleEmitterSpec spec, float lifeT, float uvRand)
    {
        var uv = spec.TextureSheetAnimation;
        if (!uv.Enabled)
        {
            return 0;
        }

        int tilesX = Math.Max(1, uv.TilesX);
        int tilesY = Math.Max(1, uv.TilesY);
        int totalTiles = tilesX * tilesY;
        if (totalTiles <= 1)
        {
            return 0;
        }

        float startFrame = uv.StartFrame.Evaluate(lifeT, uvRand);
        float frameCurve = uv.FrameOverTime.Evaluate(lifeT, uvRand);
        float cycles = MathF.Max(0f, uv.Cycles);

        float frac = startFrame + frameCurve * cycles;
        frac -= MathF.Floor(frac);
        if (frac < 0f) frac += 1f;

        if (uv.AnimationType == 1) // SingleRow
        {
            int row = Math.Clamp(uv.RowIndex, 0, tilesY - 1);
            int col = Math.Clamp((int)MathF.Floor(frac * tilesX), 0, tilesX - 1);
            return row * tilesX + col;
        }

        return Math.Clamp((int)MathF.Floor(frac * totalTiles), 0, totalTiles - 1);
    }

    private static Vector3 EvaluateCurlNoise(Vector3 p, float scroll)
    {
        // Fast deterministic 3D multi-octave sinusoidal curl-like vector field (zero heap allocation)
        float sx = p.X + scroll;
        float sy = p.Y + scroll * 0.73f;
        float sz = p.Z - scroll * 0.57f;

        float nx = MathF.Sin(sy * 1.7f + sz * 1.1f) * 0.65f + MathF.Cos(sz * 2.9f - sx * 1.3f) * 0.35f;
        float ny = MathF.Sin(sz * 1.7f + sx * 1.1f) * 0.65f + MathF.Cos(sx * 2.9f - sy * 1.3f) * 0.35f;
        float nz = MathF.Sin(sx * 1.7f + sy * 1.1f) * 0.65f + MathF.Cos(sy * 2.9f - sz * 1.3f) * 0.35f;
        return new Vector3(nx, ny, nz);
    }

    private static void SampleShape(EmitterRuntimeState state, out Vector3 worldPos, out Vector3 worldDir)
    {
        var spec = state.Spec;
        Vector3 localPos = Vector3.Zero;
        Vector3 localDir = Vector3.UnitZ;

        if (spec.ShapeEnabled)
        {
            float radius = MathF.Max(0f, spec.Radius);
            float thickness = Math.Clamp(spec.RadiusThickness, 0f, 1f);
            float arcRad = Math.Clamp(spec.ArcDegrees, 1f, 360f) * Deg2Rad;

            switch (spec.ShapeType)
            {
                case ParticleShapeType.Sphere:
                case ParticleShapeType.SphereShell:
                case ParticleShapeType.Mesh:
                case ParticleShapeType.MeshRenderer:
                case ParticleShapeType.SkinnedMeshRenderer:
                {
                    var dir = SampleUnitSphere(state);
                    float r = spec.ShapeType == ParticleShapeType.SphereShell
                        ? radius
                        : SampleRadialVolume3D(radius, thickness, state.NextFloat());
                    localPos = dir * r;
                    localDir = dir;
                    break;
                }

                case ParticleShapeType.Hemisphere:
                case ParticleShapeType.HemisphereShell:
                {
                    var dir = SampleUnitSphere(state);
                    dir.Z = MathF.Abs(dir.Z);
                    float r = spec.ShapeType == ParticleShapeType.HemisphereShell
                        ? radius
                        : SampleRadialVolume3D(radius, thickness, state.NextFloat());
                    localPos = dir * r;
                    localDir = dir;
                    break;
                }

                case ParticleShapeType.Cone:
                case ParticleShapeType.ConeShell:
                case ParticleShapeType.ConeVolume:
                case ParticleShapeType.ConeVolumeShell:
                {
                    float angleRad = Math.Clamp(spec.AngleDegrees, 0f, 89f) * Deg2Rad;
                    float tanAngle = MathF.Tan(angleRad);
                    float theta = state.NextFloat() * arcRad;
                    float cosT = MathF.Cos(theta);
                    float sinT = MathF.Sin(theta);

                    bool isVolume = spec.ShapeType is ParticleShapeType.ConeVolume or ParticleShapeType.ConeVolumeShell;
                    bool isShell = spec.ShapeType is ParticleShapeType.ConeShell or ParticleShapeType.ConeVolumeShell;

                    float z = isVolume ? state.NextFloat() * MathF.Max(0f, spec.Length) : 0f;
                    float rMax = MathF.Max(0f, radius + z * tanAngle);
                    float r = isShell ? rMax : SampleRadialDisc2D(rMax, thickness, state.NextFloat());

                    localPos = new Vector3(r * cosT, r * sinT, z);
                    float rFrac = rMax > 1e-4f ? Math.Clamp(r / rMax, 0f, 1f) : 1f;
                    float beta = angleRad * rFrac;
                    float sinB = MathF.Sin(beta);
                    float cosB = MathF.Cos(beta);
                    localDir = new Vector3(cosT * sinB, sinT * sinB, cosB);
                    break;
                }

                case ParticleShapeType.Box:
                {
                    localPos = new Vector3(
                        state.NextFloat() - 0.5f,
                        state.NextFloat() - 0.5f,
                        state.NextFloat() - 0.5f);
                    localDir = Vector3.UnitZ;
                    break;
                }

                case ParticleShapeType.BoxShell:
                {
                    int face = (int)(state.NextFloat() * 6f) % 6;
                    float a = state.NextFloat() - 0.5f;
                    float b = state.NextFloat() - 0.5f;
                    localPos = face switch
                    {
                        0 => new Vector3(-0.5f, a, b),
                        1 => new Vector3(0.5f, a, b),
                        2 => new Vector3(a, -0.5f, b),
                        3 => new Vector3(a, 0.5f, b),
                        4 => new Vector3(a, b, -0.5f),
                        _ => new Vector3(a, b, 0.5f)
                    };
                    localDir = Vector3.UnitZ;
                    break;
                }

                case ParticleShapeType.BoxEdge:
                {
                    int edge = (int)(state.NextFloat() * 12f) % 12;
                    float t = state.NextFloat() - 0.5f;
                    float s1 = (edge & 1) == 0 ? -0.5f : 0.5f;
                    float s2 = (edge & 2) == 0 ? -0.5f : 0.5f;
                    localPos = (edge / 4) switch
                    {
                        0 => new Vector3(t, s1, s2),
                        1 => new Vector3(s1, t, s2),
                        _ => new Vector3(s1, s2, t)
                    };
                    localDir = Vector3.UnitZ;
                    break;
                }

                case ParticleShapeType.Circle:
                case ParticleShapeType.CircleEdge:
                {
                    float theta = state.NextFloat() * arcRad;
                    float r = spec.ShapeType == ParticleShapeType.CircleEdge
                        ? radius
                        : SampleRadialDisc2D(radius, thickness, state.NextFloat());
                    float cosT = MathF.Cos(theta);
                    float sinT = MathF.Sin(theta);
                    localPos = new Vector3(r * cosT, r * sinT, 0f);
                    localDir = new Vector3(cosT, sinT, 0f);
                    break;
                }

                case ParticleShapeType.SingleSidedEdge:
                {
                    float x = (state.NextFloat() * 2f - 1f) * radius;
                    localPos = new Vector3(x, 0f, 0f);
                    localDir = Vector3.UnitY;
                    break;
                }

                case ParticleShapeType.Donut:
                {
                    float theta = state.NextFloat() * arcRad;
                    float phi = state.NextFloat() * MathF.Tau;
                    float tubeR = SampleRadialDisc2D(MathF.Max(0f, spec.DonutRadius), thickness, state.NextFloat());
                    var radOut = new Vector3(MathF.Cos(theta), MathF.Sin(theta), 0f);
                    var ringCenter = radOut * radius;
                    var tubeDir = radOut * MathF.Cos(phi) + Vector3.UnitZ * MathF.Sin(phi);
                    localPos = ringCenter + tubeDir * tubeR;
                    localDir = tubeDir;
                    break;
                }

                case ParticleShapeType.Rectangle:
                case ParticleShapeType.Sprite:
                case ParticleShapeType.SpriteRenderer:
                {
                    localPos = new Vector3(state.NextFloat() - 0.5f, state.NextFloat() - 0.5f, 0f);
                    localDir = Vector3.UnitZ;
                    break;
                }
            }

            if (spec.RandomPositionAmount > 1e-5f)
            {
                localPos += SampleUnitSphere(state) * (spec.RandomPositionAmount * state.NextFloat());
            }

            if (spec.SphericalDirectionAmount > 1e-5f && localPos.LengthSquared() > 1e-8f)
            {
                var sphDir = Vector3.Normalize(localPos);
                localDir = Vector3.Lerp(localDir, sphDir, spec.SphericalDirectionAmount);
            }

            if (spec.RandomDirectionAmount > 1e-5f)
            {
                localDir = Vector3.Lerp(localDir, SampleUnitSphere(state), spec.RandomDirectionAmount);
            }

            if (localDir.LengthSquared() > 1e-8f)
            {
                localDir = Vector3.Normalize(localDir);
            }
            else
            {
                localDir = Vector3.UnitZ;
            }
        }

        worldPos = Vector3.Transform(localPos, state.ShapeToWorld);
        worldDir = Vector3.Transform(localDir, state.ShapeToWorldRotation);
        if (worldDir.LengthSquared() > 1e-8f)
        {
            worldDir = Vector3.Normalize(worldDir);
        }
        else
        {
            worldDir = Vector3.UnitY;
        }
    }

    private static Vector3 SampleUnitSphere(EmitterRuntimeState state)
    {
        float z = state.NextFloat() * 2f - 1f;
        float phi = state.NextFloat() * MathF.Tau;
        float r = MathF.Sqrt(MathF.Max(0f, 1f - z * z));
        return new Vector3(r * MathF.Cos(phi), r * MathF.Sin(phi), z);
    }

    private static float SampleRadialDisc2D(float radius, float thickness, float u)
    {
        if (radius <= 0f) return 0f;
        float inner = radius * (1f - thickness);
        float inner2 = inner * inner;
        float outer2 = radius * radius;
        return MathF.Sqrt(inner2 + (outer2 - inner2) * u);
    }

    private static float SampleRadialVolume3D(float radius, float thickness, float u)
    {
        if (radius <= 0f) return 0f;
        float inner = radius * (1f - thickness);
        float inner3 = inner * inner * inner;
        float outer3 = radius * radius * radius;
        return MathF.Cbrt(inner3 + (outer3 - inner3) * u);
    }

    private void RecountActiveParticles()
    {
        int total = 0;
        for (int i = 0; i < _emitters.Length; i++)
        {
            if (_enabledMask[i])
            {
                total += _emitters[i].ActiveCount;
            }
        }
        ActiveParticleCount = total;
    }

    public static Quaternion CreateUnityEulerQuaternion(Vector3 eulerDegrees)
    {
        float x = eulerDegrees.X * Deg2Rad;
        float y = eulerDegrees.Y * Deg2Rad;
        float z = eulerDegrees.Z * Deg2Rad;
        // Unity Euler intrinsic Z -> X -> Y order
        var qx = Quaternion.CreateFromAxisAngle(Vector3.UnitX, x);
        var qy = Quaternion.CreateFromAxisAngle(Vector3.UnitY, y);
        var qz = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, z);
        var q = Quaternion.Multiply(qy, Quaternion.Multiply(qx, qz));
        return q.LengthSquared() > 1e-8f ? Quaternion.Normalize(q) : Quaternion.Identity;
    }
}
