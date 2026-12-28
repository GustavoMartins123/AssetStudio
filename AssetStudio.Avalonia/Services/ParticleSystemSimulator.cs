#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Quaternion = System.Numerics.Quaternion;
using Vector2 = System.Numerics.Vector2;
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
    public int NextTileIndex;
    public float FrameBlend;
    public int MeshIndex;
    public long SpawnOrder;
    public int RibbonId;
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
    public const float CanonicalFixedStep = 1f / 60f;
    private const double CanonicalFixedStepDouble = 1.0 / 60.0;
    private const double SubStepTolerance = 1e-7;
    private const float Deg2Rad = MathF.PI / 180f;
    private const int InitialTrailPointCapacity = 16;
    private const int InitialParticleCapacity = 16;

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
        public int[]? VisitedChain;
        public int RibbonStreamId;
        public bool FollowParent;
    }

    private struct TrailTrack
    {
        public SimulatedTrailVertex[]? Points;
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
                Points = new SimulatedTrailVertex[InitialTrailPointCapacity];
            }
            int cap = Points.Length;
            if (Count == cap)
            {
                int newCap = cap * 2;
                var grown = new SimulatedTrailVertex[newCap];
                for (int i = 0; i < Count; i++)
                {
                    grown[i] = Points[(Head + i) % cap];
                }
                Points = grown;
                Head = 0;
                cap = newCap;
            }
            int tail = (Head + Count) % cap;
            Points[tail] = new SimulatedTrailVertex(pos, 0f, lifetime);
            Count++;
        }

        public readonly SimulatedTrailVertex GetNewest()
        {
            int idx = (Head + Count - 1) % Points!.Length;
            return Points[idx];
        }
    }

    private sealed class EmitterRuntimeState
    {
        public readonly int EmitterIndex;
        public readonly ParticleEmitterSpec Spec;
        public readonly int MaxCapacity;
        public SimulatedParticle[] Particles;
        public readonly int[] BurstCyclesFired;
        public readonly uint InitialSeed;
        public Matrix4x4 WorldMatrix;
        public Matrix4x4 WorldToLocal;
        public Matrix4x4 ShapeToWorld;
        public Quaternion EmitterWorldRotation;
        public Quaternion ShapeToWorldRotation;
        public Vector3 EmitterWorldOrigin;
        public float EmitterWorldScale;
        public float ParticleScale;
        // Trail storage is allocated only when Trails.Enabled is true in PerParticle mode.
        public readonly List<TrailTrack>? TrailTracks;
        public int[]? ParticleToTrailSlot;
        public readonly List<SubEmitterStream> ActiveSubStreams = new();
        public readonly HashSet<long> TriggerInsidePairs = new();
        public readonly float[]? ShapeTriangleCdf;

        public uint RngState;
        public int ActiveCount;
        public long NextSpawnOrder;
        public int NextSubStreamRibbonId = 1;
        public float EmitterElapsed;
        public float NoiseScrollAccum;
        public float CycleTime;
        public float StartDelayResolved;
        public float EmitAccumulator;
        public bool HasCompletedNonLooping;

        public EmitterRuntimeState(ParticleEmitterSpec spec, int emitterIndex)
        {
            EmitterIndex = emitterIndex;
            Spec = spec;
            MaxCapacity = Math.Max(0, spec.MaxParticles);
            int initialCap = MaxCapacity > 0 ? Math.Min(MaxCapacity, InitialParticleCapacity) : 0;
            Particles = initialCap > 0 ? new SimulatedParticle[initialCap] : Array.Empty<SimulatedParticle>();
            BurstCyclesFired = new int[spec.Bursts.Count];
            InitialSeed = ComputeDeterministicSeed(spec, emitterIndex);

            if (spec.Trails.Enabled && spec.Trails.Mode == 0 && MaxCapacity > 0)
            {
                TrailTracks = new List<TrailTrack>(initialCap);
                ParticleToTrailSlot = new int[initialCap];
                Array.Fill(ParticleToTrailSlot, -1);
            }

            if (spec.ShapeEnabled)
            {
                if (spec.ShapeType is ParticleShapeType.Mesh or ParticleShapeType.MeshRenderer or ParticleShapeType.SkinnedMeshRenderer
                    && spec.ShapeMesh is { TriangleIndices.Length: >= 3 } sm)
                {
                    ShapeTriangleCdf = BuildTriangleAreaCdf(sm.Vertices, sm.TriangleIndices);
                }
                else if (spec.ShapeType is ParticleShapeType.Sprite or ParticleShapeType.SpriteRenderer
                    && spec.ShapeSprite is { TriangleIndices.Length: >= 3 } ss)
                {
                    ShapeTriangleCdf = BuildTriangleAreaCdf(ss.Vertices, ss.TriangleIndices);
                }
            }

            UpdateTransform(spec.WorldMatrix, moveExistingParticles: false);
        }

        public int AllocateParticleSlot()
        {
            if (ActiveCount >= MaxCapacity)
            {
                return -1;
            }
            for (int i = 0; i < Particles.Length; i++)
            {
                if (!Particles[i].Alive)
                {
                    return i;
                }
            }
            if (Particles.Length >= MaxCapacity)
            {
                return -1;
            }
            int oldLen = Particles.Length;
            int newLen = oldLen == 0
                ? Math.Min(MaxCapacity, InitialParticleCapacity)
                : (int)Math.Min((long)MaxCapacity, (long)oldLen * 2L);
            Array.Resize(ref Particles, newLen);
            if (ParticleToTrailSlot != null)
            {
                Array.Resize(ref ParticleToTrailSlot, newLen);
                Array.Fill(ParticleToTrailSlot, -1, oldLen, newLen - oldLen);
            }
            return oldLen;
        }

        public void UpdateTransform(Matrix4x4 worldMatrix, bool moveExistingParticles = true)
        {
            if (moveExistingParticles && Particles.Length > 0 && ActiveCount > 0)
            {
                bool shouldMoveParticles = !Spec.WorldSimulationSpace
                    || (Spec.Trails.Enabled && Spec.Trails.Mode == 1 && (!Spec.Trails.WorldSpace || Spec.Trails.AttachRibbonsToTransform));
                if (shouldMoveParticles)
                {
                    var delta = WorldToLocal * worldMatrix;
                    for (int i = 0; i < Particles.Length; i++)
                    {
                        if (Particles[i].Alive)
                        {
                            Particles[i].Position = Vector3.Transform(Particles[i].Position, delta);
                            Particles[i].Velocity = Vector3.TransformNormal(Particles[i].Velocity, delta);
                            Particles[i].EffectiveVelocity = Vector3.TransformNormal(Particles[i].EffectiveVelocity, delta);
                        }
                    }
                }
            }

            WorldMatrix = worldMatrix;
            WorldToLocal = Matrix4x4.Invert(worldMatrix, out var inv) ? inv : Matrix4x4.Identity;
            EmitterWorldOrigin = Vector3.Transform(Vector3.Zero, worldMatrix);
            if (!Matrix4x4.Decompose(worldMatrix, out var wScale, out var wRot, out _))
            {
                wScale = Vector3.One;
                wRot = Quaternion.Identity;
            }
            EmitterWorldRotation = wRot.LengthSquared() > 1e-8f ? Quaternion.Normalize(wRot) : Quaternion.Identity;
            EmitterWorldScale = MathF.Max(1e-4f, (MathF.Abs(wScale.X) + MathF.Abs(wScale.Y) + MathF.Abs(wScale.Z)) / 3f);
            float localScaleAvg = MathF.Max(1e-4f, (MathF.Abs(Spec.LocalScale.X) + MathF.Abs(Spec.LocalScale.Y) + MathF.Abs(Spec.LocalScale.Z)) / 3f);
            ParticleScale = Spec.ScalingMode switch
            {
                1 => localScaleAvg,
                2 => 1f,
                _ => EmitterWorldScale
            };

            var shapeRot = CreateUnityEulerQuaternion(Spec.ShapeRotationDegrees);
            var shapeLocalMatrix = Matrix4x4.CreateScale(Spec.ShapeScale)
                * Matrix4x4.CreateFromQuaternion(shapeRot)
                * Matrix4x4.CreateTranslation(Spec.ShapePosition);
            if (Spec.ScalingMode == 1)
            {
                var localOnlyWorld = Matrix4x4.CreateScale(Spec.LocalScale)
                    * Matrix4x4.CreateFromQuaternion(EmitterWorldRotation)
                    * Matrix4x4.CreateTranslation(EmitterWorldOrigin);
                ShapeToWorld = shapeLocalMatrix * localOnlyWorld;
            }
            else
            {
                ShapeToWorld = shapeLocalMatrix * worldMatrix;
            }
            var combinedRot = Quaternion.Multiply(EmitterWorldRotation, shapeRot);
            ShapeToWorldRotation = combinedRot.LengthSquared() > 1e-8f ? Quaternion.Normalize(combinedRot) : Quaternion.Identity;
        }

        private static float[]? BuildTriangleAreaCdf(Vector3[] verts, int[] indices)
        {
            int triCount = indices.Length / 3;
            if (triCount <= 0 || verts.Length == 0)
            {
                return null;
            }
            var cdf = new float[triCount];
            double total = 0.0;
            for (int t = 0; t < triCount; t++)
            {
                int i0 = indices[t * 3];
                int i1 = indices[t * 3 + 1];
                int i2 = indices[t * 3 + 2];
                if ((uint)i0 < (uint)verts.Length && (uint)i1 < (uint)verts.Length && (uint)i2 < (uint)verts.Length)
                {
                    var e1 = verts[i1] - verts[i0];
                    var e2 = verts[i2] - verts[i0];
                    total += Vector3.Cross(e1, e2).Length() * 0.5;
                }
                cdf[t] = (float)total;
            }
            if (total <= 1e-10)
            {
                return null;
            }
            float inv = (float)(1.0 / total);
            for (int t = 0; t < triCount; t++)
            {
                cdf[t] *= inv;
            }
            cdf[triCount - 1] = 1f;
            return cdf;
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
    private readonly HashSet<int> _activeRecursionVisited = new();
    private readonly List<int> _ribbonIdsScratch = new();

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

    public void SetEmitterTransform(int emitterIndex, Matrix4x4 worldMatrix)
    {
        if ((uint)emitterIndex < (uint)_emitters.Length)
        {
            _emitters[emitterIndex].UpdateTransform(worldMatrix, moveExistingParticles: true);
        }
    }

    public void TriggerManualSubEmitter(int emitterIndex, Vector3 worldPosition, in SimulatedParticle parentParticle = default)
    {
        if ((uint)emitterIndex >= (uint)_emitters.Length || !_enabledMask[emitterIndex])
        {
            return;
        }
        var state = _emitters[emitterIndex];
        if (!state.Spec.SubEmitters.Enabled || state.Spec.SubEmitters.SubEmitters.Count == 0)
        {
            return;
        }
        var snap = parentParticle;
        if (!snap.Alive)
        {
            snap.Position = worldPosition;
            snap.CurrentColor = Vector4.One;
            snap.Size = Vector3.One;
        }
        bool added = _activeRecursionVisited.Add(emitterIndex);
        try
        {
            TriggerSubEmitters(state, parentParticleSlot: -1, in snap, ParticleSubEmitterEventType.Manual, _activeRecursionVisited);
        }
        finally
        {
            if (added)
            {
                _activeRecursionVisited.Remove(emitterIndex);
            }
        }
        RecountActiveParticles();
    }

    public Matrix4x4 GetEmitterWorldMatrix(int emitterIndex)
    {
        return (uint)emitterIndex < (uint)_emitters.Length
            ? _emitters[emitterIndex].WorldMatrix
            : Matrix4x4.Identity;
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
            return state.ActiveCount >= 2 ? CollectActiveRibbonIds(state, _ribbonIdsScratch) : 0;
        }
        return state.TrailTracks?.Count ?? 0;
    }

    private static int CollectActiveRibbonIds(EmitterRuntimeState state, List<int> outIds)
    {
        outIds.Clear();
        var particles = state.Particles;
        for (int p = 0; p < particles.Length; p++)
        {
            if (!particles[p].Alive)
            {
                continue;
            }
            int rid = particles[p].RibbonId;
            if (!outIds.Contains(rid))
            {
                outIds.Add(rid);
            }
        }
        outIds.Sort();
        return outIds.Count;
    }

    public int CopyTrailVertices(
        int emitterIndex,
        int trailIndex,
        Span<SimulatedTrailVertex> destination,
        out SimulatedTrailMetadata metadata)
    {
        return CopyTrailVerticesWithColors(emitterIndex, trailIndex, destination, Span<Vector4>.Empty, out metadata);
    }

    public int CopyTrailVerticesWithColors(
        int emitterIndex,
        int trailIndex,
        Span<SimulatedTrailVertex> destination,
        Span<Vector4> outParticleColors,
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

        // Mode 1: Ribbon mode grouped strictly by monotonic RibbonId and sorted by SpawnOrder.
        if (trails.Mode == 1)
        {
            if (state.ActiveCount < 2)
            {
                return 0;
            }
            int idCount = CollectActiveRibbonIds(state, _ribbonIdsScratch);
            if ((uint)trailIndex >= (uint)idCount)
            {
                return 0;
            }
            int targetRibbonId = _ribbonIdsScratch[trailIndex];

            var particles = state.Particles;
            int matchCount = 0;
            for (int p = 0; p < particles.Length; p++)
            {
                if (particles[p].Alive && particles[p].RibbonId == targetRibbonId)
                {
                    matchCount++;
                }
            }
            if (matchCount < 2)
            {
                return 0;
            }

            var pooled = ArrayPool<int>.Shared.Rent(matchCount);
            var orderKeys = ArrayPool<long>.Shared.Rent(matchCount);
            try
            {
                int found = 0;
                for (int p = 0; p < particles.Length; p++)
                {
                    if (particles[p].Alive && particles[p].RibbonId == targetRibbonId)
                    {
                        orderKeys[found] = particles[p].SpawnOrder;
                        pooled[found] = p;
                        found++;
                    }
                }

                // Sort ascending by SpawnOrder (oldest -> newest) in O(N log N).
                Array.Sort(orderKeys, pooled, 0, found);

                int start = found > destination.Length ? found - destination.Length : 0;
                int outLen = found - start;
                for (int k = 0; k < outLen; k++)
                {
                    ref readonly var part = ref particles[pooled[start + k]];
                    destination[k] = new SimulatedTrailVertex(part.Position, part.Age, MathF.Max(1e-4f, part.Lifetime));
                    if (k < outParticleColors.Length)
                    {
                        outParticleColors[k] = part.CurrentColor;
                    }
                }

                ref readonly var newestPart = ref particles[pooled[found - 1]];
                float avgSize = (MathF.Abs(newestPart.Size.X) + MathF.Abs(newestPart.Size.Y)) * 0.5f;
                float lifeT = newestPart.Lifetime > 1e-4f ? Math.Clamp(newestPart.Age / newestPart.Lifetime, 0f, 1f) : 0f;
                metadata = new SimulatedTrailMetadata(
                    newestPart.CurrentColor,
                    avgSize,
                    lifeT,
                    newestPart.ColorRand,
                    hasLiveHead: false,
                    liveHeadPosition: newestPart.Position);
                return outLen;
            }
            finally
            {
                ArrayPool<long>.Shared.Return(orderKeys);
                ArrayPool<int>.Shared.Return(pooled);
            }
        }

        // Mode 0: Per-particle position history ring buffer (stored in local space when WorldSpace is false).
        var tracks = state.TrailTracks;
        if (tracks == null || (uint)trailIndex >= (uint)tracks.Count)
        {
            return 0;
        }

        var track = tracks[trailIndex];
        if (!track.Active || track.Count == 0 || track.Points == null)
        {
            return 0;
        }

        bool localSpace = !trails.WorldSpace;
        bool hasLiveHead = false;
        Vector3 liveHeadWorldPos = Vector3.Zero;
        if (track.OwnerParticleSlot >= 0 && track.OwnerParticleSlot < state.Particles.Length)
        {
            ref readonly var owner = ref state.Particles[track.OwnerParticleSlot];
            if (owner.Alive)
            {
                var newestLocalOrWorld = track.GetNewest().Position;
                var newestWorld = localSpace ? Vector3.Transform(newestLocalOrWorld, state.WorldMatrix) : newestLocalOrWorld;
                if ((owner.Position - newestWorld).LengthSquared() > 1e-6f)
                {
                    hasLiveHead = true;
                    liveHeadWorldPos = owner.Position;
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
            var v = track.Points[srcIdx];
            var worldPos = localSpace ? Vector3.Transform(v.Position, state.WorldMatrix) : v.Position;
            destination[i] = new SimulatedTrailVertex(worldPos, v.Age, v.Lifetime);
            if (i < outParticleColors.Length)
            {
                outParticleColors[i] = track.LastParticleColor;
            }
        }

        int outCount = copyCount;
        if (hasLiveHead && outCount < destination.Length)
        {
            destination[outCount] = new SimulatedTrailVertex(liveHeadWorldPos, 0f, track.ResolvedLifetime);
            if (outCount < outParticleColors.Length)
            {
                outParticleColors[outCount] = track.LastParticleColor;
            }
            outCount++;
        }

        metadata = new SimulatedTrailMetadata(
            track.LastParticleColor,
            track.LastParticleSize,
            track.LastParticleLifeT,
            track.TrailRand,
            hasLiveHead,
            liveHeadWorldPos);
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
            return state.ActiveCount >= 2 ? CollectActiveRibbonIds(state, _ribbonIdsScratch) : 0;
        }
        if (state.TrailTracks == null)
        {
            return 0;
        }
        int count = 0;
        for (int i = 0; i < state.TrailTracks.Count; i++)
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
                for (int t = 0; t < state.TrailTracks.Count; t++)
                {
                    var tr = state.TrailTracks[t];
                    tr.Reset();
                    state.TrailTracks[t] = tr;
                }
            }
            if (state.ParticleToTrailSlot != null)
            {
                Array.Fill(state.ParticleToTrailSlot, -1);
            }
            state.ActiveSubStreams.Clear();
            state.TriggerInsidePairs.Clear();
            state.RngState = state.InitialSeed;
            state.ActiveCount = 0;
            state.NextSpawnOrder = 0;
            state.NextSubStreamRibbonId = 1;
            state.EmitterElapsed = 0f;
            state.NoiseScrollAccum = 0f;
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

        AdvanceCanonical(dt);
    }

    public void SeekTo(float targetTimeSeconds)
    {
        float clamped = float.IsFinite(targetTimeSeconds) ? Math.Max(0f, targetTimeSeconds) : 0f;
        Reset();
        if (clamped <= 0f)
        {
            return;
        }

        AdvanceCanonical(clamped);
        SimulationTime = clamped;
    }

    private static void SplitCanonicalSteps(double totalSeconds, out long fullSteps, out double remainder)
    {
        double exactSteps = totalSeconds / CanonicalFixedStepDouble;
        if (!double.IsFinite(exactSteps) || exactSteps <= 0.0)
        {
            fullSteps = 0;
            remainder = 0.0;
            return;
        }
        if (exactSteps < long.MaxValue)
        {
            long nearest = (long)Math.Round(exactSteps);
            if (nearest >= 0 && Math.Abs(totalSeconds - nearest * CanonicalFixedStepDouble) <= SubStepTolerance)
            {
                fullSteps = nearest;
                remainder = 0.0;
                return;
            }
        }

        double canonicalFloatAsDouble = CanonicalFixedStep;
        double floatSteps = totalSeconds / canonicalFloatAsDouble;
        if (double.IsFinite(floatSteps) && floatSteps >= 0.0 && floatSteps < long.MaxValue)
        {
            long nearestFloat = (long)Math.Round(floatSteps);
            if (nearestFloat >= 0 && totalSeconds == (float)(nearestFloat * canonicalFloatAsDouble))
            {
                fullSteps = nearestFloat;
                remainder = 0.0;
                return;
            }
        }

        fullSteps = (long)Math.Floor(exactSteps);
        remainder = totalSeconds - fullSteps * CanonicalFixedStepDouble;
        if (remainder >= CanonicalFixedStepDouble - SubStepTolerance)
        {
            fullSteps++;
            remainder = 0.0;
        }
    }

    private void AdvanceCanonical(double totalSeconds)
    {
        if (totalSeconds <= 0.0)
        {
            return;
        }
        SplitCanonicalSteps(totalSeconds, out long fullSteps, out double remainder);

        for (long s = 0; s < fullSteps; s++)
        {
            StepSingle(CanonicalFixedStep);
        }
        if (remainder > SubStepTolerance)
        {
            StepSingle((float)remainder);
        }
    }

    private void PrewarmEmitter(EmitterRuntimeState state)
    {
        float duration = state.Spec.Duration;
        if (!float.IsFinite(duration) || duration <= 0f)
        {
            return;
        }
        float simSpeed = float.IsFinite(state.Spec.SimulationSpeed) ? MathF.Max(0f, state.Spec.SimulationSpeed) : 1f;
        if (simSpeed <= 0f)
        {
            return;
        }

        float savedDelay = state.StartDelayResolved;
        state.StartDelayResolved = 0f;

        double wallDuration = duration / (double)simSpeed;
        SplitCanonicalSteps(wallDuration, out long fullSteps, out double remainder);

        for (long s = 0; s < fullSteps; s++)
        {
            StepEmitter(state, CanonicalFixedStep, forceLoop: true, suppressAutonomousEmission: false);
        }
        if (remainder > SubStepTolerance)
        {
            StepEmitter(state, (float)remainder, forceLoop: true, suppressAutonomousEmission: false);
        }

        state.StartDelayResolved = savedDelay;
        state.EmitterElapsed = 0f;
        state.NoiseScrollAccum = 0f;
        state.CycleTime = 0f;
        Array.Clear(state.BurstCyclesFired);
    }

    private void StepSingle(float dt)
    {
        SimulationTime += dt;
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
        float simSpeed = float.IsFinite(spec.SimulationSpeed) ? MathF.Max(0f, spec.SimulationSpeed) : 1f;
        float edt = dt * simSpeed;
        if (edt <= 0f)
        {
            return;
        }

        // Update existing particles, trails, collisions, triggers, and Death sub-emitters.
        UpdateEmitterParticles(state, edt);

        // Emit from active continuous Birth sub-emitter streams attached to live parent particles.
        StepSubEmitterStreams(state, edt);

        if (suppressAutonomousEmission)
        {
            state.EmitterElapsed += edt;
            return;
        }

        // Advance emitter clock and spawn new particles.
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

        float duration = MathF.Max(1e-4f, spec.Duration);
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
                int freeSlots = Math.Max(0, state.MaxCapacity - state.ActiveCount);
                int spawnCount = Math.Min(toSpawn, freeSlots);
                for (int k = 0; k < spawnCount; k++)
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
            float repeatInterval = MathF.Max(1e-4f, burst.RepeatInterval);
            int maxCycles = burst.CycleCount <= 0
                ? (int)MathF.Floor(MathF.Max(0f, duration - burst.Time) / repeatInterval) + 1
                : burst.CycleCount;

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
                        int burstCount = Math.Max(0, (int)MathF.Round(burst.Count.Evaluate(burstNorm, state.NextFloat())));
                        int freeSlots = Math.Max(0, state.MaxCapacity - state.ActiveCount);
                        int spawnCount = Math.Min(burstCount, freeSlots);
                        for (int k = 0; k < spawnCount; k++)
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
        int ribbonStreamId = -1)
    {
        int slot = state.AllocateParticleSlot();
        if (slot < 0)
        {
            return;
        }
        var particles = state.Particles;

        var spec = state.Spec;
        SampleShape(state, out var worldPos, out var worldDir);
        if (parentWorldPos.HasValue)
        {
            worldPos = parentWorldPos.Value + (worldPos - state.EmitterWorldOrigin);
        }

        float rawLifetime = spec.StartLifetime.Evaluate(emitterNormTime, state.NextFloat());
        float lifetime = float.IsFinite(rawLifetime) && rawLifetime > 1e-4f ? rawLifetime : 1e-4f;
        float startSpeed = spec.StartSpeed.Evaluate(emitterNormTime, state.NextFloat());

        Vector3 baseSize;
        if (spec.Size3D)
        {
            baseSize = new Vector3(
                MathF.Max(1e-4f, spec.StartSizeX.Evaluate(emitterNormTime, state.NextFloat())),
                MathF.Max(1e-4f, spec.StartSizeY.Evaluate(emitterNormTime, state.NextFloat())),
                MathF.Max(1e-4f, spec.StartSizeZ.Evaluate(emitterNormTime, state.NextFloat())));
        }
        else
        {
            float s = MathF.Max(1e-4f, spec.StartSizeX.Evaluate(emitterNormTime, state.NextFloat()));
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
                    MathF.Max(1e-4f, baseSize.X * MathF.Abs(parentParticle.Size.X)),
                    MathF.Max(1e-4f, baseSize.Y * MathF.Abs(parentParticle.Size.Y)),
                    MathF.Max(1e-4f, baseSize.Z * MathF.Abs(parentParticle.Size.Z)));
            }
            if (subSpec.InheritRotation)
            {
                rotX += parentParticle.RotationXRad;
                rotY += parentParticle.RotationYRad;
                rotZ += parentParticle.RotationZRad;
            }
            if (subSpec.InheritLifetime && parentParticle.Lifetime > 1e-4f)
            {
                lifetime = parentParticle.Lifetime;
            }
        }

        float colorRand = state.NextFloat();
        float sizeRand = state.NextFloat();
        float rotRand = state.NextFloat();
        float uvRand = state.NextFloat();
        float meshRand = state.NextFloat();
        int meshIndex = SelectMeshIndex(spec, meshRand);

        var initialColor = spec.ColorOverLifetime.Enabled
            ? startColor * spec.ColorOverLifetime.Gradient.Evaluate(0f, colorRand)
            : startColor;

        var initialSize = EvaluateSizeOverLifetime(spec, baseSize, 0f, sizeRand);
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

        EvaluateUvFrame(
            spec,
            lifeT: 0f,
            age: 0f,
            speed: initialEffectiveVel.Length(),
            uvRand,
            meshIndex,
            out int initialTile,
            out int initialNextTile,
            out float initialBlend);

        long spawnOrder = state.NextSpawnOrder++;
        int ribbonCount = Math.Max(1, spec.Trails.RibbonCount);
        int ribbonId = ribbonStreamId >= 0 && spec.Trails.SplitSubEmitterRibbons
            ? ribbonStreamId
            : (int)(spawnOrder % ribbonCount);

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
            NextTileIndex = initialNextTile,
            FrameBlend = initialBlend,
            MeshIndex = meshIndex,
            SpawnOrder = spawnOrder,
            RibbonId = ribbonId,
            Alive = true
        };
        particles[slot] = spawned;

        state.ActiveCount++;
        TotalSpawnedCount++;

        if (state.TrailTracks != null && state.ParticleToTrailSlot != null)
        {
            AttachTrailToParticle(state, slot, in spawned, emitterNormTime);
        }

        if (spec.SubEmitters.Enabled && spec.SubEmitters.SubEmitters.Count > 0)
        {
            bool addedSelf = _activeRecursionVisited.Add(state.EmitterIndex);
            try
            {
                TriggerSubEmitters(state, slot, in spawned, ParticleSubEmitterEventType.Birth, _activeRecursionVisited);
            }
            finally
            {
                if (addedSelf)
                {
                    _activeRecursionVisited.Remove(state.EmitterIndex);
                }
            }
        }
    }

    private static int SelectMeshIndex(ParticleEmitterSpec spec, float rand)
    {
        int count = spec.Meshes.Count;
        if (count <= 1)
        {
            return 0;
        }
        if (spec.MeshDistribution == ParticleMeshDistribution.NonUniformRandom)
        {
            float w0 = count > 0 ? MathF.Max(0f, spec.MeshWeighting.X) : 0f;
            float w1 = count > 1 ? MathF.Max(0f, spec.MeshWeighting.Y) : 0f;
            float w2 = count > 2 ? MathF.Max(0f, spec.MeshWeighting.Z) : 0f;
            float w3 = count > 3 ? MathF.Max(0f, spec.MeshWeighting.W) : 0f;
            float sum = w0 + w1 + w2 + w3;
            if (sum > 1e-6f)
            {
                float pick = rand * sum;
                if (pick < w0) return 0;
                pick -= w0;
                if (pick < w1) return 1;
                pick -= w1;
                if (pick < w2) return 2;
                return Math.Min(3, count - 1);
            }
        }
        return Math.Clamp((int)MathF.Floor(rand * count), 0, count - 1);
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
        for (int t = 0; t < tracks.Count; t++)
        {
            if (!tracks[t].Active)
            {
                trackSlot = t;
                break;
            }
        }
        if (trackSlot < 0)
        {
            trackSlot = tracks.Count;
            tracks.Add(new TrailTrack { OwnerParticleSlot = -1 });
        }

        float trailRand = state.NextFloat();
        float lifeMult = MathF.Max(1e-4f, trails.Lifetime.Evaluate(emitterNormTime, trailRand));
        float trailLifetime = particle.Lifetime * lifeMult;
        if (trails.SizeAffectsLifetime)
        {
            float sizeScalar = (MathF.Abs(particle.BaseSize.X) + MathF.Abs(particle.BaseSize.Y)) * 0.5f;
            trailLifetime *= MathF.Max(1e-4f, sizeScalar);
        }
        trailLifetime = float.IsFinite(trailLifetime) && trailLifetime > 1e-4f ? trailLifetime : 1e-4f;

        var track = tracks[trackSlot];
        track.Reset();
        track.OwnerParticleSlot = particleSlot;
        track.LastParticleColor = particle.CurrentColor;
        track.LastParticleSize = (MathF.Abs(particle.Size.X) + MathF.Abs(particle.Size.Y)) * 0.5f;
        track.LastParticleLifeT = 0f;
        track.TrailRand = trailRand;
        track.ResolvedLifetime = trailLifetime;
        track.Active = true;
        var initialPos = trails.WorldSpace
            ? particle.Position
            : Vector3.Transform(particle.Position, state.WorldToLocal);
        track.PushPoint(initialPos, trailLifetime);
        tracks[trackSlot] = track;
        map[particleSlot] = trackSlot;
    }

    private void TriggerSubEmitters(
        EmitterRuntimeState parentState,
        int parentParticleSlot,
        in SimulatedParticle parentParticle,
        ParticleSubEmitterEventType eventType,
        HashSet<int> visitedEmitters)
    {
        var subList = parentState.Spec.SubEmitters.SubEmitters;
        for (int s = 0; s < subList.Count; s++)
        {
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

            // Cycle guard across an unbounded set of emitters.
            if (visitedEmitters.Contains(targetIdx))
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

            EmitSubEmitterBurst(_emitters[targetIdx], parentState.EmitterIndex, parentParticleSlot, in parentParticle, entry, visitedEmitters);
        }
    }

    private void EmitSubEmitterBurst(
        EmitterRuntimeState targetState,
        int parentEmitterIndex,
        int parentParticleSlot,
        in SimulatedParticle parentParticle,
        ParticleSubEmitterSpec subSpec,
        HashSet<int> visitedEmitters)
    {
        var targetSpec = targetState.Spec;
        int emitCount = 0;

        var bursts = targetSpec.Bursts;
        for (int b = 0; b < bursts.Count; b++)
        {
            var burst = bursts[b];
            if (burst.Time <= 0.05f && (burst.Probability >= 0.999f || targetState.NextFloat() <= burst.Probability))
            {
                int c = Math.Max(0, (int)MathF.Round(burst.Count.Evaluate(0f, targetState.NextFloat())));
                emitCount += c;
            }
        }

        int streamRibbonId = targetSpec.Trails.SplitSubEmitterRibbons
            ? Math.Max(1, targetSpec.Trails.RibbonCount) + targetState.NextSubStreamRibbonId++
            : -1;

        bool addedTarget = visitedEmitters.Add(targetState.EmitterIndex);
        try
        {
            bool shouldStream = subSpec.EventType == ParticleSubEmitterEventType.Birth
                && targetSpec.EmissionEnabled
                && targetSpec.RateOverTime.Scalar > 1e-4f
                && (targetSpec.Looping || (targetSpec.Trails.Enabled && targetSpec.Trails.Mode == 1 && targetSpec.Bursts.Count == 0));

            if (shouldStream)
            {
                var chain = new int[visitedEmitters.Count];
                visitedEmitters.CopyTo(chain);
                targetState.ActiveSubStreams.Add(new SubEmitterStream
                {
                    ParentEmitterIndex = parentEmitterIndex,
                    ParentParticleSlot = parentParticleSlot,
                    LastParentAge = parentParticle.Age,
                    AnchorWorldPos = parentParticle.Position,
                    Elapsed = 0f,
                    MaxDuration = targetSpec.Looping ? float.PositiveInfinity : MathF.Max(1e-4f, targetSpec.Duration),
                    EmitAccumulator = 0f,
                    SubSpec = subSpec,
                    VisitedChain = chain,
                    RibbonStreamId = streamRibbonId,
                    FollowParent = parentParticleSlot >= 0
                });
            }

            if (emitCount <= 0)
            {
                emitCount = 1;
            }

            int freeSlots = Math.Max(0, targetState.MaxCapacity - targetState.ActiveCount);
            int toSpawn = Math.Min(emitCount, freeSlots);
            for (int k = 0; k < toSpawn; k++)
            {
                SpawnParticle(
                    targetState,
                    emitterNormTime: 0f,
                    parentWorldPos: parentParticle.Position,
                    subSpec: subSpec,
                    parentParticle: in parentParticle,
                    ribbonStreamId: streamRibbonId);
            }
        }
        finally
        {
            if (addedTarget)
            {
                visitedEmitters.Remove(targetState.EmitterIndex);
            }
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
        float duration = MathF.Max(1e-4f, spec.Duration);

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
                    int freeSlots = Math.Max(0, state.MaxCapacity - state.ActiveCount);
                    int toSpawn = Math.Min(wanted, freeSlots);
                    if (toSpawn > 0)
                    {
                        var addedIds = new List<int>(stream.VisitedChain?.Length ?? 0);
                        if (stream.VisitedChain != null)
                        {
                            for (int c = 0; c < stream.VisitedChain.Length; c++)
                            {
                                if (_activeRecursionVisited.Add(stream.VisitedChain[c]))
                                {
                                    addedIds.Add(stream.VisitedChain[c]);
                                }
                            }
                        }
                        try
                        {
                            for (int k = 0; k < toSpawn; k++)
                            {
                                SpawnParticle(
                                    state,
                                    emitterNormTime: normTime,
                                    parentWorldPos: stream.AnchorWorldPos,
                                    subSpec: stream.SubSpec,
                                    parentParticle: in parentSnap,
                                    ribbonStreamId: stream.RibbonStreamId);
                            }
                        }
                        finally
                        {
                            for (int c = 0; c < addedIds.Count; c++)
                            {
                                _activeRecursionVisited.Remove(addedIds[c]);
                            }
                        }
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
        bool hasSubEmitters = spec.SubEmitters.Enabled && spec.SubEmitters.SubEmitters.Count > 0;
        bool hasCollision = spec.Collision.Enabled && spec.Collision.Planes.Count > 0;
        bool hasTrigger = spec.Trigger.Enabled && spec.Trigger.Colliders.Count > 0;

        if (hasPerParticleTrails)
        {
            AgeTrailTracks(state.TrailTracks!, edt);
        }

        bool localSpaceTrails = hasPerParticleTrails && !spec.Trails.WorldSpace;
        float minTrailDist = hasPerParticleTrails
            ? MathF.Max(1e-4f, spec.Trails.MinVertexDistance * (spec.Trails.WorldSpace ? 1f : state.ParticleScale))
            : 0.2f;
        float minTrailDistSq = minTrailDist * minTrailDist;

        float noiseScrollSpeed = 0f;
        if (hasNoise)
        {
            float emitterDuration = MathF.Max(1e-4f, spec.Duration);
            float emitterNorm = Math.Clamp(state.CycleTime / emitterDuration, 0f, 1f);
            var scrollCurve = spec.Noise.ScrollSpeedCurve;
            bool hasCurveOverride = scrollCurve.Mode != ParticleMinMaxCurve.ModeConstant || MathF.Abs(scrollCurve.Scalar) > 1e-6f;
            noiseScrollSpeed = hasCurveOverride
                ? scrollCurve.Evaluate(emitterNorm, 0.5f)
                : spec.Noise.ScrollSpeed;
            if (!float.IsFinite(noiseScrollSpeed)) noiseScrollSpeed = 0f;
            state.NoiseScrollAccum += noiseScrollSpeed * edt;
        }
        float noiseScroll = state.NoiseScrollAccum;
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
                if (hasTrigger)
                {
                    ClearTriggerPairsForParticle(state.TriggerInsidePairs, i, spec.Trigger.Colliders.Count);
                }

                if (hasPerParticleTrails)
                {
                    int tSlot = state.ParticleToTrailSlot![i];
                    if (tSlot >= 0)
                    {
                        state.ParticleToTrailSlot[i] = -1;
                        var track = state.TrailTracks![tSlot];
                        if (spec.Trails.DieWithParticles)
                        {
                            track.Reset();
                        }
                        else
                        {
                            track.OwnerParticleSlot = -1;
                        }
                        state.TrailTracks[tSlot] = track;
                    }
                }

                if (hasSubEmitters)
                {
                    bool addedSelf = _activeRecursionVisited.Add(state.EmitterIndex);
                    try
                    {
                        TriggerSubEmitters(state, parentParticleSlot: -1, in dyingParticle, ParticleSubEmitterEventType.Death, _activeRecursionVisited);
                    }
                    finally
                    {
                        if (addedSelf)
                        {
                            _activeRecursionVisited.Remove(state.EmitterIndex);
                        }
                    }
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

            // Noise turbulence (multi-octave gradient curl with separate axes and position/rotation/size amounts)
            float noiseSizeOffset = 0f;
            if (hasNoise)
            {
                float sx = spec.Noise.Strength.Evaluate(lifeT, p.SizeRand);
                float sy = spec.Noise.SeparateAxes ? spec.Noise.StrengthY.Evaluate(lifeT, p.SizeRand) : sx;
                float sz = spec.Noise.SeparateAxes ? spec.Noise.StrengthZ.Evaluate(lifeT, p.SizeRand) : sx;
                if (MathF.Abs(sx) > 1e-5f || MathF.Abs(sy) > 1e-5f || MathF.Abs(sz) > 1e-5f)
                {
                    var turbulence = EvaluateCurlNoise(p.Position * noiseFreq, noiseScroll, spec.Noise);
                    var scaled = new Vector3(turbulence.X * sx, turbulence.Y * sy, turbulence.Z * sz);
                    float posAmt = spec.Noise.PositionAmount.Evaluate(lifeT, p.SizeRand);
                    if (MathF.Abs(posAmt) > 1e-5f)
                    {
                        p.Position += scaled * (posAmt * state.ParticleScale * edt);
                    }
                    float rotAmt = spec.Noise.RotationAmount.Evaluate(lifeT, p.RotRand);
                    if (MathF.Abs(rotAmt) > 1e-5f)
                    {
                        p.RotationZRad += scaled.Z * rotAmt * edt;
                    }
                    noiseSizeOffset = spec.Noise.SizeAmount.Evaluate(lifeT, p.SizeRand) * scaled.X;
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
            else
            {
                p.Size = p.BaseSize;
            }
            if (MathF.Abs(noiseSizeOffset) > 1e-5f)
            {
                float sizeMod = MathF.Max(0.05f, 1f + noiseSizeOffset * 0.25f);
                p.Size *= sizeMod;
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

            // Collision planes and Collision sub-emitters
            bool killedByCollisionOrTrigger = false;
            if (hasCollision)
            {
                var col = spec.Collision;
                float radius = MathF.Max(0f, (MathF.Abs(p.Size.X) + MathF.Abs(p.Size.Y)) * 0.25f * col.RadiusScale);
                for (int pl = 0; pl < col.Planes.Count; pl++)
                {
                    var plane = col.Planes[pl];
                    float nLenSq = plane.Normal.LengthSquared();
                    var n = nLenSq > 1e-8f ? plane.Normal / MathF.Sqrt(nLenSq) : Vector3.UnitY;
                    float dist = Vector3.Dot(p.Position - plane.Point, n);
                    if (dist < radius)
                    {
                        p.Position += n * (radius - dist);
                        float vn = Vector3.Dot(p.Velocity, n);
                        if (vn < 0f)
                        {
                            float bounce = MathF.Max(0f, col.Bounce.Evaluate(lifeT, p.SizeRand));
                            float dampen = Math.Clamp(col.Dampen.Evaluate(lifeT, p.SizeRand), 0f, 1f);
                            var normalVel = n * vn;
                            var tangentVel = p.Velocity - normalVel;
                            p.Velocity = tangentVel * (1f - dampen) - normalVel * bounce;
                        }
                        float lifeLoss = Math.Clamp(col.LifetimeLoss.Evaluate(lifeT, p.SizeRand), 0f, 1f);
                        p.Age += p.Lifetime * lifeLoss;
                        float speedAfter = p.Velocity.Length();
                        if (hasSubEmitters)
                        {
                            var colSnap = p;
                            bool addedSelf = _activeRecursionVisited.Add(state.EmitterIndex);
                            try
                            {
                                TriggerSubEmitters(state, i, in colSnap, ParticleSubEmitterEventType.Collision, _activeRecursionVisited);
                            }
                            finally
                            {
                                if (addedSelf)
                                {
                                    _activeRecursionVisited.Remove(state.EmitterIndex);
                                }
                            }
                        }
                        if (p.Age >= p.Lifetime || speedAfter < col.MinKillSpeed || speedAfter > col.MaxKillSpeed)
                        {
                            killedByCollisionOrTrigger = true;
                            break;
                        }
                    }
                }
            }

            // Trigger volumes and Trigger sub-emitters
            if (!killedByCollisionOrTrigger && hasTrigger)
            {
                var trig = spec.Trigger;
                float radius = MathF.Max(0f, (MathF.Abs(p.Size.X) + MathF.Abs(p.Size.Y)) * 0.25f * trig.RadiusScale);
                for (int c = 0; c < trig.Colliders.Count; c++)
                {
                    var vol = trig.Colliders[c];
                    bool inside = IsPointInsideTrigger(p.Position, radius, in vol);
                    long pairKey = ((long)i << 32) | (uint)c;
                    bool wasInside = state.TriggerInsidePairs.Contains(pairKey);
                    ParticleTriggerAction action = ParticleTriggerAction.Ignore;
                    if (inside && !wasInside)
                    {
                        state.TriggerInsidePairs.Add(pairKey);
                        action = trig.Enter;
                    }
                    else if (!inside && wasInside)
                    {
                        state.TriggerInsidePairs.Remove(pairKey);
                        action = trig.Exit;
                    }
                    else if (inside)
                    {
                        action = trig.Inside;
                    }
                    else
                    {
                        action = trig.Outside;
                    }

                    if (action == ParticleTriggerAction.Kill)
                    {
                        killedByCollisionOrTrigger = true;
                        break;
                    }
                    if (action == ParticleTriggerAction.Callback && hasSubEmitters)
                    {
                        var trigSnap = p;
                        bool addedSelf = _activeRecursionVisited.Add(state.EmitterIndex);
                        try
                        {
                            TriggerSubEmitters(state, i, in trigSnap, ParticleSubEmitterEventType.Trigger, _activeRecursionVisited);
                        }
                        finally
                        {
                            if (addedSelf)
                            {
                                _activeRecursionVisited.Remove(state.EmitterIndex);
                            }
                        }
                    }
                }
            }

            if (killedByCollisionOrTrigger)
            {
                var deadSnap = p;
                p.Alive = false;
                aliveCount--;
                if (hasTrigger)
                {
                    ClearTriggerPairsForParticle(state.TriggerInsidePairs, i, spec.Trigger.Colliders.Count);
                }
                if (hasPerParticleTrails)
                {
                    int tSlot = state.ParticleToTrailSlot![i];
                    if (tSlot >= 0)
                    {
                        state.ParticleToTrailSlot[i] = -1;
                        var track = state.TrailTracks![tSlot];
                        if (spec.Trails.DieWithParticles)
                        {
                            track.Reset();
                        }
                        else
                        {
                            track.OwnerParticleSlot = -1;
                        }
                        state.TrailTracks[tSlot] = track;
                    }
                }
                if (hasSubEmitters)
                {
                    bool addedSelf = _activeRecursionVisited.Add(state.EmitterIndex);
                    try
                    {
                        TriggerSubEmitters(state, parentParticleSlot: -1, in deadSnap, ParticleSubEmitterEventType.Death, _activeRecursionVisited);
                    }
                    finally
                    {
                        if (addedSelf)
                        {
                            _activeRecursionVisited.Remove(state.EmitterIndex);
                        }
                    }
                }
                continue;
            }

            // Texture Sheet Animation (smooth flipbook interpolation)
            if (hasUv)
            {
                EvaluateUvFrame(
                    spec,
                    lifeT,
                    p.Age,
                    effectiveVelocity.Length(),
                    p.UvRand,
                    p.MeshIndex,
                    out p.CurrentTileIndex,
                    out p.NextTileIndex,
                    out p.FrameBlend);
            }

            // Record trail vertex when particle has moved at least MinVertexDistance from newest sample
            if (hasPerParticleTrails)
            {
                int tSlot = state.ParticleToTrailSlot![i];
                if (tSlot >= 0)
                {
                    var track = state.TrailTracks![tSlot];
                    if (track.Active)
                    {
                        track.LastParticleColor = p.CurrentColor;
                        track.LastParticleSize = (MathF.Abs(p.Size.X) + MathF.Abs(p.Size.Y)) * 0.5f;
                        track.LastParticleLifeT = lifeT;

                        var samplePos = localSpaceTrails
                            ? Vector3.Transform(p.Position, state.WorldToLocal)
                            : p.Position;
                        if (track.Count == 0)
                        {
                            track.PushPoint(samplePos, track.ResolvedLifetime);
                        }
                        else
                        {
                            var newest = track.GetNewest();
                            if ((samplePos - newest.Position).LengthSquared() >= minTrailDistSq)
                            {
                                track.PushPoint(samplePos, track.ResolvedLifetime);
                            }
                        }
                        state.TrailTracks[tSlot] = track;
                    }
                }
            }
        }

        state.ActiveCount = aliveCount;
    }

    private static bool IsPointInsideTrigger(Vector3 point, float radius, in ParticleTriggerVolume volume)
    {
        var d = point - volume.Center;
        if (volume.Rotation.LengthSquared() > 1e-8f)
        {
            var invRot = Quaternion.Inverse(Quaternion.Normalize(volume.Rotation));
            d = Vector3.Transform(d, invRot);
        }
        if (volume.IsSphere)
        {
            float r = MathF.Max(0f, volume.HalfExtentsOrRadius.X + radius);
            return d.LengthSquared() <= r * r;
        }
        return MathF.Abs(d.X) <= volume.HalfExtentsOrRadius.X + radius
            && MathF.Abs(d.Y) <= volume.HalfExtentsOrRadius.Y + radius
            && MathF.Abs(d.Z) <= volume.HalfExtentsOrRadius.Z + radius;
    }

    private static void ClearTriggerPairsForParticle(HashSet<long> pairs, int particleSlot, int colliderCount)
    {
        if (pairs.Count == 0)
        {
            return;
        }
        for (int c = 0; c < colliderCount; c++)
        {
            pairs.Remove(((long)particleSlot << 32) | (uint)c);
        }
    }

    private static void AgeTrailTracks(List<TrailTrack> tracks, float edt)
    {
        for (int t = 0; t < tracks.Count; t++)
        {
            var track = tracks[t];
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
            tracks[t] = track;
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

    private static void EvaluateUvFrame(
        ParticleEmitterSpec spec,
        float lifeT,
        float age,
        float speed,
        float uvRand,
        int meshIndex,
        out int tileIndex,
        out int nextTileIndex,
        out float frameBlend)
    {
        tileIndex = 0;
        nextTileIndex = 0;
        frameBlend = 0f;

        var uv = spec.TextureSheetAnimation;
        if (!uv.Enabled)
        {
            return;
        }

        bool isSpritesMode = uv.Mode == ParticleUvMode.Sprites && uv.Sprites.Count > 0;
        int tilesX = Math.Max(1, uv.TilesX);
        int tilesY = Math.Max(1, uv.TilesY);
        int totalFrames = isSpritesMode
            ? uv.Sprites.Count
            : (uv.AnimationType == 1 ? tilesX : tilesX * tilesY);

        if (totalFrames <= 1)
        {
            return;
        }

        float timeParam = uv.TimeMode switch
        {
            ParticleUvTimeMode.Speed => MathF.Abs(uv.SpeedRange.Y - uv.SpeedRange.X) > 1e-5f
                ? Math.Clamp((speed - uv.SpeedRange.X) / (uv.SpeedRange.Y - uv.SpeedRange.X), 0f, 1f)
                : 0f,
            ParticleUvTimeMode.FPS => (age * MathF.Max(0f, uv.Fps)) / totalFrames,
            _ => lifeT
        };

        float frac;
        if (uv.TimeMode == ParticleUvTimeMode.FPS)
        {
            float startFrame = uv.StartFrame.Evaluate(lifeT, uvRand);
            frac = startFrame + timeParam;
        }
        else
        {
            float startFrame = uv.StartFrame.Evaluate(timeParam, uvRand);
            float frameCurve = uv.FrameOverTime.Evaluate(timeParam, uvRand);
            float cycles = MathF.Max(0f, uv.Cycles);
            frac = startFrame + frameCurve * cycles;
        }

        frac -= MathF.Floor(frac);
        if (frac < 0f) frac += 1f;

        float framePos = frac * totalFrames;
        int f0 = Math.Clamp((int)MathF.Floor(framePos), 0, totalFrames - 1);
        int f1 = (f0 + 1) % totalFrames;
        frameBlend = Math.Clamp(framePos - MathF.Floor(framePos), 0f, 1f);

        if (!isSpritesMode && uv.AnimationType == 1)
        {
            int row = uv.RowMode switch
            {
                ParticleUvRowMode.Random => Math.Clamp((int)MathF.Floor(uvRand * tilesY), 0, tilesY - 1),
                ParticleUvRowMode.MeshIndex => Math.Abs(meshIndex) % tilesY,
                _ => Math.Clamp(uv.RowIndex, 0, tilesY - 1)
            };
            tileIndex = row * tilesX + f0;
            nextTileIndex = row * tilesX + f1;
        }
        else
        {
            tileIndex = f0;
            nextTileIndex = f1;
        }
    }

    private static Vector3 EvaluateCurlNoise(Vector3 p, float scroll, ParticleNoiseModule noise)
    {
        int octaves = Math.Max(1, noise.Octaves);
        float amp = 1f;
        float freq = 1f;
        float norm = 0f;
        float octMult = float.IsFinite(noise.OctaveMultiplier) ? MathF.Max(0f, noise.OctaveMultiplier) : 0.5f;
        float octScale = float.IsFinite(noise.OctaveScale) && MathF.Abs(noise.OctaveScale) > 1e-4f ? noise.OctaveScale : 2f;
        Vector3 sum = Vector3.Zero;
        const float eps = 0.08f;

        for (int o = 0; o < octaves; o++)
        {
            var q = p * freq + new Vector3(scroll, scroll * 0.73f, -scroll * 0.57f);
            float dPy = (SampleGradientNoise3D(q + new Vector3(0f, eps, 0f) + new Vector3(31.7f, 11.3f, 7.1f))
                - SampleGradientNoise3D(q - new Vector3(0f, eps, 0f) + new Vector3(31.7f, 11.3f, 7.1f))) / (2f * eps);
            float dPz = (SampleGradientNoise3D(q + new Vector3(0f, 0f, eps) + new Vector3(13.1f, 47.9f, 19.3f))
                - SampleGradientNoise3D(q - new Vector3(0f, 0f, eps) + new Vector3(13.1f, 47.9f, 19.3f))) / (2f * eps);
            float dQz = (SampleGradientNoise3D(q + new Vector3(0f, 0f, eps))
                - SampleGradientNoise3D(q - new Vector3(0f, 0f, eps))) / (2f * eps);
            float dQx = (SampleGradientNoise3D(q + new Vector3(eps, 0f, 0f) + new Vector3(31.7f, 11.3f, 7.1f))
                - SampleGradientNoise3D(q - new Vector3(eps, 0f, 0f) + new Vector3(31.7f, 11.3f, 7.1f))) / (2f * eps);
            float dRx = (SampleGradientNoise3D(q + new Vector3(eps, 0f, 0f) + new Vector3(13.1f, 47.9f, 19.3f))
                - SampleGradientNoise3D(q - new Vector3(eps, 0f, 0f) + new Vector3(13.1f, 47.9f, 19.3f))) / (2f * eps);
            float dRy = (SampleGradientNoise3D(q + new Vector3(0f, eps, 0f))
                - SampleGradientNoise3D(q - new Vector3(0f, eps, 0f))) / (2f * eps);

            var curl = new Vector3(dPy - dPz, dQz - dQx, dRx - dRy);
            float octaveAmp = noise.Damping ? (amp / MathF.Max(1f, freq)) : amp;
            sum += curl * octaveAmp;
            norm += octaveAmp;
            amp *= octMult;
            freq *= octScale;
        }

        return norm > 1e-6f ? sum / norm : Vector3.Zero;
    }

    private static float SampleGradientNoise3D(Vector3 p)
    {
        int x0 = (int)MathF.Floor(p.X);
        int y0 = (int)MathF.Floor(p.Y);
        int z0 = (int)MathF.Floor(p.Z);
        float fx = p.X - x0;
        float fy = p.Y - y0;
        float fz = p.Z - z0;
        float ux = fx * fx * fx * (fx * (fx * 6f - 15f) + 10f);
        float uy = fy * fy * fy * (fy * (fy * 6f - 15f) + 10f);
        float uz = fz * fz * fz * (fz * (fz * 6f - 15f) + 10f);

        float n000 = HashGradDot(x0, y0, z0, fx, fy, fz);
        float n100 = HashGradDot(x0 + 1, y0, z0, fx - 1f, fy, fz);
        float n010 = HashGradDot(x0, y0 + 1, z0, fx, fy - 1f, fz);
        float n110 = HashGradDot(x0 + 1, y0 + 1, z0, fx - 1f, fy - 1f, fz);
        float n001 = HashGradDot(x0, y0, z0 + 1, fx, fy, fz - 1f);
        float n101 = HashGradDot(x0 + 1, y0, z0 + 1, fx - 1f, fy, fz - 1f);
        float n011 = HashGradDot(x0, y0 + 1, z0 + 1, fx, fy - 1f, fz - 1f);
        float n111 = HashGradDot(x0 + 1, y0 + 1, z0 + 1, fx - 1f, fy - 1f, fz - 1f);

        float nx00 = n000 + (n100 - n000) * ux;
        float nx10 = n010 + (n110 - n010) * ux;
        float nx01 = n001 + (n101 - n001) * ux;
        float nx11 = n011 + (n111 - n011) * ux;
        float nxy0 = nx00 + (nx10 - nx00) * uy;
        float nxy1 = nx01 + (nx11 - nx01) * uy;
        return nxy0 + (nxy1 - nxy0) * uz;
    }

    private static float HashGradDot(int x, int y, int z, float dx, float dy, float dz)
    {
        unchecked
        {
            uint h = (uint)(x * 374761393 + y * 668265263 + z * 2147483647);
            h = (h ^ (h >> 13)) * 1274126177u;
            h ^= h >> 16;
            return (h & 15u) switch
            {
                0 => dx + dy,
                1 => -dx + dy,
                2 => dx - dy,
                3 => -dx - dy,
                4 => dx + dz,
                5 => -dx + dz,
                6 => dx - dz,
                7 => -dx - dz,
                8 => dy + dz,
                9 => -dy + dz,
                10 => dy - dz,
                11 => -dy - dz,
                12 => dx + dy,
                13 => -dy + dz,
                14 => -dx + dy,
                _ => -dy - dz
            };
        }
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
                case ParticleShapeType.Mesh:
                case ParticleShapeType.MeshRenderer:
                case ParticleShapeType.SkinnedMeshRenderer:
                {
                    if (spec.ShapeMesh is { Vertices.Length: >= 3, TriangleIndices.Length: >= 3 } sm && state.ShapeTriangleCdf != null)
                    {
                        SampleTriangleSurface(sm.Vertices, sm.TriangleIndices, state.ShapeTriangleCdf, state, out localPos, out localDir);
                    }
                    else
                    {
                        var dir = SampleUnitSphere(state);
                        float r = SampleRadialVolume3D(radius, thickness, state.NextFloat());
                        localPos = dir * r;
                        localDir = dir;
                    }
                    break;
                }

                case ParticleShapeType.Sphere:
                case ParticleShapeType.SphereShell:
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
                    if (spec.BoxThickness.LengthSquared() > 1e-6f)
                    {
                        float tx = Math.Clamp(spec.BoxThickness.X, 0f, 1f);
                        float ty = Math.Clamp(spec.BoxThickness.Y, 0f, 1f);
                        float tz = Math.Clamp(spec.BoxThickness.Z, 0f, 1f);
                        float x = state.NextFloat() - 0.5f;
                        float y = state.NextFloat() - 0.5f;
                        float z = state.NextFloat() - 0.5f;
                        // Pick outer shell face when thickness is smaller than full volume.
                        if (tx < 0.999f || ty < 0.999f || tz < 0.999f)
                        {
                            float wX = MathF.Max(0f, tx);
                            float wY = MathF.Max(0f, ty);
                            float wZ = MathF.Max(0f, tz);
                            float totalW = wX + wY + wZ;
                            if (totalW > 1e-6f)
                            {
                                float pick = state.NextFloat() * totalW;
                                float side = state.NextFloat() < 0.5f ? -1f : 1f;
                                if (pick < wX)
                                {
                                    x = side * (0.5f - state.NextFloat() * wX * 0.5f);
                                }
                                else if (pick < wX + wY)
                                {
                                    y = side * (0.5f - state.NextFloat() * wY * 0.5f);
                                }
                                else
                                {
                                    z = side * (0.5f - state.NextFloat() * wZ * 0.5f);
                                }
                            }
                            else
                            {
                                // Zero thickness emits strictly on the box surface.
                                int face = (int)(state.NextFloat() * 6f) % 6;
                                switch (face)
                                {
                                    case 0: x = -0.5f; break;
                                    case 1: x = 0.5f; break;
                                    case 2: y = -0.5f; break;
                                    case 3: y = 0.5f; break;
                                    case 4: z = -0.5f; break;
                                    default: z = 0.5f; break;
                                }
                            }
                        }
                        localPos = new Vector3(x, y, z);
                    }
                    else
                    {
                        localPos = new Vector3(
                            state.NextFloat() - 0.5f,
                            state.NextFloat() - 0.5f,
                            state.NextFloat() - 0.5f);
                    }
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

                case ParticleShapeType.Sprite:
                case ParticleShapeType.SpriteRenderer:
                {
                    if (spec.ShapeSprite is { Vertices.Length: >= 3, TriangleIndices.Length: >= 3 } ss && state.ShapeTriangleCdf != null)
                    {
                        SampleTriangleSurface(ss.Vertices, ss.TriangleIndices, state.ShapeTriangleCdf, state, out localPos, out localDir);
                    }
                    else
                    {
                        localPos = new Vector3(state.NextFloat() - 0.5f, state.NextFloat() - 0.5f, 0f);
                        localDir = Vector3.UnitZ;
                    }
                    break;
                }

                case ParticleShapeType.Rectangle:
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

    private static void SampleTriangleSurface(
        Vector3[] verts,
        int[] indices,
        float[] cdf,
        EmitterRuntimeState state,
        out Vector3 pos,
        out Vector3 normal)
    {
        float uPick = state.NextFloat();
        int lo = 0;
        int hi = cdf.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (cdf[mid] < uPick)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }
        int i0 = indices[lo * 3];
        int i1 = indices[lo * 3 + 1];
        int i2 = indices[lo * 3 + 2];
        var v0 = verts[i0];
        var v1 = verts[i1];
        var v2 = verts[i2];

        float r1 = MathF.Sqrt(state.NextFloat());
        float r2 = state.NextFloat();
        float b0 = 1f - r1;
        float b1 = r1 * (1f - r2);
        float b2 = r1 * r2;
        pos = v0 * b0 + v1 * b1 + v2 * b2;

        var n = Vector3.Cross(v1 - v0, v2 - v0);
        normal = n.LengthSquared() > 1e-8f ? Vector3.Normalize(n) : Vector3.UnitZ;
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
