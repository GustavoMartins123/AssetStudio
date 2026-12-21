#nullable enable
using System;
using AssetStudio.Avalonia.Services.Viewport;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services;

namespace AssetStudio.Avalonia
{
    public partial class MeshPreviewControl
    {
        private readonly SceneAnimationState _animationState = new();
        private readonly SceneGlAnimationCache _animatedMeshes = new();

        public void SetScene3DAnimationFrame(Scene3DAnimationFrame frame)
        {
            ArgumentNullException.ThrowIfNull(frame);
            lock (scene3DUploadLock) _animationState.Publish(frame);
            RequestNextFrameRendering();
        }

        public void ClearScene3DAnimationFrame()
        {
            lock (scene3DUploadLock) ResetSceneAnimationLocked();
            RequestNextFrameRendering();
        }

        private void ResetSceneAnimationLocked() => _animationState.Publish(null);

        private Scene3DLiveTransformOverride[] EffectiveSceneTransformOverridesLocked()
            => _animationState.Effective(activeSceneLiveTransformOverrides);

        private void SyncSceneAnimationMeshGpu()
        {
            if (!_sceneMeshes.IsReady) return;
            IReadOnlyDictionary<int, Scene3DAnimatedMeshFrame> desired;
            lock (scene3DUploadLock)
            {
                if (!_animationState.Pending) return;
                desired = _animationState.Meshes;
                _animationState.Pending = false;
            }
            _animatedMeshes.Sync(desired, _sceneMeshes, isGles);
        }

        private void CleanupSceneAnimationMeshes()
        {
            _animatedMeshes.Release();
            lock (scene3DUploadLock) _animationState.Pending = _animationState.Meshes.Count > 0;
        }
    }
}
