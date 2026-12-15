#nullable enable
using System;
using System.Collections.Generic;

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

public readonly struct SimulatedTrailVertex
{
    public readonly Vector3 Position;
    public readonly float Age;
    public readonly float Lifetime;

    public SimulatedTrailVertex(Vector3 position, float age, float lifetime)
    {
        Position = position;
        Age = age;
        Lifetime = lifetime;
    }
}

public readonly struct SimulatedTrailMetadata
{
    public readonly Vector4 ParticleColor;
    public readonly float ParticleSize;
    public readonly float ParticleLifeT;
    public readonly float TrailRand;
    public readonly bool HasLiveHead;
    public readonly Vector3 LiveHeadPosition;

    public SimulatedTrailMetadata(
        Vector4 particleColor,
        float particleSize,
        float particleLifeT,
        float trailRand,
        bool hasLiveHead,
        Vector3 liveHeadPosition)
    {
        ParticleColor = particleColor;
        ParticleSize = particleSize;
        ParticleLifeT = particleLifeT;
        TrailRand = trailRand;
        HasLiveHead = hasLiveHead;
        LiveHeadPosition = liveHeadPosition;
    }
}

public sealed class ParticleSystemSimulator
{
    private const int MaxParticlesPerEmitterCap = 4096;
    private const int MaxTrailTracksPerEmitter = 512;
    private const int MaxTrailPointsPerTrack = 48;
    private const int MaxSubEmitterDepth = 4;
    private const int MaxSubSpawnsPerStep = 256;
    private const int MaxSubEmitterStreamsPerEmitter = 64;

    private struct SubEmitterStream
    {
        public int ParentEmitterIndex;
        public int ParentParticleSlot;
        public float LastParentAge;
        public Vector3 AnchorWorldPos;
        public float Elapsed;
        public float MaxDuration;
        public float EmitAccumulator;
        public ParticleSubEmitterSpec SubSpec;
        public int Depth;
        public ulong VisitedMask;
        public bool FollowParent;
    }
    private const float MaxSubStepSeconds = 1f / 30f;
    private const int MaxSeekSteps = 600;
    private const int MaxPrewarmSteps = 300;
    private const float Deg2Rad = MathF.PI / 180f;

    private struct TrailTrack
    {
        public SimulatedTrailVertex[] Points;
        public int Head;
        public int Count;
        public int OwnerParticleSlot;
        public Vector4 LastParticleColor;
        public float LastParticleSize;
        public float LastParticleLifeT;
        public float TrailRand;
        public float ResolvedLifetime;
        public bool Active;

        public void Reset()
        {
            Head = 0;
            Count = 0;
            OwnerParticleSlot = -1;
            LastParticleColor = Vector4.One;
            LastParticleSize = 1f;
            LastParticleLifeT = 0f;
            TrailRand = 0f;
            ResolvedLifetime = 1f;
            Active = false;
        }

        public void PushPoint(Vector3 pos, float lifetime)
        {
            if (Points == null)
            {
                return;
            }
            int cap = Points.Length;
            if (Count == cap)
            {
                // Ring-buffer full: overwrite oldest slot and advance head
                Points[Head] = new SimulatedTrailVertex(pos, 0f, lifetime);
                Head = (Head + 1) % cap;
            }
            else
            {
                int tail = (Head + Count) % cap;
                Points[tail] = new SimulatedTrailVertex(pos, 0f, lifetime);
                Count++;
            }
        }

        public readonly SimulatedTrailVertex GetNewest()
        {
            int idx = (Head + Count - 1) % Points.Length;
            return Points[idx];
        }
    }

    private sealed class EmitterRuntimeState
    {
        public readonly int EmitterIndex;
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
        // Trail storage is allocated ONLY when Spec.Trails.Enabled == true (zero overhead otherwise)
        public readonly TrailTrack[]? TrailTracks;
        public readonly int[]? ParticleToTrailSlot;
        public readonly List<SubEmitterStream> ActiveSubStreams = new();

