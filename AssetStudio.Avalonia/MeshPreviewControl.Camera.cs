using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace AssetStudio.Avalonia
{
    using Vector3 = OpenTK.Mathematics.Vector3;
    using Vector4 = OpenTK.Mathematics.Vector4;
    using Matrix4 = OpenTK.Mathematics.Matrix4;

    public partial class MeshPreviewControl
    {
        private const float PreviewFitScale = 1.6f;
        private const float PreviewDepthScale = 0.02f;

        internal event Action<Services.ShaderPreviewCamera>? MaterialShaderCameraChanged;

        private void InvalidatePreviewCamera()
        {
            if (IsMaterialShaderPreview)
            {
                Vector3 direction = viewMatrixData.Column2.Xyz;
                float scale = Math.Max(direction.Length, 0.001f);
                MaterialShaderCameraChanged?.Invoke(new Services.ShaderPreviewCamera(
                    MathF.Atan2(direction.X, direction.Z), MathF.Asin(Math.Clamp(direction.Y / scale, -0.99f, 0.99f)),
                    Math.Clamp(4 / scale, 1.45f, 12f), new System.Numerics.Vector2(viewMatrixData.Row3.X, viewMatrixData.Row3.Y) / scale));
            }
            if (NativeMeshPresentationActive && !_suspendedForHiddenTab)
            {
                RequestNativeMeshRender();
            }
            if (!_suspendedForHiddenTab)
            {
                RequestNextFrameRendering();
            }
        }

        // Pointer drag anchor
        private global::Avalonia.Point mpos;

        private const float MaxWalkMouseLookDeltaPx = 240f;
        private static Cursor? walkHiddenCursor;
        private bool walkMouseLookLocked;
        private bool walkCursorHidden;
        private bool walkMouseLookPausedByEsc;
        private bool walkHoverLookInitialized;
        private global::Avalonia.Point walkLastHoverPos;
        private global::Avalonia.PixelPoint walkLockCenterScreen;

        [StructLayout(LayoutKind.Sequential)]
        private struct Win32Point
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out Win32Point lpPoint);

        private bool TryRecenterWalkCursorOnWindows(out global::Avalonia.PixelPoint centerScreen)
        {
            centerScreen = default;
            if (!OperatingSystem.IsWindows() || Bounds.Width < 4.0 || Bounds.Height < 4.0)
            {
                return false;
            }

            var top = TopLevel.GetTopLevel(this);
            if (top is Window { IsActive: false })
            {
                return false;
            }

            try
            {
                var centerDip = new global::Avalonia.Point(Bounds.Width * 0.5, Bounds.Height * 0.5);
                centerScreen = this.PointToScreen(centerDip);
                if (SetCursorPos(centerScreen.X, centerScreen.Y))
                {
                    walkLockCenterScreen = centerScreen;
                    return true;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static Cursor? TryGetWalkHiddenCursor()
        {
            if (walkHiddenCursor != null)
            {
                return walkHiddenCursor;
            }

            try
            {
                walkHiddenCursor = new Cursor(StandardCursorType.None);
            }
            catch
            {
                walkHiddenCursor = null;
            }
            return walkHiddenCursor;
        }

        private void EngageWalkMouseLookLock()
        {
            if (!IsWalkModeActive)
            {
                return;
            }

            walkMouseLookPausedByEsc = false;
            walkHoverLookInitialized = false;
            if (OperatingSystem.IsWindows() && TryRecenterWalkCursorOnWindows(out _))
            {
                walkMouseLookLocked = true;
                var hidden = TryGetWalkHiddenCursor();
                if (hidden != null && global::Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
                {
                    Cursor = hidden;
                    walkCursorHidden = true;
                }
            }
            else
            {
                walkMouseLookLocked = false;
                if (walkCursorHidden && global::Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
                {
                    Cursor = null;
                    walkCursorHidden = false;
                }
            }

            if (activeSceneViewModel != null)
            {
                UpdateWalkStatusReadout(activeSceneViewModel);
            }
        }

        internal void ReleaseWalkMouseLookLock(bool pauseHover)
        {
            bool changed = walkMouseLookLocked || walkMouseLookPausedByEsc != pauseHover;
            walkMouseLookLocked = false;
            walkMouseLookPausedByEsc = pauseHover;
            walkHoverLookInitialized = false;
            if (walkCursorHidden)
            {
                walkCursorHidden = false;
                if (global::Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
                {
                    Cursor = null;
                }
            }

            if (changed && activeSceneViewModel != null && IsWalkModeActive)
            {
                UpdateWalkStatusReadout(activeSceneViewModel);
            }
        }

        private void ApplyWalkMouseLookDelta(float dx, float dy, bool pointerDrag = false)
        {
            if (!float.IsFinite(dx) || !float.IsFinite(dy))
            {
                return;
            }

            dx = Math.Clamp(dx, -MaxWalkMouseLookDeltaPx, MaxWalkMouseLookDeltaPx);
            dy = Math.Clamp(dy, -MaxWalkMouseLookDeltaPx, MaxWalkMouseLookDeltaPx);
            if (MathF.Abs(dx) < 1e-4f && MathF.Abs(dy) < 1e-4f)
            {
                return;
            }

            float sens = NavigationCamera.LookSensitivity;
            sceneWalkController.RotateLook(dx * sens, dy * sens);
            sceneWalkController.ComputeCameraPose(sceneColliderIndex, GetActiveWalkColliderFilter(), out var eye, out _, out _);
            activeSceneViewModel?.UpdateCameraReadout(eye);
            if (sceneWalkController.IsPhysicsActive)
            {
                EnsureSceneFlyTimerRunning();
            }
            NotifySceneCameraMoved(pointerDrag: pointerDrag);
            RequestOpenGlFrameIfNeeded();
        }

        public MeshPreviewViewPreset ViewPreset
        {
            get => viewPreset;
            set
            {
                if (!Enum.IsDefined(value))
                {
                    value = MeshPreviewViewPreset.Auto;
                }

                viewPreset = value;
                if (isUnifiedAssetPreviewMode)
                {
                    ApplyUnifiedOrbitViewPreset(value);
                    return;
                }

                initialViewMatrix = ResolveViewPresetMatrix();
                viewMatrixData = initialViewMatrix;
                modelMatrixData = initialModelMatrix;
                InvalidatePreviewCamera();
            }
        }

        public void FocusSubMesh(int subMeshIndex)
        {
            if (isUnifiedAssetPreviewMode)
            {
                FocusUnifiedSubMesh(subMeshIndex);
                return;
            }

            if (subMeshIndex < 0 || isAvatarMode)
            {
                return;
            }

            if (!TryGetSubMeshBounds(subMeshIndex, out var min, out var max))
            {
                return;
            }

            modelMatrixData = CreatePreviewModelMatrix(min, max);
            InvalidatePreviewCamera();
        }

        public void ResetView()
        {
            if (isUnifiedAssetPreviewMode)
            {
                ResetUnifiedOrbitView();
                return;
            }

            viewMatrixData = initialViewMatrix;
            modelMatrixData = initialModelMatrix;
            InvalidatePreviewCamera();
        }

        public void RotateLeft90()
        {
            if (isUnifiedAssetPreviewMode)
            {
                RotateUnifiedOrbit((float)(Math.PI / 2), 0f);
                return;
            }

            viewMatrixData *= Matrix4.CreateRotationY((float)(Math.PI / 2));
            InvalidatePreviewCamera();
        }

        public void RotateRight90()
        {
            if (isUnifiedAssetPreviewMode)
            {
                RotateUnifiedOrbit((float)(-Math.PI / 2), 0f);
                return;
            }

            viewMatrixData *= Matrix4.CreateRotationY((float)(-Math.PI / 2));
            InvalidatePreviewCamera();
        }

        public void RotateUp90()
        {
            if (isUnifiedAssetPreviewMode)
            {
                RotateUnifiedOrbit(0f, (float)(Math.PI / 2));
                return;
            }

            viewMatrixData *= Matrix4.CreateRotationX((float)(Math.PI / 2));
            InvalidatePreviewCamera();
        }

        public void RotateDown90()
        {
            if (isUnifiedAssetPreviewMode)
            {
                RotateUnifiedOrbit(0f, (float)(-Math.PI / 2));
                return;
            }

            viewMatrixData *= Matrix4.CreateRotationX((float)(-Math.PI / 2));
            InvalidatePreviewCamera();
        }

        public bool TryCaptureAssetCameraState(
            out float yaw,
            out float pitch,
            out float distance,
            out float targetX,
            out float targetY,
            out float targetZ,
            out float fovDegrees,
            out float[]? viewMatrix16,
            out float[]? modelMatrix16)
        {
            if (isScene3DMode && !isUnifiedAssetPreviewMode)
            {
                yaw = 0f;
                pitch = 0f;
                distance = 0f;
                targetX = 0f;
                targetY = 0f;
                targetZ = 0f;
                fovDegrees = assetCameraFovDegrees;
                viewMatrix16 = null;
                modelMatrix16 = null;
                return false;
            }

            var orbit = NavigationOrbit;
            yaw = float.IsFinite(orbit.Yaw) ? orbit.Yaw : 0f;
            pitch = float.IsFinite(orbit.Pitch) ? orbit.Pitch : 0f;
            distance = float.IsFinite(orbit.Distance) ? MathF.Max(0.05f, orbit.Distance) : 2.5f;
            targetX = float.IsFinite(orbit.Target.X) ? orbit.Target.X : 0f;
            targetY = float.IsFinite(orbit.Target.Y) ? orbit.Target.Y : 0f;
            targetZ = float.IsFinite(orbit.Target.Z) ? orbit.Target.Z : 0f;
            fovDegrees = float.IsFinite(assetCameraFovDegrees) ? assetCameraFovDegrees : 50f;
            viewMatrix16 = Matrix4ToFloatArray16(viewMatrixData);
            modelMatrix16 = Matrix4ToFloatArray16(modelMatrixData);
            return true;
        }

        public bool TryRestoreAssetCameraState(
            float yaw,
            float pitch,
            float distance,
            float targetX,
            float targetY,
            float targetZ,
            float fovDegrees,
            float[]? viewMatrix16,
            float[]? modelMatrix16)
        {
            if (isScene3DMode && !isUnifiedAssetPreviewMode)
            {
                return false;
            }

            var orbit = NavigationOrbit;
            if (float.IsFinite(yaw))
            {
                orbit.Yaw = yaw;
            }

            if (float.IsFinite(pitch))
            {
                orbit.Pitch = Math.Clamp(pitch, -1.52f, 1.52f);
            }

            if (float.IsFinite(distance) && distance > 0f)
            {
                orbit.Distance = MathF.Max(0.05f, distance);
            }

            if (float.IsFinite(targetX) && float.IsFinite(targetY) && float.IsFinite(targetZ))
            {
                orbit.Target = new System.Numerics.Vector3(targetX, targetY, targetZ);
            }

            if (float.IsFinite(fovDegrees) && fovDegrees >= 10f && fovDegrees <= 140f)
            {
                assetCameraFovDegrees = fovDegrees;
            }

            if (TryFloatArray16ToMatrix4(viewMatrix16, out var restoredView))
            {
                viewMatrixData = restoredView;
            }

            if (TryFloatArray16ToMatrix4(modelMatrix16, out var restoredModel))
            {
                modelMatrixData = restoredModel;
            }

            if (!_suspendedForHiddenTab)
            {
                InvalidatePreviewCamera();
            }

            return true;
        }

        private static float[] Matrix4ToFloatArray16(Matrix4 matrix) =>
            new[]
            {
                matrix.M11, matrix.M12, matrix.M13, matrix.M14,
                matrix.M21, matrix.M22, matrix.M23, matrix.M24,
                matrix.M31, matrix.M32, matrix.M33, matrix.M34,
                matrix.M41, matrix.M42, matrix.M43, matrix.M44
            };

        private static bool TryFloatArray16ToMatrix4(float[]? values, out Matrix4 matrix)
        {
            matrix = Matrix4.Identity;
            if (values == null || values.Length != 16)
            {
                return false;
            }

            for (var i = 0; i < 16; i++)
            {
                if (!float.IsFinite(values[i]))
                {
                    return false;
                }
            }

            matrix = new Matrix4(
                values[0], values[1], values[2], values[3],
                values[4], values[5], values[6], values[7],
                values[8], values[9], values[10], values[11],
                values[12], values[13], values[14], values[15]);
            return true;
        }

        private bool TryGetSubMeshBounds(int subMeshIndex, out Vector3 min, out Vector3 max)
        {
            min = Vector3.Zero;
            max = Vector3.Zero;

            var subMeshIndexCounts = previewSubMeshIndexCounts;
            var indices = indiceData;
            var vertices = vertexData;
            if (subMeshIndexCounts == null
                || indices == null
                || vertices == null
                || subMeshIndex < 0
                || subMeshIndex >= subMeshIndexCounts.Length)
            {
                return false;
            }

            var flatOffsetElements = 0;
            for (var i = 0; i < subMeshIndex; i++)
            {
                flatOffsetElements += Math.Max(0, subMeshIndexCounts[i]);
            }

            if (flatOffsetElements >= indices.Length)
            {
                return false;
            }

            var indexCount = Math.Min(Math.Max(0, subMeshIndexCounts[subMeshIndex]), indices.Length - flatOffsetElements);
            if (indexCount <= 0)
            {
                return false;
            }

            var hasPoint = false;
            var end = flatOffsetElements + indexCount;
            for (var i = flatOffsetElements; i < end; i++)
            {
                var vertexIndex = indices[i];
                if ((uint)vertexIndex >= (uint)vertices.Length)
                {
                    continue;
                }

                var point = vertices[vertexIndex];
                if (!IsFinitePoint(point))
                {
                    continue;
                }

                if (!hasPoint)
                {
                    min = point;
                    max = point;
                    hasPoint = true;
                }
                else
                {
                    ExpandBounds(point, ref min, ref max);
                }
            }

            return hasPoint;
        }

        private static Matrix4 CreatePreviewModelMatrix(Vector3 min, Vector3 max)
        {
            var size = max - min;
            var center = (max + min) * 0.5f;
            var largestExtent = Math.Max(1e-5f, Math.Max(size.X, Math.Max(size.Y, size.Z)));
            return Matrix4.CreateTranslation(-center) * Matrix4.CreateScale(PreviewFitScale / largestExtent);
        }

        private static Matrix4 CreateUnityAutoViewMatrix()
        {
            // Unity assets use +Y as up and +Z as forward. A three-quarter view
            // keeps those axes stable while still showing depth.
            return Matrix4.CreateRotationY(-(float)Math.PI / 4)
                * Matrix4.CreateRotationX(-(float)Math.PI / 6);
        }

        private static Matrix4 CreateAxisViewMatrix(Vector3 cameraDirection, Vector3 up)
        {
            var view = Matrix4.LookAt(cameraDirection, Vector3.Zero, up);
            view.Row3 = new Vector4(0, 0, 0, 1);
            return view;
        }

        private Matrix4 ResolveViewPresetMatrix()
        {
            return viewPreset switch
            {
                MeshPreviewViewPreset.Front => CreateAxisViewMatrix(Vector3.UnitZ, Vector3.UnitY),
                MeshPreviewViewPreset.Back => CreateAxisViewMatrix(-Vector3.UnitZ, Vector3.UnitY),
                MeshPreviewViewPreset.Left => CreateAxisViewMatrix(-Vector3.UnitX, Vector3.UnitY),
                MeshPreviewViewPreset.Right => CreateAxisViewMatrix(Vector3.UnitX, Vector3.UnitY),
                MeshPreviewViewPreset.Top => CreateAxisViewMatrix(Vector3.UnitY, -Vector3.UnitZ),
                _ => automaticViewMatrix
            };
        }

        private void SetInitialPreviewFrame(Matrix4 autoViewMatrix, Matrix4 modelMatrix)
        {
            automaticViewMatrix = autoViewMatrix;
            initialModelMatrix = modelMatrix;
            initialViewMatrix = ResolveViewPresetMatrix();
            modelMatrixData = initialModelMatrix;
            viewMatrixData = initialViewMatrix;
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            mpos = e.GetPosition(this);
            var props = e.GetCurrentPoint(this).Properties;
            if (props.IsLeftButtonPressed && !props.IsRightButtonPressed && !props.IsMiddleButtonPressed
                && TryBeginTransformGizmoDrag(mpos))
            {
                e.Pointer.Capture(this);
                Focus();
                e.Handled = true;
                return;
            }

            if (IsUnifiedSceneRendererActive && IsWalkModeActive)
            {
                Focus();
                if (props.IsLeftButtonPressed && !props.IsRightButtonPressed && !props.IsMiddleButtonPressed)
                {
                    EngageWalkMouseLookLock();
                }
                else
                {
                    e.Pointer.Capture(this);
                }
                e.Handled = true;
                return;
            }

            e.Pointer.Capture(this);
            Focus();
            e.Handled = true;
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            bool wasCameraDragging = isSceneCameraPointerDragging;
            isSceneCameraPointerDragging = false;
            EndTransformGizmoDrag();
            if (!walkMouseLookLocked)
            {
                e.Pointer.Capture(null);
            }
            if (wasCameraDragging && isScene3DMode && !scene3DSuspendedByHiddenTab)
            {
                RefreshScene3DShaderCameraNow();
                MarkSceneShaderDirty();
                RequestNextFrameRendering();
                SceneShaderLiveUpdateRequested?.Invoke();
            }
            e.Handled = true;
        }

        protected override void OnPointerExited(PointerEventArgs e)
        {
            base.OnPointerExited(e);
            if (walkMouseLookLocked)
            {
                var top = TopLevel.GetTopLevel(this);
                if (!IsFocused || top is Window { IsActive: false })
                {
                    ReleaseWalkMouseLookLock(pauseHover: false);
                }
                else if (OperatingSystem.IsWindows())
                {
                    TryRecenterWalkCursorOnWindows(out _);
                }
            }
            else
            {
                walkHoverLookInitialized = false;
            }
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            var prop = e.GetCurrentPoint(this).Properties;
            bool isLeft = prop.IsLeftButtonPressed;
            bool isRight = prop.IsRightButtonPressed;

            if (IsTransformGizmoDragging)
            {
                var gizmoPos = e.GetPosition(this);
                mpos = gizmoPos;
                TryUpdateTransformGizmoPointer(gizmoPos, isLeft);
                e.Handled = true;
                return;
            }

            if (IsUnifiedSceneRendererActive && IsWalkModeActive)
            {
                var curPos = e.GetPosition(this);
                mpos = curPos;

                if (walkMouseLookLocked)
                {
                    var top = TopLevel.GetTopLevel(this);
                    if (!IsFocused || top is Window { IsActive: false })
                    {
                        ReleaseWalkMouseLookLock(pauseHover: false);
                        e.Handled = true;
                        return;
                    }

                    if (OperatingSystem.IsWindows() && Bounds.Width >= 4.0 && Bounds.Height >= 4.0 && GetCursorPos(out var curScreen))
                    {
                        int rawDx = walkLockCenterScreen.X - curScreen.X;
                        int rawDy = walkLockCenterScreen.Y - curScreen.Y;
                        if (rawDx != 0 || rawDy != 0)
                        {
                            double scale = Math.Max(0.25, top?.RenderScaling ?? 1.0);
                            ApplyWalkMouseLookDelta((float)(rawDx / scale), (float)(rawDy / scale), pointerDrag: false);
                            TryRecenterWalkCursorOnWindows(out _);
                        }
                        e.Handled = true;
                        return;
                    }
                }

                bool allowFreeMouseLook = (!walkMouseLookPausedByEsc && !flyAltHeld) || isRight || isLeft;
                if (allowFreeMouseLook)
                {
                    if (!walkHoverLookInitialized)
                    {
                        walkLastHoverPos = curPos;
                        walkHoverLookInitialized = true;
                    }
                    else
                    {
                        float dx = (float)(walkLastHoverPos.X - curPos.X);
                        float dy = (float)(walkLastHoverPos.Y - curPos.Y);
                        walkLastHoverPos = curPos;
                        ApplyWalkMouseLookDelta(dx, dy, pointerDrag: isLeft || isRight);
                    }
                }
                else
                {
                    walkHoverLookInitialized = false;
                }

                e.Handled = true;
                return;
            }

            if (isLeft || isRight || (IsPlanarCameraActive && prop.IsMiddleButtonPressed))
            {
                var curPos = e.GetPosition(this);
                float dx = (float)(mpos.X - curPos.X);
                float dy = (float)(mpos.Y - curPos.Y);
                mpos = curPos;

                if (IsUnifiedSceneRendererActive)
                {
                    if (IsPlanarCameraActive)
                    {
                        if (dx != 0f || dy != 0f)
                        {
                            _camera.Planar.Pan(dx, dy, (float)Math.Max(1, Bounds.Height));
                            activeSceneViewModel?.UpdateCameraReadout(_camera.Planar.Eye);
                            NotifySceneCameraMoved(pointerDrag: true);
                            RequestNextFrameRendering();
                        }
                    }
                    else if (IsFreeCameraActive)
                    {
                        if (isLeft || isRight)
                        {
                            float sens = NavigationCamera.LookSensitivity;
                            NavigationCamera.RotateLook(dx * sens, dy * sens);
                            activeSceneViewModel?.UpdateCameraReadout(NavigationCamera.Position);
                            if (dx != 0f || dy != 0f)
                            {
                                NotifySceneCameraMoved(pointerDrag: true);
                            }
                            RequestNextFrameRendering();
                        }
                    }
                    else if (SelectedSceneCamera == null || IsInspectingIn3D)
                    {
                        if (isLeft)
                        {
                            NavigationOrbit.Yaw += dx * 0.008f;
                            NavigationOrbit.Pitch = Math.Clamp(NavigationOrbit.Pitch + dy * 0.008f, -1.5f, 1.5f);
                        }
                        else if (isRight)
                        {
                            float panScale = isUnifiedAssetPreviewMode
                                ? MathF.Max(_camera.BaseRadius * 0.001f, NavigationOrbit.Distance * 0.002f)
                                : Math.Max(0.05f, NavigationOrbit.Distance * 0.002f);
                            var fwd = System.Numerics.Vector3.Normalize(new System.Numerics.Vector3(MathF.Sin(NavigationOrbit.Yaw), 0f, MathF.Cos(NavigationOrbit.Yaw)));
                            var right = System.Numerics.Vector3.Normalize(System.Numerics.Vector3.Cross(System.Numerics.Vector3.UnitY, fwd));
                            NavigationOrbit.Target += right * (dx * panScale) + System.Numerics.Vector3.UnitY * (-dy * panScale);
                        }
                        if (dx != 0f || dy != 0f)
                        {
                            NotifySceneCameraMoved(pointerDrag: true);
                        }
                        RequestNextFrameRendering();
                    }
                    e.Handled = true;
                    return;
                }

                if (isLeft)
                {
                    dx *= 0.01f;
                    dy *= 0.01f;
                    viewMatrixData *= Matrix4.CreateRotationX(dy);
                    viewMatrixData *= Matrix4.CreateRotationY(dx);
                }
                else if (isRight)
                {
                    dx *= 0.003f;
                    dy *= 0.003f;
                    viewMatrixData *= Matrix4.CreateTranslation(-dx, dy, 0);
                }

                InvalidatePreviewCamera();
            }
            else
            {
                mpos = e.GetPosition(this);
                if (IsTransformGizmoActive)
                {
                    TryUpdateTransformGizmoPointer(mpos, isLeftButtonPressed: false);
                }
            }

            e.Handled = true;
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            float delta = (float)e.Delta.Y;
            if (IsUnifiedSceneRendererActive)
            {
                if (IsPlanarCameraActive)
                {
                    _camera.Planar.Zoom(delta);
                    NotifySceneCameraMoved();
                }
                else if (IsWalkModeActive)
                {
                    if (sceneWalkController.IsThirdPerson)
                    {
                        sceneWalkController.AdjustThirdPersonDistance(delta);
                        sceneWalkController.ComputeCameraPose(sceneColliderIndex, GetActiveWalkColliderFilter(), out var eye, out _, out _);
                        activeSceneViewModel?.UpdateCameraReadout(eye);
                        if (sceneWalkController.IsPhysicsActive)
                        {
                            EnsureSceneFlyTimerRunning();
                        }
                        if (delta != 0f)
                        {
                            NotifySceneCameraMoved();
                        }
                    }
                    else if (activeSceneViewModel != null)
                    {
                        float factor = delta > 0 ? 1.15f : 0.87f;
                        activeSceneViewModel.WalkMoveSpeed = Math.Clamp(activeSceneViewModel.WalkMoveSpeed * factor, 0.5, 40.0);
                    }
                }
                else if (IsFreeCameraActive)
                {
                    float factor = delta > 0 ? 1.15f : 0.87f;
                    NavigationCamera.MoveSpeed = Math.Clamp(NavigationCamera.MoveSpeed * factor, 0.5f, 200f);
                    if (activeSceneViewModel != null)
                    {
                        activeSceneViewModel.CameraMoveSpeed = NavigationCamera.MoveSpeed;
                    }
                }
                else if (SelectedSceneCamera == null || IsInspectingIn3D)
                {
                    float factor = delta > 0 ? 0.86f : 1.16f;
                    NavigationOrbit.Distance = isUnifiedAssetPreviewMode
                        ? Math.Clamp(NavigationOrbit.Distance * factor, MathF.Max(0.05f, _camera.BaseRadius * 0.25f), MathF.Max(500f, _camera.BaseRadius * 80f))
                        : Math.Clamp(NavigationOrbit.Distance * factor, 0.5f, 5000f);
                    if (delta != 0f)
                    {
                        NotifySceneCameraMoved();
                    }
                }
                RequestOpenGlFrameIfNeeded();
                e.Handled = true;
                return;
            }
            viewMatrixData *= Matrix4.CreateScale(1 + delta * 0.1f);
            InvalidatePreviewCamera();
            e.Handled = true;
        }

        private readonly System.Collections.Generic.HashSet<Key> pressedFlyKeys = new();
        private bool flyShiftHeld;
        private bool flyAltHeld;
        private bool walkJumpPending;
        private global::Avalonia.Threading.DispatcherTimer? sceneFlyTimer;
        private sealed class SceneFlyRafSession
        {
            private readonly MeshPreviewControl _owner;
            private readonly WeakReference<TopLevel> _topLevel;
            public readonly Action<TimeSpan> Callback;
            public bool InFlight;

            public SceneFlyRafSession(MeshPreviewControl owner, TopLevel topLevel)
            {
                _owner = owner;
                _topLevel = new WeakReference<TopLevel>(topLevel);
                Callback = _ => _owner.OnSceneFlyRafSessionFrame(this);
            }

            public bool Matches(TopLevel topLevel)
                => _topLevel.TryGetTarget(out var current) && ReferenceEquals(current, topLevel);
        }

        private bool sceneFlyLoopActive;
        private bool isShaderHostLoopDrivingNavigation;
        private SceneFlyRafSession? sceneFlyRafSession;
        private long sceneFlyLoopGeneration = 1;
        private long sceneFlyLastTickTimestamp;
        private long sceneFlyLastSteppedTimestamp;
        private long lastIdleWalkAvatarUpdateTimestamp;

        internal bool IsSceneNavigationLoopActive => sceneFlyLoopActive;

        internal bool IsShaderHostLoopDrivingNavigation
        {
            get => isShaderHostLoopDrivingNavigation;
            set => isShaderHostLoopDrivingNavigation = value;
        }

        private bool HasActiveWalkIdleAvatarLoop =>
            IsWalkModeActive
            && sceneWalkController.IsThirdPerson
            && ShouldUseRiggedWalkCharacter()
            && !WalkAvatarLoadFailed
            && (!HasActiveAnimatedWalkCharacter || sceneWalkCharacterAsset!.IsSkinned || sceneWalkCharacterAsset.Animations.Count > 0);

        internal bool IsContinuousNavigationActive =>
            sceneFlyLoopActive
            && !IsScene3DRenderingPaused
            && (pressedFlyKeys.Count > 0 || (IsWalkModeActive && (sceneWalkController.IsPhysicsActive || walkTeleportPending || IsWalkColliderPreparationPending)));

        internal int GetNavigationFrameDelayMs()
        {
            if (!sceneFlyLoopActive || _suspendedForHiddenTab || scene3DSuspendedByHiddenTab || !IsEffectivelyVisible)
            {
                return -1;
            }

            if (pressedFlyKeys.Count > 0 || (IsWalkModeActive && (walkTeleportPending || IsWalkColliderPreparationPending)))
            {
                return 0;
            }

            if (IsWalkModeActive && sceneWalkController.IsPhysicsActive)
            {
                int retryDelayMs = _walkJobs.GetRetryDelayMs();
                if (retryDelayMs > 0 && sceneWalkController.IsGravityGated)
                {
                    return retryDelayMs;
                }
                return 0;
            }

            if (HasActiveWalkIdleAvatarLoop)
            {
                long last = lastIdleWalkAvatarUpdateTimestamp;
                if (last <= 0)
                {
                    return 0;
                }
                double elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - last) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                int intervalMs = Services.Scene3D.Scene3DShaderViewSessionState.AnimatedIdleIntervalMs;
                return elapsedMs >= intervalMs ? 0 : Math.Max(1, (int)Math.Ceiling(intervalMs - elapsedMs));
            }

            return -1;
        }

        internal void ResumeLocalNavigationLoopIfNeeded()
        {
            if (sceneFlyLoopActive && !isShaderHostLoopDrivingNavigation && !_suspendedForHiddenTab && !scene3DSuspendedByHiddenTab && IsEffectivelyVisible)
            {
                ScheduleNextSceneFlyFrame();
            }
        }

        internal void DetachSceneFlyTimer()
        {
            StopSceneFlyTimer();
            sceneFlyRafSession = null;
            if (sceneFlyTimer != null)
            {
                sceneFlyTimer.Stop();
                sceneFlyTimer.Tick -= OnSceneFlyTimerTick;
                sceneFlyTimer = null;
            }
        }

        private void EnsureSceneFlyTimerRunning()
        {
            if (sceneFlyLoopActive || _suspendedForHiddenTab || scene3DSuspendedByHiddenTab || !IsEffectivelyVisible)
            {
                return;
            }

            sceneFlyLoopActive = true;
            sceneFlyLastTickTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            sceneFlyLastSteppedTimestamp = 0;
            if (isShaderHostLoopDrivingNavigation && activeSceneViewModel?.IsShaderViewEnabled == true)
            {
                if (sceneFlyTimer != null && sceneFlyTimer.IsEnabled)
                {
                    sceneFlyTimer.Stop();
                }
                SceneShaderLiveUpdateRequested?.Invoke();
                return;
            }

            ScheduleNextSceneFlyFrame();
        }

        private void ScheduleNextSceneFlyFrame()
        {
            if (!sceneFlyLoopActive || _suspendedForHiddenTab || scene3DSuspendedByHiddenTab || !IsEffectivelyVisible)
            {
                return;
            }

            if (isShaderHostLoopDrivingNavigation && activeSceneViewModel?.IsShaderViewEnabled == true)
            {
                if (sceneFlyTimer != null && sceneFlyTimer.IsEnabled)
                {
                    sceneFlyTimer.Stop();
                }
                return;
            }

            var topLevel = global::Avalonia.Controls.TopLevel.GetTopLevel(this);
            if (topLevel != null)
            {
                if (sceneFlyTimer != null && sceneFlyTimer.IsEnabled)
                {
                    sceneFlyTimer.Stop();
                }

                if (sceneFlyRafSession == null || !sceneFlyRafSession.Matches(topLevel))
                {
                    sceneFlyRafSession = new SceneFlyRafSession(this, topLevel);
                }

                if (!sceneFlyRafSession.InFlight)
                {
                    sceneFlyRafSession.InFlight = true;
                    try
                    {
                        topLevel.RequestAnimationFrame(sceneFlyRafSession.Callback);
                    }
                    catch
                    {
                        sceneFlyRafSession.InFlight = false;
                        throw;
                    }
                }
                return;
            }

            // Detached/headless fallback when TopLevel is unavailable.
            if (sceneFlyTimer == null)
            {
                sceneFlyTimer = new global::Avalonia.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(16) // smooth ~60 FPS fly-through & walk physics
                };
                sceneFlyTimer.Tick += OnSceneFlyTimerTick;
            }

            if (!sceneFlyTimer.IsEnabled)
            {
                sceneFlyTimer.Start();
            }
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            if (sceneFlyLoopActive)
            {
                ScheduleNextSceneFlyFrame();
            }
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            sceneFlyRafSession = null;
            if (sceneFlyTimer != null)
            {
                sceneFlyTimer.Stop();
                sceneFlyTimer.Tick -= OnSceneFlyTimerTick;
                sceneFlyTimer = null;
            }
            DetachSceneShaderTimers();
            base.OnDetachedFromVisualTree(e);
        }

        private void OnSceneFlyRafSessionFrame(SceneFlyRafSession session)
        {
            session.InFlight = false;
            if (!ReferenceEquals(session, sceneFlyRafSession) || !sceneFlyLoopActive)
            {
                return;
            }

            if (isShaderHostLoopDrivingNavigation && activeSceneViewModel?.IsShaderViewEnabled == true)
            {
                return;
            }

            OnSceneFlyAnimationFrame(sceneFlyLoopGeneration);
        }

        private void OnSceneFlyAnimationFrame(long generation)
        {
            if (!sceneFlyLoopActive || generation != sceneFlyLoopGeneration)
            {
                return;
            }

            StepSceneFlyFrame(invokedFromHost: false);
            if (sceneFlyLoopActive && generation == sceneFlyLoopGeneration)
            {
                ScheduleNextSceneFlyFrame();
            }
        }

        internal void StepActiveNavigationFrameFromHost()
        {
            if (!sceneFlyLoopActive)
            {
                return;
            }

            StepSceneFlyFrame(invokedFromHost: true);
        }

        private void StopSceneFlyTimer()
        {
            sceneFlyLoopActive = false;
            sceneFlyLoopGeneration++;
            sceneFlyLastSteppedTimestamp = 0;
            pressedFlyKeys.Clear();
            flyShiftHeld = false;
            flyAltHeld = false;
            walkJumpPending = false;
            isSceneCameraPointerDragging = false;
            if (sceneFlyTimer != null && sceneFlyTimer.IsEnabled)
            {
                sceneFlyTimer.Stop();
            }
        }

        private void OnSceneFlyTimerTick(object? sender, EventArgs e)
        {
            if (!sceneFlyLoopActive)
            {
                sceneFlyTimer?.Stop();
                return;
            }

            // Upgrade seamlessly to VSync-aligned RequestAnimationFrame once attached to a TopLevel.
            if (global::Avalonia.Controls.TopLevel.GetTopLevel(this) != null)
            {
                sceneFlyTimer?.Stop();
                StepSceneFlyFrame(invokedFromHost: false);
                if (sceneFlyLoopActive)
                {
                    ScheduleNextSceneFlyFrame();
                }
                return;
            }

            StepSceneFlyFrame(invokedFromHost: false);
        }

        private void StepSceneFlyFrame(bool invokedFromHost)
        {
            if (IsWalkModeActive)
            {
                long nowWalk = System.Diagnostics.Stopwatch.GetTimestamp();
                if (sceneFlyLastSteppedTimestamp != 0
                    && (nowWalk - sceneFlyLastSteppedTimestamp) < (long)(0.002 * System.Diagnostics.Stopwatch.Frequency))
                {
                    return;
                }

                float walkFwd = 0f, walkRight = 0f;
                if (pressedFlyKeys.Contains(Key.W) || pressedFlyKeys.Contains(Key.Up)) walkFwd += 1f;
                if (pressedFlyKeys.Contains(Key.S) || pressedFlyKeys.Contains(Key.Down)) walkFwd -= 1f;
                if (pressedFlyKeys.Contains(Key.D) || pressedFlyKeys.Contains(Key.Right)) walkRight += 1f;
                if (pressedFlyKeys.Contains(Key.A) || pressedFlyKeys.Contains(Key.Left)) walkRight -= 1f;
                bool jumpHeld = pressedFlyKeys.Contains(Key.Space);
                bool jumpPressed = walkJumpPending;
                walkJumpPending = false;

                bool hasInput = walkFwd != 0f || walkRight != 0f || jumpPressed || jumpHeld;
                if (!hasInput && !sceneWalkController.IsPhysicsActive && !walkTeleportPending && !IsWalkColliderPreparationPending)
                {
                    sceneWalkController.ClearIdleMotionInput();
                    bool needsIdleAnimLoop = HasActiveWalkIdleAvatarLoop;
                    if (needsIdleAnimLoop && !scene3DSuspendedByHiddenTab && IsEffectivelyVisible)
                    {
                        double idleElapsedMs = lastIdleWalkAvatarUpdateTimestamp <= 0
                            ? double.PositiveInfinity
                            : (nowWalk - lastIdleWalkAvatarUpdateTimestamp) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                        if (idleElapsedMs < Services.Scene3D.Scene3DShaderViewSessionState.AnimatedIdleIntervalMs)
                        {
                            return;
                        }

                        double idleRawDt = (nowWalk - sceneFlyLastTickTimestamp) / (double)System.Diagnostics.Stopwatch.Frequency;
                        float idleDt = (float)Math.Clamp(idleRawDt, 0.001, 0.05);
                        sceneFlyLastTickTimestamp = nowWalk;
                        lastIdleWalkAvatarUpdateTimestamp = nowWalk;
                        UpdateWalkCharacterAnimationAndFootIk(idleDt, notify: !invokedFromHost);
                        if (invokedFromHost)
                        {
                            MarkSceneShaderDirty();
                            RequestOpenGlFrameIfNeeded();
                        }
                        sceneFlyLastSteppedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                        return;
                    }

                    sceneFlyLastTickTimestamp = nowWalk;
                    StopSceneFlyTimer();
                    if (isScene3DMode && !scene3DSuspendedByHiddenTab && IsEffectivelyVisible)
                    {
                        RefreshScene3DShaderCameraNow();
                        MarkSceneShaderDirty();
                        if (!invokedFromHost)
                        {
                            SceneShaderLiveUpdateRequested?.Invoke();
                        }
                    }
                    return;
                }

                double rawWalkDt = (nowWalk - sceneFlyLastTickTimestamp) / (double)System.Diagnostics.Stopwatch.Frequency;
                float walkDt = (float)Math.Clamp(rawWalkDt, 0.001, 0.05);
                sceneFlyLastTickTimestamp = nowWalk;
                sceneFlyLastSteppedTimestamp = nowWalk;

                StepWalkControllerFromTimer(walkDt, walkFwd, walkRight, jumpPressed, jumpHeld, flyShiftHeld, flyAltHeld, deferLiveUpdateToHost: invokedFromHost);
                sceneFlyLastSteppedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                return;
            }

            if (!IsFreeCameraActive || pressedFlyKeys.Count == 0)
            {
                StopSceneFlyTimer();
                return;
            }

            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (sceneFlyLastSteppedTimestamp != 0
                && (now - sceneFlyLastSteppedTimestamp) < (long)(0.002 * System.Diagnostics.Stopwatch.Frequency))
            {
                return;
            }
            double rawDt = (now - sceneFlyLastTickTimestamp) / (double)System.Diagnostics.Stopwatch.Frequency;
            float dt = (float)Math.Clamp(rawDt, 0.004, 0.08);
            sceneFlyLastTickTimestamp = now;
            sceneFlyLastSteppedTimestamp = now;

            float fwd = 0f, right = 0f, up = 0f;
            if (pressedFlyKeys.Contains(Key.W) || pressedFlyKeys.Contains(Key.Up)) fwd += 1f;
            if (pressedFlyKeys.Contains(Key.S) || pressedFlyKeys.Contains(Key.Down)) fwd -= 1f;
            if (pressedFlyKeys.Contains(Key.D) || pressedFlyKeys.Contains(Key.Right)) right += 1f;
            if (pressedFlyKeys.Contains(Key.A) || pressedFlyKeys.Contains(Key.Left)) right -= 1f;
            if (pressedFlyKeys.Contains(Key.E) || pressedFlyKeys.Contains(Key.Space)) up += 1f;
            if (pressedFlyKeys.Contains(Key.Q) || pressedFlyKeys.Contains(Key.C)) up -= 1f;

            if (fwd == 0f && right == 0f && up == 0f)
            {
                return;
            }

            float mult = flyShiftHeld ? 3.5f : (flyAltHeld ? 0.25f : 1.0f);
            NavigationCamera.Move(fwd, right, up, dt, mult);
            activeSceneViewModel?.UpdateCameraReadout(NavigationCamera.Position);
            NotifySceneCameraMoved(deferLiveUpdateToHost: invokedFromHost);
            RequestOpenGlFrameIfNeeded();
            sceneFlyLastSteppedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            base.OnKeyUp(e);
            if (e.Key is Key.LeftShift or Key.RightShift) flyShiftHeld = false;
            if (e.Key is Key.LeftAlt or Key.RightAlt) flyAltHeld = false;
            if (pressedFlyKeys.Remove(e.Key) && pressedFlyKeys.Count == 0)
            {
                // In Walk Mode, never stop the physics timer on KeyUp: let OnSceneFlyTimerTick run live
                // deceleration & ground-support settle ticks so gravity always takes effect immediately
                // (never leaving the avatar floating on an edge or steep slope!).
                if (IsWalkModeActive)
                {
                    EnsureSceneFlyTimerRunning();
                    return;
                }

                StopSceneFlyTimer();
                if (isScene3DMode && !scene3DSuspendedByHiddenTab)
                {
                    RefreshScene3DShaderCameraNow();
                    MarkSceneShaderDirty();
                    SceneShaderLiveUpdateRequested?.Invoke();
                }
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            var isCtrl = (e.KeyModifiers & KeyModifiers.Control) != 0;
            if (!isCtrl && IsTransformGizmoActive)
            {
                if (e.Key == Key.D1 || (!IsFreeCameraActive && e.Key == Key.W))
                {
                    Scene3DGizmoModeShortcutRequested?.Invoke(Services.Scene3DGizmoMode.Translate);
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.D2 || (!IsFreeCameraActive && e.Key == Key.E))
                {
                    Scene3DGizmoModeShortcutRequested?.Invoke(Services.Scene3DGizmoMode.Rotate);
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.D3 || (!IsFreeCameraActive && e.Key == Key.R))
                {
                    Scene3DGizmoModeShortcutRequested?.Invoke(Services.Scene3DGizmoMode.Scale);
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.X)
                {
                    Scene3DGizmoSpaceToggleRequested?.Invoke();
                    e.Handled = true;
                    return;
                }
            }

            if (!isCtrl && IsUnifiedSceneRendererActive)
            {
                if (e.Key is Key.R or Key.F)
                {
                    if (isUnifiedAssetPreviewMode)
                    {
                        ResetUnifiedOrbitView();
                    }
                    else
                    {
                        ResetSceneFreeCamera();
                    }
                    e.Handled = true;
                    return;
                }

                if (IsWalkModeActive)
                {
                    flyShiftHeld = (e.KeyModifiers & KeyModifiers.Shift) != 0 || e.Key is Key.LeftShift or Key.RightShift;
                    flyAltHeld = (e.KeyModifiers & KeyModifiers.Alt) != 0 || e.Key is Key.LeftAlt or Key.RightAlt;
                    if (e.Key is Key.LeftShift or Key.RightShift)
                    {
                        EnsureSceneFlyTimerRunning();
                        e.Handled = true;
                        return;
                    }
                    if (e.Key == Key.Escape)
                    {
                        ReleaseWalkMouseLookLock(pauseHover: true);
                        e.Handled = true;
                        return;
                    }
                    if (e.Key is Key.LeftAlt or Key.RightAlt)
                    {
                        flyAltHeld = true;
                        if (walkMouseLookLocked)
                        {
                            ReleaseWalkMouseLookLock(pauseHover: false);
                        }
                        walkHoverLookInitialized = false;
                        e.Handled = true;
                        return;
                    }
                    if (e.Key == Key.V)
                    {
                        ToggleWalkPerspectiveFromShortcut();
                        e.Handled = true;
                        return;
                    }
                    if (e.Key is Key.W or Key.A or Key.S or Key.D or Key.Space
                        or Key.Up or Key.Down or Key.Left or Key.Right)
                    {
                        bool firstPress = pressedFlyKeys.Add(e.Key);
                        if (firstPress && e.Key == Key.Space)
                        {
                            walkJumpPending = true;
                        }
                        if (sceneFlyLoopActive)
                        {
                            if (firstPress && isShaderHostLoopDrivingNavigation && activeSceneViewModel?.IsShaderViewEnabled == true)
                            {
                                SceneShaderLiveUpdateRequested?.Invoke();
                            }
                        }
                        else
                        {
                            EnsureSceneFlyTimerRunning();
                        }
                        e.Handled = true;
                        return;
                    }
                }

                if (IsFreeCameraActive)
                {
                    flyShiftHeld = (e.KeyModifiers & KeyModifiers.Shift) != 0;
                    flyAltHeld = (e.KeyModifiers & KeyModifiers.Alt) != 0;
                    if (e.Key is Key.W or Key.A or Key.S or Key.D or Key.Q or Key.E or Key.C or Key.Space
                        or Key.Up or Key.Down or Key.Left or Key.Right)
                    {
                        if (pressedFlyKeys.Add(e.Key))
                        {
                            // Immediate nudge on first press + smooth continuous 60fps flight while held
                            float mult = flyShiftHeld ? 3.5f : (flyAltHeld ? 0.25f : 1.0f);
                            float fwd = (e.Key is Key.W or Key.Up) ? 1f : ((e.Key is Key.S or Key.Down) ? -1f : 0f);
                            float right = (e.Key is Key.D or Key.Right) ? 1f : ((e.Key is Key.A or Key.Left) ? -1f : 0f);
                            float up = (e.Key is Key.E or Key.Space) ? 1f : ((e.Key is Key.Q or Key.C) ? -1f : 0f);
                            NavigationCamera.Move(fwd, right, up, 0.025f, mult);
                            activeSceneViewModel?.UpdateCameraReadout(NavigationCamera.Position);
                            NotifySceneCameraMoved();
                            RequestOpenGlFrameIfNeeded();
                        }
                        EnsureSceneFlyTimerRunning();
                        e.Handled = true;
                        return;
                    }
                }
            }

            if (!isCtrl)
            {
                if (e.Key == Key.Left || e.Key == Key.A)
                {
                    RotateLeft90();
                    e.Handled = true;
                    return;
                }
                else if (e.Key == Key.Right || e.Key == Key.D)
                {
                    RotateRight90();
                    e.Handled = true;
                    return;
                }
                else if (e.Key == Key.Up || e.Key == Key.W)
                {
                    RotateUp90();
                    e.Handled = true;
                    return;
                }
                else if (e.Key == Key.Down || e.Key == Key.S)
                {
                    RotateDown90();
                    e.Handled = true;
                    return;
                }
            }

            base.OnKeyDown(e);

            if (isCtrl)
            {
                if (e.Key == Key.W)
                {
                    wireFrameMode = (wireFrameMode + 1) % 3;
                    InvalidatePreviewCamera();
                    DisplayOptionsChanged?.Invoke();
                    e.Handled = true;
                }
                else if (e.Key == Key.S)
                {
                    if (HasLoadedTextures || isUnifiedAssetPreviewMode)
                    {
                        useTextures = !useTextures;
                    }
                    else
                    {
                        shadeMode = shadeMode == 0 ? 1 : 0;
                    }
                    InvalidatePreviewCamera();
                    DisplayOptionsChanged?.Invoke();
                    e.Handled = true;
                }
                else if (e.Key == Key.N)
                {
                    NormalMode = normalMode == 0 ? 1 : 0;
                    InvalidatePreviewCamera();
                    DisplayOptionsChanged?.Invoke();
                    e.Handled = true;
                }
                else if (e.Key == Key.B && isAvatarMode)
                {
                    showSkeleton = !showSkeleton;
                    InvalidatePreviewCamera();
                    DisplayOptionsChanged?.Invoke();
                    e.Handled = true;
                }
            }
        }
    }
}
