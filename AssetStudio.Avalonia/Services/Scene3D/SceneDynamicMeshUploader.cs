#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Composition;

namespace AssetStudio.Avalonia.Services.Scene3D;

internal sealed class SceneDynamicMeshUploader(
    Scene3DShaderViewSessionState state,
    ISceneRenderingHost host,
    Action<string, string, string> logWarning,
    Action tick,
    Func<ExecutionContextToken>? captureExecutionToken = null,
    Func<ExecutionContextToken, bool>? isExecutionTokenCurrent = null)
{
    private ExecutionContextToken CaptureToken() => captureExecutionToken?.Invoke() ?? ExecutionContextToken.Empty;
    private bool IsTokenCurrent(ExecutionContextToken token) => isExecutionTokenCurrent?.Invoke(token) ?? true;

    // One owner for a continuous run of each mesh. Only the UI changes the desired
    // payload. A removed and re-added item gets a different owner, even on A-B-A.
    internal sealed class Upload(
        int index, int key, int generation, Scene3DPreviewSnapshot snapshot,
        Scene3DShaderViewWorker worker, CancellationToken token, ExecutionContextToken executionToken)
    {
        public readonly int Index = index;
        public readonly int Key = key;
        public readonly int Generation = generation;
        public readonly Scene3DPreviewSnapshot Snapshot = snapshot;
        public readonly Scene3DShaderViewWorker Worker = worker;
        public readonly CancellationToken Token = token;
        public readonly ExecutionContextToken ExecutionToken = executionToken;
        public Scene3DAnimatedMeshFrame? Frame;
        public Scene3DMeshGeometryPayload? Payload;
        public bool Queued;
        private volatile bool _retired;
        private long _revision;
        public long Revision => Volatile.Read(ref _revision);
        public void Advance() => Interlocked.Increment(ref _revision);
        public void Retire() => _retired = true;
        public bool IsActive(Scene3DShaderViewSessionState session) =>
            !_retired && session.AcceptsWave(Generation, Snapshot, Token);
    }

    private readonly record struct Completion(Upload Owner, long Revision, bool Applied, bool InPlaceUpdated);
    private readonly Queue<Upload> _pending = new();
    private readonly ConcurrentQueue<Completion> _completed = new();
    private readonly int _concurrency = Scene3DShaderWavePlanner.ResolvePrepConcurrency(false, Environment.ProcessorCount);
    private int _running;
    private int _posted;

    public void SyncDynamicMeshes(
        Scene3DShaderViewWorker worker, Scene3DShaderViewRequest request,
        int generation, CancellationToken prepToken)
    {
        var session = request.SessionMeshOverrides;
        var animated = request.AnimatedMeshes;
        var owners = state.DynamicMeshes;
        if (owners.Count == 0 && session is not { Count: > 0 } && animated is not { Count: > 0 }) return;

        List<int>? removals = null;
        List<Upload>? rebind = null;
        foreach (var (key, owner) in owners)
        {
            bool retained = owner.Frame != null
                ? animated != null && animated.TryGetValue(owner.Index, out var frame) && IsValid(frame)
                : session != null && session.TryGetValue(owner.Index, out var payload) && payload is { IsValid: true };
            if (retained && owner.IsActive(state) && ReferenceEquals(owner.Worker, worker)) continue;

            owner.Retire();
            owners.Remove(key);
            if (retained && ReferenceEquals(owner.Worker, worker) && ReferenceEquals(owner.Snapshot, request.Snapshot))
            {
                // After an aborted transition, keep the resident data. Reissue only
                // a pending upload under the new token, using a fresh owner.
                if (!owner.Queued)
                    (rebind ??= []).Add(owner);
                continue;
            }
            (owner.Frame != null ? state.UploadedAnimatedMeshKeys : state.UploadedSessionMeshKeys).Remove(owner.Index);
            (removals ??= []).Add(key);
        }

        var executionToken = CaptureToken();
        if (rebind != null)
        {
            foreach (var owner in rebind)
                owners.Add(owner.Key, new Upload(owner.Index, owner.Key, generation, request.Snapshot, worker, prepToken, executionToken)
                {
                    Frame = owner.Frame,
                    Payload = owner.Payload
                });
        }

        if (removals != null)
        {
            state.DrawStateDirty = true;
            state.AssetsChanged = true;
            EnqueueRemovals(worker, request.Snapshot, generation, prepToken, executionToken, removals);
        }

        if (session != null)
        {
            foreach (var (index, payload) in session)
            {
                if (payload is not { IsValid: true }) continue;
                int key = Scene3DShaderKeyCodec.SessionShaderMeshKey(index);
                if (!owners.TryGetValue(key, out var owner))
                    owners.Add(key, owner = new Upload(index, key, generation, request.Snapshot, worker, prepToken, executionToken));
                if (ReferenceEquals(owner.Payload, payload)) continue;
                owner.Payload = payload;
                QueueLatest(owner);
            }
        }
        if (animated != null)
        {
            foreach (var (index, frame) in animated)
            {
                if (!IsValid(frame)) continue;
                int key = Scene3DShaderKeyCodec.AnimatedShaderMeshKey(index);
                if (!owners.TryGetValue(key, out var owner))
                    owners.Add(key, owner = new Upload(index, key, generation, request.Snapshot, worker, prepToken, executionToken));
                if (ReferenceEquals(owner.Frame, frame)) continue;
                owner.Frame = frame;
                QueueLatest(owner);
            }
        }
        StartPending();
    }

    // Enqueued synchronously on the UI, before a replacement can be submitted
    // to this worker. Old uploads cannot pass their owner's retirement check.
    private void EnqueueRemovals(Scene3DShaderViewWorker worker, Scene3DPreviewSnapshot snapshot,
        int generation, CancellationToken token, ExecutionContextToken executionToken, List<int> removals)
    {
        _ = worker.EnqueueUploadAsync(renderer =>
        {
            if (!state.AcceptsWave(generation, snapshot, token) || !IsTokenCurrent(executionToken)) return;
            foreach (int key in removals) renderer.RemoveMesh(key);
        }, token);
    }

    private static bool IsValid(Scene3DAnimatedMeshFrame frame) =>
        frame.Vertices.Length >= Scene3DMeshGeometryPayload.VertexFloatStride * 3 && frame.Indices.Length >= 3;

    private void QueueLatest(Upload owner)
    {
        owner.Advance();
        if (owner.Queued) return;
        owner.Queued = true;
        _pending.Enqueue(owner);
    }

    private void StartPending()
    {
        while (_running < _concurrency && _pending.TryDequeue(out var owner))
        {
            if (!owner.IsActive(state) || !IsTokenCurrent(owner.ExecutionToken)) continue;
            _running++;
            _ = UploadAsync(owner, owner.Revision, owner.Frame, owner.Payload);
        }
    }

    private async Task UploadAsync(Upload owner, long revision,
        Scene3DAnimatedMeshFrame? frame, Scene3DMeshGeometryPayload? payload)
    {
        bool applied = false;
        bool inPlaceUpdated = false;
        try
        {
            var built = await Task.Run(() => frame != null
                ? SceneMeshPacking.BuildPrepackedFromAnimatedFrame(frame)
                : SceneMeshPacking.BuildPrepackedFromPayload(payload!), owner.Token).ConfigureAwait(false);

            (applied, inPlaceUpdated) = await owner.Worker.EnqueueUploadAsync(renderer =>
            {
                // Edits are superseded strictly. Animation is a stream: let an in-flight
                // frame finish while newer frames coalesce, then upload the latest one.
                if (!owner.IsActive(state) || !IsTokenCurrent(owner.ExecutionToken) || (frame == null && revision != owner.Revision))
                {
                    return (false, false);
                }

                if (frame != null && built.PrepackedSplit is { } prepacked)
                {
                    bool updated = renderer.UpdateDynamicPrepackedMesh(
                        owner.Key,
                        prepacked.Stream0,
                        prepacked.Stream1,
                        prepacked.Stream2,
                        prepacked.Indices,
                        prepacked.LocalMin,
                        prepacked.LocalMax);
                    return (true, updated);
                }

                SceneMeshPacking.UploadPreparedMesh(renderer, owner.Key, built);
                return (true, false);
            }, owner.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            string kind = frame != null ? "animated" : "session";
            logWarning($"{kind}-mesh:{owner.Index}", ex.Message,
                $"Real shader {kind} mesh update failed for {owner.Index}: {ex.Message}");
        }
        finally
        {
            _completed.Enqueue(new(owner, revision, applied, inPlaceUpdated));
            if (Interlocked.Exchange(ref _posted, 1) == 0)
                host.PostToUi(CompleteOnUi, Scene3DUiDispatchPriority.Render);
        }
    }

    private void CompleteOnUi()
    {
        Interlocked.Exchange(ref _posted, 0);
        bool anyApplied = false;
        bool anyAssetsChanged = false;
        bool anyInPlaceUpdated = false;
        while (_completed.TryDequeue(out var completion))
        {
            _running--;
            var owner = completion.Owner;
            if (host.IsClosingOrClosed || !owner.IsActive(state) || !IsTokenCurrent(owner.ExecutionToken)) continue;
            bool advanced = owner.Revision != completion.Revision;
            if (completion.Applied && (!advanced || owner.Frame != null))
            {
                var ready = owner.Frame != null ? state.UploadedAnimatedMeshKeys : state.UploadedSessionMeshKeys;
                bool added = ready.Add(owner.Index);
                state.DrawStateDirty |= added;
                anyApplied = true;
                if (owner.Frame != null && !added && completion.InPlaceUpdated)
                {
                    anyInPlaceUpdated = true;
                }
                else
                {
                    anyAssetsChanged = true;
                }
            }

            if (advanced) _pending.Enqueue(owner);
            else owner.Queued = false;
        }
        if (host.IsClosingOrClosed) return;
        StartPending();
        if (!anyApplied) return;
        if (anyAssetsChanged) state.AssetsChanged = true;
        else if (anyInPlaceUpdated) state.NeedsFrameRefresh = true;
        tick();
    }
}