        public uint RngState;
        public int ActiveCount;
        public float EmitterElapsed;
        public float CycleTime;
        public float StartDelayResolved;
        public float EmitAccumulator;
        public bool HasCompletedNonLooping;

        public EmitterRuntimeState(ParticleEmitterSpec spec, int emitterIndex)
        {
            EmitterIndex = emitterIndex;
            Spec = spec;
            int capacity = Math.Clamp(spec.MaxParticles, 1, MaxParticlesPerEmitterCap);
            Particles = new SimulatedParticle[capacity];
            BurstCyclesFired = new int[spec.Bursts.Count];
            InitialSeed = ComputeDeterministicSeed(spec, emitterIndex);

            if (spec.Trails.Enabled && spec.Trails.Mode == 0)
            {
                int trackCap = spec.Trails.DieWithParticles
                    ? Math.Clamp(capacity, 1, MaxTrailTracksPerEmitter)
                    : Math.Clamp(capacity * 2, 16, MaxTrailTracksPerEmitter);
                TrailTracks = new TrailTrack[trackCap];
                for (int t = 0; t < trackCap; t++)
                {
                    TrailTracks[t].Points = new SimulatedTrailVertex[MaxTrailPointsPerTrack];
                    TrailTracks[t].OwnerParticleSlot = -1;
                }
                ParticleToTrailSlot = new int[capacity];
                Array.Fill(ParticleToTrailSlot, -1);
            }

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
    private int _subSpawnsThisStep;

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

    public int GetEmitterTrailCapacity(int emitterIndex)
    {
        if ((uint)emitterIndex >= (uint)_emitters.Length)
        {
            return 0;
        }
        var state = _emitters[emitterIndex];
        if (!state.Spec.Trails.Enabled)
        {
            return 0;
        }
        if (state.Spec.Trails.Mode == 1)
        {
            return state.ActiveCount >= 2 ? Math.Clamp(state.Spec.Trails.RibbonCount, 1, 64) : 0;
        }
        return state.TrailTracks?.Length ?? 0;
    }

    public int CopyTrailVertices(
        int emitterIndex,
        int trailIndex,
        Span<SimulatedTrailVertex> destination,
        out SimulatedTrailMetadata metadata)
    {
        metadata = default;
        if ((uint)emitterIndex >= (uint)_emitters.Length || destination.Length < 2)
        {
            return 0;
        }

        var state = _emitters[emitterIndex];
        var trails = state.Spec.Trails;
        if (!trails.Enabled)
        {
            return 0;
        }

        // Mode 1: Ribbon mode (connect alive particles in spawn/age order into RibbonCount continuous strips)
        if (trails.Mode == 1)
        {
            int ribbonCount = Math.Clamp(trails.RibbonCount, 1, 64);
            if ((uint)trailIndex >= (uint)ribbonCount || state.ActiveCount < 2)
            {
                return 0;
            }

            var particles = state.Particles;
            int maxOut = Math.Min(destination.Length, 64);
            Span<int> indices = stackalloc int[maxOut];
            int found = 0;
            for (int p = 0; p < particles.Length && found < maxOut; p++)
            {
                if (particles[p].Alive && (p % ribbonCount) == trailIndex)
                {
                    indices[found++] = p;
                }
            }
            if (found < 2)
            {
                return 0;
            }

            // Insertion sort oldest -> newest (Age descending) so ribbon runs from tail to head
            for (int a = 1; a < found; a++)
            {
                int key = indices[a];
                float keyAge = particles[key].Age;
                int b = a - 1;
                while (b >= 0 && particles[indices[b]].Age < keyAge)
                {
                    indices[b + 1] = indices[b];
                    b--;
                }
                indices[b + 1] = key;
            }

            for (int k = 0; k < found; k++)
            {
                ref readonly var part = ref particles[indices[k]];
                destination[k] = new SimulatedTrailVertex(part.Position, part.Age, MathF.Max(0.05f, part.Lifetime));
            }

            ref readonly var newestPart = ref particles[indices[found - 1]];
            float avgSize = (MathF.Abs(newestPart.Size.X) + MathF.Abs(newestPart.Size.Y)) * 0.5f;
            float lifeT = newestPart.Lifetime > 1e-4f ? Math.Clamp(newestPart.Age / newestPart.Lifetime, 0f, 1f) : 0f;
            metadata = new SimulatedTrailMetadata(
                newestPart.CurrentColor,
                avgSize,
                lifeT,
                newestPart.ColorRand,
                hasLiveHead: false,
                liveHeadPosition: newestPart.Position);
            return found;
        }

        // Mode 0: Per-particle position history ring-buffer
        var tracks = state.TrailTracks;
        if (tracks == null || (uint)trailIndex >= (uint)tracks.Length)
        {
            return 0;
        }

        ref readonly var track = ref tracks[trailIndex];
        if (!track.Active || track.Count == 0 || track.Points == null)
        {
            return 0;
        }

        bool hasLiveHead = false;
        Vector3 liveHeadPos = Vector3.Zero;
        if (track.OwnerParticleSlot >= 0 && track.OwnerParticleSlot < state.Particles.Length)
        {
            ref readonly var owner = ref state.Particles[track.OwnerParticleSlot];
            if (owner.Alive)
            {
                var newest = track.GetNewest();
                if ((owner.Position - newest.Position).LengthSquared() > 1e-6f)
                {
                    hasLiveHead = true;
                    liveHeadPos = owner.Position;
                }
            }
        }

        int totalOut = track.Count + (hasLiveHead ? 1 : 0);
        if (totalOut < 2)
        {
            return 0;
        }

        int cap = track.Points.Length;
        int copyCount = Math.Min(track.Count, destination.Length - (hasLiveHead ? 1 : 0));
        int startOffset = track.Count - copyCount;
        for (int i = 0; i < copyCount; i++)
        {
            int srcIdx = (track.Head + startOffset + i) % cap;
            destination[i] = track.Points[srcIdx];
        }

        int outCount = copyCount;
        if (hasLiveHead && outCount < destination.Length)
        {
            destination[outCount++] = new SimulatedTrailVertex(liveHeadPos, 0f, track.ResolvedLifetime);
        }

        metadata = new SimulatedTrailMetadata(
            track.LastParticleColor,
            track.LastParticleSize,
            track.LastParticleLifeT,
            track.TrailRand,
            hasLiveHead,
            liveHeadPos);
        return outCount;
    }

    public int GetActiveTrailCount(int emitterIndex)
    {
        if ((uint)emitterIndex >= (uint)_emitters.Length)
        {
            return 0;
        }
        var state = _emitters[emitterIndex];
        if (!state.Spec.Trails.Enabled)
        {
            return 0;
        }
        if (state.Spec.Trails.Mode == 1)
        {
            return state.ActiveCount >= 2 ? Math.Clamp(state.Spec.Trails.RibbonCount, 1, 64) : 0;
        }
        if (state.TrailTracks == null)
        {
            return 0;
        }
        int count = 0;
        for (int i = 0; i < state.TrailTracks.Length; i++)
        {
            if (state.TrailTracks[i].Active && state.TrailTracks[i].Count > 0)
            {
                count++;
            }
        }
        return count;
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
            if (state.TrailTracks != null)
            {
                for (int t = 0; t < state.TrailTracks.Length; t++)
                {
                    state.TrailTracks[t].Reset();
                }
            }
            if (state.ParticleToTrailSlot != null)
            {
                Array.Fill(state.ParticleToTrailSlot, -1);
            }
            state.ActiveSubStreams.Clear();
            state.RngState = state.InitialSeed;
            state.ActiveCount = 0;
            state.EmitterElapsed = 0f;
            state.CycleTime = 0f;
            state.EmitAccumulator = 0f;
            state.HasCompletedNonLooping = false;
            state.StartDelayResolved = Math.Max(0f, state.Spec.StartDelay.Evaluate(0f, state.NextFloat()));
        }

        for (int i = 0; i < _emitters.Length; i++)
        {
            var state = _emitters[i];
            if (state.Spec.Prewarm && (state.Spec.Looping || IsLooping) && state.Spec.Duration > 0.01f && !IsAutonomousEmissionSuppressed(i))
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
            _subSpawnsThisStep = 0;
            StepEmitter(state, stepDt, forceLoop: true, suppressAutonomousEmission: false);
        }

        state.StartDelayResolved = savedDelay;
        state.EmitterElapsed = 0f;
        state.CycleTime = 0f;
        Array.Clear(state.BurstCyclesFired);
    }

