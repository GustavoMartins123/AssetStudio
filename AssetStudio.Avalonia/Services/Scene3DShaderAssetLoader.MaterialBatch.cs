#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;

namespace AssetStudio.Avalonia.Services;

internal readonly record struct Scene3DShaderMaterialBatchRequest(
    int RequestIndex,
    Scene3DRenderItem Item,
    Scene3DShaderPrepareOptions? PrepareOptions);

internal sealed partial class Scene3DShaderAssetSession
{
    /// <summary>
    /// Prepares a batch of scene materials with minimal lock contention and full multi-core scaling:
    /// deduplicates identical material+option requests, precomputes scene-level HDRP lightmap options
    /// once per batch, groups by physical source file, and interleaves round-robin across groups so
    /// distinct files and shaders decode in parallel across all workers.
    /// </summary>
    public void TryPrepareMaterialBatch(
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<Scene3DShaderMaterialBatchRequest> requests,
        ShaderPreviewSceneCache cache,
        Action<int, PreparedScene3DShaderMaterial?, Exception?> onMaterialCompleted,
        CancellationToken cancellationToken,
        int maxDegreeOfParallelism = 0,
        Func<bool>? shouldStop = null,
        Scene3DCameraInfo? activeCamera = null) =>
        _materialBatchExecutor.Execute(
            snapshot,
            requests,
            cache,
            onMaterialCompleted,
            cancellationToken,
            maxDegreeOfParallelism,
            shouldStop,
            activeCamera);
}