    private void StepSingle(float dt)
    {
        SimulationTime += dt;
        _subSpawnsThisStep = 0;
        for (int i = 0; i < _emitters.Length; i++)
        {
            if (!_enabledMask[i])
            {
                continue;
            }
            bool suppressAuto = IsAutonomousEmissionSuppressed(i);
            StepEmitter(_emitters[i], dt, forceLoop: false, suppressAutonomousEmission: suppressAuto);
        }
        RecountActiveParticles();
    }

    private bool IsAutonomousEmissionSuppressed(int emitterIndex)
    {
        if ((uint)emitterIndex >= (uint)_emitters.Length || !_emitters[emitterIndex].Spec.IsSubEmitterTarget)
        {
            return false;
        }
        // Suppress autonomous time-based emission only while at least one enabled parent actively triggers Birth/Death on this target.
        for (int i = 0; i < _emitters.Length; i++)
        {
            if (i == emitterIndex || !_enabledMask[i])
            {
                continue;
            }
            var subs = _emitters[i].Spec.SubEmitters;
            if (!subs.Enabled || subs.SubEmitters.Count == 0)
            {
                continue;
            }
            for (int s = 0; s < subs.SubEmitters.Count; s++)
            {
                var entry = subs.SubEmitters[s];
                if (entry.TargetEmitterIndex == emitterIndex
                    && (entry.EventType == ParticleSubEmitterEventType.Birth || entry.EventType == ParticleSubEmitterEventType.Death))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private void StepEmitter(EmitterRuntimeState state, float dt, bool forceLoop, bool suppressAutonomousEmission)
    {
        var spec = state.Spec;
        float edt = dt * Math.Clamp(spec.SimulationSpeed, 0.01f, 50f);
        if (edt <= 0f)
        {
            return;
        }

        // 1. Update existing alive particles (and trails + Death sub-emitters)
        UpdateEmitterParticles(state, edt);

        // 1b. Emit from any active continuous Birth sub-emitter streams attached to live parent particles
        StepSubEmitterStreams(state, edt);

        if (suppressAutonomousEmission)
        {
            state.EmitterElapsed += edt;
            return;
        }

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

    private void SpawnParticle(
        EmitterRuntimeState state,
        float emitterNormTime,
        Vector3? parentWorldPos = null,
        ParticleSubEmitterSpec? subSpec = null,
        in SimulatedParticle parentParticle = default,
        int subDepth = 0,
        ulong visitedEmitterMask = 0UL)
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
        if (parentWorldPos.HasValue)
        {
            // Shift sampled shape offset to originate at the parent particle's world position
            worldPos = parentWorldPos.Value + (worldPos - state.EmitterWorldOrigin);
        }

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

        if (subSpec != null)
        {
            if (subSpec.InheritColor)
            {
                startColor *= parentParticle.CurrentColor;
            }
            if (subSpec.InheritSize)
            {
                baseSize = new Vector3(
                    MathF.Max(0.005f, baseSize.X * MathF.Abs(parentParticle.Size.X)),
                    MathF.Max(0.005f, baseSize.Y * MathF.Abs(parentParticle.Size.Y)),
                    MathF.Max(0.005f, baseSize.Z * MathF.Abs(parentParticle.Size.Z)));
            }
            if (subSpec.InheritRotation)
            {
                rotX += parentParticle.RotationXRad;
                rotY += parentParticle.RotationYRad;
                rotZ += parentParticle.RotationZRad;
            }
            if (subSpec.InheritLifetime && parentParticle.Lifetime > 0.05f)
            {
                lifetime = Math.Clamp(parentParticle.Lifetime, 0.05f, 120f);
            }
        }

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

        var spawned = new SimulatedParticle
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
        particles[slot] = spawned;

        state.ActiveCount++;
        TotalSpawnedCount++;

        // Attach trail ring-buffer track when PerParticle TrailModule is enabled
        if (state.TrailTracks != null && state.ParticleToTrailSlot != null)
        {
            AttachTrailToParticle(state, slot, in spawned, emitterNormTime);
        }

        // Fire Birth sub-emitters with cycle & depth guards
        if (spec.SubEmitters.Enabled && spec.SubEmitters.SubEmitters.Count > 0)
        {
            ulong nextVisited = state.EmitterIndex < 64
                ? (visitedEmitterMask | (1UL << state.EmitterIndex))
                : visitedEmitterMask;
            TriggerSubEmitters(state, slot, in spawned, ParticleSubEmitterEventType.Birth, subDepth, nextVisited);
        }
    }

    private static void AttachTrailToParticle(
        EmitterRuntimeState state,
        int particleSlot,
        in SimulatedParticle particle,
        float emitterNormTime)
    {
        var tracks = state.TrailTracks!;
        var map = state.ParticleToTrailSlot!;
        var trails = state.Spec.Trails;

        map[particleSlot] = -1;
        if (trails.Ratio <= 0f)
        {
            return;
        }
        if (trails.Ratio < 0.999f && state.NextFloat() > trails.Ratio)
        {
            return;
        }

        int trackSlot = -1;
        int oldestOrphanSlot = -1;
        float oldestOrphanAge = -1f;
        for (int t = 0; t < tracks.Length; t++)
        {
            if (!tracks[t].Active)
            {
                trackSlot = t;
                break;
            }
            if (tracks[t].OwnerParticleSlot < 0 && tracks[t].Count > 0)
            {
                float age = tracks[t].Points[tracks[t].Head].Age;
                if (age > oldestOrphanAge)
                {
                    oldestOrphanAge = age;
                    oldestOrphanSlot = t;
                }
            }
        }
        if (trackSlot < 0)
        {
            trackSlot = oldestOrphanSlot;
        }
        if (trackSlot < 0)
        {
            return;
        }

        float trailRand = state.NextFloat();
        float lifeMult = Math.Clamp(trails.Lifetime.Evaluate(emitterNormTime, trailRand), 0.01f, 100f);
        float trailLifetime = particle.Lifetime * lifeMult;
        if (trails.SizeAffectsLifetime)
        {
            float sizeScalar = (MathF.Abs(particle.BaseSize.X) + MathF.Abs(particle.BaseSize.Y)) * 0.5f;
            trailLifetime *= MathF.Max(0.05f, sizeScalar);
        }
        trailLifetime = Math.Clamp(trailLifetime, 0.02f, 60f);

        ref var track = ref tracks[trackSlot];
        track.Reset();
        track.OwnerParticleSlot = particleSlot;
        track.LastParticleColor = particle.CurrentColor;
        track.LastParticleSize = (MathF.Abs(particle.Size.X) + MathF.Abs(particle.Size.Y)) * 0.5f;
        track.LastParticleLifeT = 0f;
        track.TrailRand = trailRand;
        track.ResolvedLifetime = trailLifetime;
        track.Active = true;
        track.PushPoint(particle.Position, trailLifetime);
        map[particleSlot] = trackSlot;
    }

    private void TriggerSubEmitters(
        EmitterRuntimeState parentState,
        int parentParticleSlot,
        in SimulatedParticle parentParticle,
        ParticleSubEmitterEventType eventType,
        int currentDepth,
        ulong visitedEmitterMask)
    {
        if (currentDepth >= MaxSubEmitterDepth || _subSpawnsThisStep >= MaxSubSpawnsPerStep)
        {
            return;
        }

        var subList = parentState.Spec.SubEmitters.SubEmitters;
        for (int s = 0; s < subList.Count; s++)
        {
            if (_subSpawnsThisStep >= MaxSubSpawnsPerStep)
            {
                break;
            }

            var entry = subList[s];
            if (entry.EventType != eventType)
            {
                continue;
            }

            int targetIdx = entry.TargetEmitterIndex;
            if ((uint)targetIdx >= (uint)_emitters.Length || !_enabledMask[targetIdx])
            {
                continue;
            }

            // Cycle guard: prevent self-loops (A -> A) or mutual cycles (A -> B -> A)
            if (targetIdx < 64 && (visitedEmitterMask & (1UL << targetIdx)) != 0UL)
            {
                continue;
            }

            if (entry.EmitProbability <= 0f)
            {
                continue;
            }
            if (entry.EmitProbability < 0.999f && parentState.NextFloat() > entry.EmitProbability)
            {
                continue;
            }

            EmitSubEmitterBurst(_emitters[targetIdx], parentState.EmitterIndex, parentParticleSlot, in parentParticle, entry, currentDepth + 1, visitedEmitterMask);
        }
    }

    private void EmitSubEmitterBurst(
        EmitterRuntimeState targetState,
        int parentEmitterIndex,
        int parentParticleSlot,
        in SimulatedParticle parentParticle,
        ParticleSubEmitterSpec subSpec,
        int nextDepth,
        ulong visitedEmitterMask)
    {
        var targetSpec = targetState.Spec;
        int emitCount = 0;

        // Evaluate t=0 bursts configured on the sub-emitter (standard Unity explosion/splash sub-emitter pattern)
        var bursts = targetSpec.Bursts;
        for (int b = 0; b < bursts.Count; b++)
        {
            var burst = bursts[b];
            if (burst.Time <= 0.05f && (burst.Probability >= 0.999f || targetState.NextFloat() <= burst.Probability))
            {
                int c = (int)MathF.Round(burst.Count.Evaluate(0f, targetState.NextFloat()));
                emitCount += Math.Clamp(c, 0, 64);
            }
        }

        ulong nextVisited = targetState.EmitterIndex < 64
            ? (visitedEmitterMask | (1UL << targetState.EmitterIndex))
            : visitedEmitterMask;

        // In Unity, a looping Birth sub-emitter (or a rate-only Ribbon-trail Birth sub-emitter) emits continuously
        // via RateOverTime while its parent particle remains alive, following the parent particle's live position.
        bool shouldStream = subSpec.EventType == ParticleSubEmitterEventType.Birth
            && targetSpec.EmissionEnabled
            && targetSpec.RateOverTime.Scalar > 1e-4f
            && (targetSpec.Looping || (targetSpec.Trails.Enabled && targetSpec.Trails.Mode == 1 && targetSpec.Bursts.Count == 0));

        if (shouldStream && targetState.ActiveSubStreams.Count < MaxSubEmitterStreamsPerEmitter && nextDepth <= MaxSubEmitterDepth)
        {
            targetState.ActiveSubStreams.Add(new SubEmitterStream
            {
                ParentEmitterIndex = parentEmitterIndex,
                ParentParticleSlot = parentParticleSlot,
                LastParentAge = parentParticle.Age,
                AnchorWorldPos = parentParticle.Position,
                Elapsed = 0f,
                MaxDuration = targetSpec.Looping ? float.PositiveInfinity : MathF.Max(0.05f, targetSpec.Duration),
                EmitAccumulator = 0f,
                SubSpec = subSpec,
                Depth = nextDepth,
                VisitedMask = nextVisited,
                FollowParent = parentParticleSlot >= 0
            });
        }

        // If no t=0 burst fired, emit 1 particle at the parent position so both one-shot and rate-based sub-emitters emit immediately
        if (emitCount <= 0)
        {
            emitCount = 1;
        }

        int budget = MaxSubSpawnsPerStep - _subSpawnsThisStep;
        int freeSlots = Math.Max(0, targetState.Particles.Length - targetState.ActiveCount);
        int toSpawn = Math.Min(emitCount, Math.Min(budget, Math.Min(freeSlots, 64)));
        if (toSpawn <= 0)
        {
            return;
        }

        for (int k = 0; k < toSpawn; k++)
        {
            _subSpawnsThisStep++;
            SpawnParticle(
                targetState,
                emitterNormTime: 0f,
                parentWorldPos: parentParticle.Position,
                subSpec: subSpec,
                parentParticle: in parentParticle,
                subDepth: nextDepth,
                visitedEmitterMask: nextVisited);
        }
    }

    private void StepSubEmitterStreams(EmitterRuntimeState state, float edt)
    {
        var streams = state.ActiveSubStreams;
        if (streams.Count == 0)
        {
            return;
        }

        var spec = state.Spec;
        float duration = MathF.Max(0.05f, spec.Duration);

        for (int s = streams.Count - 1; s >= 0; s--)
        {
            var stream = streams[s];
            SimulatedParticle parentSnap = default;

            if (stream.FollowParent)
            {
                if ((uint)stream.ParentEmitterIndex >= (uint)_emitters.Length
                    || !_enabledMask[stream.ParentEmitterIndex])
                {
                    streams.RemoveAt(s);
                    continue;
                }

                var parentParticles = _emitters[stream.ParentEmitterIndex].Particles;
                if ((uint)stream.ParentParticleSlot >= (uint)parentParticles.Length)
                {
                    streams.RemoveAt(s);
                    continue;
                }

                ref readonly var parentPart = ref parentParticles[stream.ParentParticleSlot];
                // Terminate stream when parent particle dies or its slot is recycled by a younger particle
                if (!parentPart.Alive || parentPart.Age + 1e-5f < stream.LastParentAge)
                {
                    streams.RemoveAt(s);
                    continue;
                }

                stream.AnchorWorldPos = parentPart.Position;
                stream.LastParentAge = parentPart.Age;
                parentSnap = parentPart;
            }

            stream.Elapsed += edt;
            if (stream.Elapsed > stream.MaxDuration)
            {
                streams.RemoveAt(s);
                continue;
            }

            float normTime = spec.Looping
                ? ((stream.Elapsed % duration) / duration)
                : Math.Clamp(stream.Elapsed / duration, 0f, 1f);
            float rate = Math.Max(0f, spec.RateOverTime.Evaluate(normTime, state.NextFloat()));
            if (rate > 0f && spec.EmissionEnabled)
            {
                stream.EmitAccumulator += rate * edt;
                int wanted = (int)MathF.Floor(stream.EmitAccumulator);
                if (wanted > 0)
                {
                    stream.EmitAccumulator -= wanted;
                    int budget = MaxSubSpawnsPerStep - _subSpawnsThisStep;
                    int freeSlots = Math.Max(0, state.Particles.Length - state.ActiveCount);
                    int toSpawn = Math.Min(wanted, Math.Min(budget, Math.Min(freeSlots, 64)));
                    for (int k = 0; k < toSpawn; k++)
                    {
                        _subSpawnsThisStep++;
                        SpawnParticle(
                            state,
                            emitterNormTime: normTime,
                            parentWorldPos: stream.AnchorWorldPos,
                            subSpec: stream.SubSpec,
                            parentParticle: in parentSnap,
                            subDepth: stream.Depth,
                            visitedEmitterMask: stream.VisitedMask);
                    }
                }
            }

            streams[s] = stream;
        }
    }

    private void UpdateEmitterParticles(EmitterRuntimeState state, float edt)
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
        bool hasPerParticleTrails = state.TrailTracks != null && state.ParticleToTrailSlot != null;
        bool hasDeathSubEmitters = spec.SubEmitters.Enabled && spec.SubEmitters.SubEmitters.Count > 0;

        // 1. Age all active trail ring-buffer points and expire old vertices
        if (hasPerParticleTrails)
        {
            AgeTrailTracks(state.TrailTracks!, edt);
        }

        float minTrailDist = hasPerParticleTrails
            ? MathF.Max(0.005f, spec.Trails.MinVertexDistance * (spec.Trails.WorldSpace ? 1f : state.ParticleScale))
            : 0.2f;
        float minTrailDistSq = minTrailDist * minTrailDist;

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
                var dyingParticle = p;
                p.Alive = false;

                // Handle trail detachment or destruction on particle death
                if (hasPerParticleTrails)
                {
                    int tSlot = state.ParticleToTrailSlot![i];
                    if (tSlot >= 0)
                    {
                        state.ParticleToTrailSlot[i] = -1;
                        ref var track = ref state.TrailTracks![tSlot];
                        if (spec.Trails.DieWithParticles)
                        {
                            track.Reset();
                        }
                        else
                        {
                            // Keep trail alive until its vertices naturally age out
                            track.OwnerParticleSlot = -1;
                        }
                    }
                }

                // Trigger Death sub-emitters at the parent particle's final world position
                if (hasDeathSubEmitters)
                {
                    ulong visitedMask = state.EmitterIndex < 64 ? (1UL << state.EmitterIndex) : 0UL;
                    TriggerSubEmitters(state, parentParticleSlot: -1, in dyingParticle, ParticleSubEmitterEventType.Death, currentDepth: 0, visitedEmitterMask: visitedMask);
                }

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

            // Record trail vertex when particle has moved at least MinVertexDistance from newest sample
            if (hasPerParticleTrails)
            {
                int tSlot = state.ParticleToTrailSlot![i];
                if (tSlot >= 0)
                {
                    ref var track = ref state.TrailTracks![tSlot];
                    if (track.Active)
                    {
                        track.LastParticleColor = p.CurrentColor;
                        track.LastParticleSize = (MathF.Abs(p.Size.X) + MathF.Abs(p.Size.Y)) * 0.5f;
                        track.LastParticleLifeT = lifeT;

                        if (track.Count == 0)
                        {
                            track.PushPoint(p.Position, track.ResolvedLifetime);
                        }
                        else
                        {
                            var newest = track.GetNewest();
                            if ((p.Position - newest.Position).LengthSquared() >= minTrailDistSq)
                            {
                                track.PushPoint(p.Position, track.ResolvedLifetime);
                            }
                        }
                    }
                }
            }
        }

        state.ActiveCount = aliveCount;
    }

    private static void AgeTrailTracks(TrailTrack[] tracks, float edt)
    {
        for (int t = 0; t < tracks.Length; t++)
        {
            ref var track = ref tracks[t];
            if (!track.Active || track.Points == null)
            {
                continue;
            }

            int cap = track.Points.Length;
            for (int k = 0; k < track.Count; k++)
            {
                int idx = (track.Head + k) % cap;
                var v = track.Points[idx];
                track.Points[idx] = new SimulatedTrailVertex(v.Position, v.Age + edt, v.Lifetime);
            }

            while (track.Count > 0 && track.Points[track.Head].Age >= track.Points[track.Head].Lifetime)
            {
                track.Head = (track.Head + 1) % cap;
                track.Count--;
            }

            if (track.OwnerParticleSlot < 0 && track.Count < 2)
            {
                track.Reset();
            }
        }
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
