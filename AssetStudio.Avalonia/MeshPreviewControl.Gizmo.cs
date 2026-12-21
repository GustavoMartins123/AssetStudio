#nullable enable
using System;
using static AssetStudio.Avalonia.Services.Viewport.SceneGlProgramFactory;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services;
using OpenTK.Graphics.OpenGL;

namespace AssetStudio.Avalonia
{
    using Matrix4 = OpenTK.Mathematics.Matrix4;
    using NumMat4 = System.Numerics.Matrix4x4;
    using NumQuat = System.Numerics.Quaternion;
    using NumVec3 = System.Numerics.Vector3;

    public partial class MeshPreviewControl
    {
        private const string vsSceneGizmoSource = @"
layout(location = 0) in vec3 aPos;
layout(location = 1) in vec3 aNormal;
layout(location = 2) in vec3 aColor;
uniform mat4 viewMatrix;
uniform mat4 projMatrix;
out vec3 vNormal;
out vec3 vColor;
void main()
{
	gl_Position = projMatrix * viewMatrix * vec4(aPos, 1.0);
	vNormal = aNormal;
	vColor = aColor;
}";

        private const string fsSceneGizmoSource = @"
in vec3 vNormal;
in vec3 vColor;
layout(location = 0) out vec4 outputColor;
void main()
{
	vec3 n = length(vNormal) > 1e-5 ? normalize(vNormal) : vec3(0.0, 1.0, 0.0);
	float shade = 0.72 + 0.28 * abs(dot(n, normalize(vec3(0.45, 0.78, 0.42))));
	outputColor = vec4(clamp(vColor * shade, 0.0, 1.0), 0.96);
}";

        private int pgmSceneGizmoID;
        private bool sceneGizmoShaderCompileAttempted;
        private int uniformViewMatrixSceneGizmo = -1;
        private int uniformProjMatrixSceneGizmo = -1;
        private int sceneGizmoVao;
        private int sceneGizmoVbo;
        private int sceneGizmoVboCapacityFloats;
        private readonly List<float> sceneGizmoVertScratch = new(8192);

        private bool scene3DGizmoEnabled;
        private Scene3DGizmoMode scene3DGizmoMode = Scene3DGizmoMode.Translate;
        private Scene3DGizmoSpace scene3DGizmoSpace = Scene3DGizmoSpace.World;
        private NumMat4 scene3DGizmoWorldMatrixRH = NumMat4.Identity;
        private NumMat4 scene3DGizmoParentWorldLH = NumMat4.Identity;
        private NumVec3 scene3DGizmoLocalPos;
        private NumQuat scene3DGizmoLocalRot = NumQuat.Identity;
        private NumVec3 scene3DGizmoLocalScale = NumVec3.One;

        private Scene3DGizmoAxis scene3DGizmoHoveredAxis = Scene3DGizmoAxis.None;
        private Scene3DGizmoAxis scene3DGizmoDragAxis = Scene3DGizmoAxis.None;
        private NumVec3 gizmoDragStartPivotRH;
        private NumVec3 gizmoDragStartAxisDirRH;
        private NumVec3 gizmoDragStartAxisU;
        private NumVec3 gizmoDragStartAxisV;
        private float gizmoDragStartScale;
        private float gizmoDragStartAxisT;
        private float gizmoDragStartAngleRad;
        private bool gizmoDragUseScreenAngleFallback;
        private global::Avalonia.Point gizmoDragStartPointerPos;
        private NumVec3 gizmoDragStartLocalPos;
        private NumQuat gizmoDragStartLocalRot = NumQuat.Identity;
        private NumVec3 gizmoDragStartLocalScale = NumVec3.One;
        private float gizmoDragCurrentAngleDeltaRad;

        public event Action<NumVec3, NumQuat, NumVec3>? Scene3DGizmoTransformUpdated;
        public event Action<Scene3DGizmoMode>? Scene3DGizmoModeShortcutRequested;
        public event Action? Scene3DGizmoSpaceToggleRequested;

        internal bool IsTransformGizmoActive => scene3DGizmoEnabled && isScene3DMode && activeSceneViewModel != null;
        internal bool IsTransformGizmoDragging => scene3DGizmoDragAxis != Scene3DGizmoAxis.None;

        public void SetTransformGizmoState(
            bool enabled,
            Scene3DGizmoMode mode,
            Scene3DGizmoSpace space,
            NumMat4 liveWorldMatrixRH,
            NumMat4 parentWorldMatrixLH,
            NumVec3 localPos,
            NumQuat localRot,
            NumVec3 localScale)
        {
            var normalizedRot = localRot.LengthSquared() > 1e-12f ? NumQuat.Normalize(localRot) : NumQuat.Identity;
            bool unchanged = scene3DGizmoEnabled == enabled
                && scene3DGizmoMode == mode
                && scene3DGizmoSpace == space
                && scene3DGizmoWorldMatrixRH == liveWorldMatrixRH
                && scene3DGizmoParentWorldLH == parentWorldMatrixLH
                && scene3DGizmoLocalPos == localPos
                && scene3DGizmoLocalRot == normalizedRot
                && scene3DGizmoLocalScale == localScale;
            if (unchanged)
            {
                return;
            }

            scene3DGizmoEnabled = enabled;
            scene3DGizmoMode = mode;
            scene3DGizmoSpace = space;
            scene3DGizmoWorldMatrixRH = liveWorldMatrixRH;
            scene3DGizmoParentWorldLH = parentWorldMatrixLH;
            scene3DGizmoLocalPos = localPos;
            scene3DGizmoLocalRot = normalizedRot;
            scene3DGizmoLocalScale = localScale;

            if (!enabled)
            {
                scene3DGizmoHoveredAxis = Scene3DGizmoAxis.None;
                scene3DGizmoDragAxis = Scene3DGizmoAxis.None;
                gizmoDragCurrentAngleDeltaRad = 0f;
            }

            if (IsUnifiedSceneRendererActive)
            {
                RequestNextFrameRendering();
            }
        }

        public void DisableTransformGizmo()
        {
            bool wasEnabled = scene3DGizmoEnabled || scene3DGizmoDragAxis != Scene3DGizmoAxis.None;
            scene3DGizmoEnabled = false;
            scene3DGizmoHoveredAxis = Scene3DGizmoAxis.None;
            scene3DGizmoDragAxis = Scene3DGizmoAxis.None;
            gizmoDragCurrentAngleDeltaRad = 0f;
            if (wasEnabled && IsUnifiedSceneRendererActive)
            {
                RequestNextFrameRendering();
            }
        }

        private bool TryCreateScene3DGizmoRay(
            double x,
            double y,
            out NumVec3 rayOrigin,
            out NumVec3 rayDir,
            out NumVec3 cameraPos)
        {
            rayOrigin = NumVec3.Zero;
            rayDir = -NumVec3.UnitZ;
            cameraPos = NumVec3.Zero;

            var vm = activeSceneViewModel;
            if (!IsTransformGizmoActive || vm == null || Bounds.Width <= 1.0 || Bounds.Height <= 1.0)
            {
                return false;
            }

            float width = (float)Bounds.Width;
            float height = (float)Bounds.Height;
            ComputeActiveScene3DMatrices(vm, width / height, out var sysView, out var sysProj, out cameraPos);
            var sysViewProj = sysView * sysProj;
            return Scene3DRayPicker.CreateCameraRayFromViewportPoint((float)x, (float)y, width, height, sysViewProj, out rayOrigin, out rayDir);
        }

        internal bool TryBeginTransformGizmoDrag(global::Avalonia.Point pos)
        {
            if (!IsTransformGizmoActive)
            {
                return false;
            }

            if (!TryCreateScene3DGizmoRay(pos.X, pos.Y, out var rayOrigin, out var rayDir, out var camPos))
            {
                return false;
            }

            Scene3DGizmoMath.ComputeGizmoBasisRH(
                scene3DGizmoWorldMatrixRH,
                scene3DGizmoSpace,
                scene3DGizmoMode,
                out var pivot,
                out var axisX,
                out var axisY,
                out var axisZ);
            float gizmoScale = Scene3DGizmoMath.ComputeGizmoWorldScale(pivot, camPos);
            var hitAxis = Scene3DGizmoMath.HitTestGizmo(
                rayOrigin,
                rayDir,
                pivot,
                axisX,
                axisY,
                axisZ,
                gizmoScale,
                scene3DGizmoMode);

            if (hitAxis == Scene3DGizmoAxis.None)
            {
                return false;
            }

            scene3DGizmoDragAxis = hitAxis;
            scene3DGizmoHoveredAxis = hitAxis;
            scene3DPointerDownLeft = false;

            gizmoDragStartPivotRH = pivot;
            gizmoDragStartScale = gizmoScale;
            gizmoDragStartPointerPos = pos;
            gizmoDragStartLocalPos = scene3DGizmoLocalPos;
            gizmoDragStartLocalRot = scene3DGizmoLocalRot;
            gizmoDragStartLocalScale = scene3DGizmoLocalScale;
            gizmoDragCurrentAngleDeltaRad = 0f;

            var axisDir = Scene3DGizmoMath.GetAxisDirection(hitAxis, axisX, axisY, axisZ);
            gizmoDragStartAxisDirRH = axisDir;
            (gizmoDragStartAxisU, gizmoDragStartAxisV) = hitAxis switch
            {
                Scene3DGizmoAxis.X => (axisY, axisZ),
                Scene3DGizmoAxis.Y => (axisZ, axisX),
                _ => (axisX, axisY)
            };

            if (scene3DGizmoMode is Scene3DGizmoMode.Translate or Scene3DGizmoMode.Scale && hitAxis != Scene3DGizmoAxis.Uniform)
            {
                if (!Scene3DGizmoMath.ComputeClosestPointOnAxisRay(rayOrigin, rayDir, pivot, axisDir, out gizmoDragStartAxisT))
                {
                    gizmoDragStartAxisT = 0f;
                }
            }
            else if (scene3DGizmoMode == Scene3DGizmoMode.Rotate)
            {
                gizmoDragUseScreenAngleFallback = !Scene3DGizmoMath.TryComputePlaneAngleRadians(
                    rayOrigin,
                    rayDir,
                    pivot,
                    axisDir,
                    gizmoDragStartAxisU,
                    gizmoDragStartAxisV,
                    out gizmoDragStartAngleRad);
            }

            RequestNextFrameRendering();
            return true;
        }

        internal bool TryUpdateTransformGizmoPointer(global::Avalonia.Point pos, bool isLeftButtonPressed)
        {
            if (!IsTransformGizmoActive)
            {
                if (scene3DGizmoDragAxis != Scene3DGizmoAxis.None)
                {
                    EndTransformGizmoDrag();
                }
                return false;
            }

            if (scene3DGizmoDragAxis != Scene3DGizmoAxis.None)
            {
                if (!isLeftButtonPressed)
                {
                    EndTransformGizmoDrag();
                    return false;
                }

                if (!TryCreateScene3DGizmoRay(pos.X, pos.Y, out var rayOrigin, out var rayDir, out _))
                {
                    return true;
                }

                var newLocalPos = gizmoDragStartLocalPos;
                var newLocalRot = gizmoDragStartLocalRot;
                var newLocalScale = gizmoDragStartLocalScale;
                bool changed = false;

                if (scene3DGizmoMode == Scene3DGizmoMode.Translate)
                {
                    if (Scene3DGizmoMath.ComputeClosestPointOnAxisRay(rayOrigin, rayDir, gizmoDragStartPivotRH, gizmoDragStartAxisDirRH, out float tCur))
                    {
                        float deltaT = tCur - gizmoDragStartAxisT;
                        if (float.IsFinite(deltaT))
                        {
                            // Clamp single-frame pathological grazing projection jumps
                            float maxRange = MathF.Max(50f, gizmoDragStartScale * 250f);
                            deltaT = Math.Clamp(deltaT, -maxRange, maxRange);
                            var targetWorldRH = gizmoDragStartPivotRH + gizmoDragStartAxisDirRH * deltaT;
                            newLocalPos = Scene3DGizmoMath.WorldPositionRHToLocalPositionLH(targetWorldRH, scene3DGizmoParentWorldLH);
                            changed = true;
                        }
                    }
                }
                else if (scene3DGizmoMode == Scene3DGizmoMode.Rotate)
                {
                    float deltaAngle;
                    if (!gizmoDragUseScreenAngleFallback
                        && Scene3DGizmoMath.TryComputePlaneAngleRadians(
                            rayOrigin,
                            rayDir,
                            gizmoDragStartPivotRH,
                            gizmoDragStartAxisDirRH,
                            gizmoDragStartAxisU,
                            gizmoDragStartAxisV,
                            out float curAngle))
                    {
                        deltaAngle = curAngle - gizmoDragStartAngleRad;
                    }
                    else
                    {
                        deltaAngle = (float)((pos.X - gizmoDragStartPointerPos.X) * 0.012);
                    }

                    if (float.IsFinite(deltaAngle))
                    {
                        gizmoDragCurrentAngleDeltaRad = deltaAngle;
                        newLocalRot = Scene3DGizmoMath.ApplyWorldRotationDeltaRHToLocalLH(
                            gizmoDragStartLocalRot,
                            scene3DGizmoParentWorldLH,
                            gizmoDragStartAxisDirRH,
                            deltaAngle);
                        changed = true;
                    }
                }
                else if (scene3DGizmoMode == Scene3DGizmoMode.Scale)
                {
                    if (scene3DGizmoDragAxis == Scene3DGizmoAxis.Uniform)
                    {
                        float factor = MathF.Max(0.01f, 1f + (float)((pos.X - gizmoDragStartPointerPos.X) * 0.006));
                        newLocalScale = gizmoDragStartLocalScale * factor;
                        changed = true;
                    }
                    else if (Scene3DGizmoMath.ComputeClosestPointOnAxisRay(rayOrigin, rayDir, gizmoDragStartPivotRH, gizmoDragStartAxisDirRH, out float tCur))
                    {
                        float deltaT = tCur - gizmoDragStartAxisT;
                        float factor = MathF.Max(0.01f, 1f + deltaT / MathF.Max(0.05f, gizmoDragStartScale));
                        newLocalScale = scene3DGizmoDragAxis switch
                        {
                            Scene3DGizmoAxis.X => new NumVec3(gizmoDragStartLocalScale.X * factor, gizmoDragStartLocalScale.Y, gizmoDragStartLocalScale.Z),
                            Scene3DGizmoAxis.Y => new NumVec3(gizmoDragStartLocalScale.X, gizmoDragStartLocalScale.Y * factor, gizmoDragStartLocalScale.Z),
                            Scene3DGizmoAxis.Z => new NumVec3(gizmoDragStartLocalScale.X, gizmoDragStartLocalScale.Y, gizmoDragStartLocalScale.Z * factor),
                            _ => gizmoDragStartLocalScale
                        };
                        changed = true;
                    }
                }

                if (changed)
                {
                    scene3DGizmoLocalPos = newLocalPos;
                    scene3DGizmoLocalRot = newLocalRot;
                    scene3DGizmoLocalScale = newLocalScale;
                    var worldLH = Scene3DGizmoMath.BuildUnityLocalMatrixLH(newLocalPos, newLocalRot, newLocalScale) * scene3DGizmoParentWorldLH;
                    scene3DGizmoWorldMatrixRH = Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(worldLH);
                    Scene3DGizmoTransformUpdated?.Invoke(newLocalPos, newLocalRot, newLocalScale);
                    RequestNextFrameRendering();
                }

                return true;
            }

            // Hover highlighting when pointer moves without buttons pressed
            if (!isLeftButtonPressed && TryCreateScene3DGizmoRay(pos.X, pos.Y, out var hoverOrigin, out var hoverDir, out var camPos))
            {
                Scene3DGizmoMath.ComputeGizmoBasisRH(
                    scene3DGizmoWorldMatrixRH,
                    scene3DGizmoSpace,
                    out var pivot,
                    out var axisX,
                    out var axisY,
                    out var axisZ);
                float gizmoScale = Scene3DGizmoMath.ComputeGizmoWorldScale(pivot, camPos);
                var nextHover = Scene3DGizmoMath.HitTestGizmo(
                    hoverOrigin,
                    hoverDir,
                    pivot,
                    axisX,
                    axisY,
                    axisZ,
                    gizmoScale,
                    scene3DGizmoMode);
                if (nextHover != scene3DGizmoHoveredAxis)
                {
                    scene3DGizmoHoveredAxis = nextHover;
                    RequestNextFrameRendering();
                }
            }

            return false;
        }

        internal void EndTransformGizmoDrag()
        {
            if (scene3DGizmoDragAxis != Scene3DGizmoAxis.None)
            {
                scene3DGizmoDragAxis = Scene3DGizmoAxis.None;
                gizmoDragCurrentAngleDeltaRad = 0f;
                RequestNextFrameRendering();
            }
        }

        private void EnsureScene3DGizmoShaderReady()
        {
            if (pgmSceneGizmoID != 0 || sceneGizmoShaderCompileAttempted)
            {
                return;
            }

            sceneGizmoShaderCompileAttempted = true;
            try
            {
                string glslVersion = isGles ? "#version 300 es" : "#version 330 core";
                string precision = isGles ? "precision mediump float;" : "";
                pgmSceneGizmoID = CreateShaderProgram(
                    glslVersion,
                    precision,
                    vsSceneGizmoSource,
                    fsSceneGizmoSource,
                    nameof(pgmSceneGizmoID));
                uniformViewMatrixSceneGizmo = GL.GetUniformLocation(pgmSceneGizmoID, "viewMatrix");
                uniformProjMatrixSceneGizmo = GL.GetUniformLocation(pgmSceneGizmoID, "projMatrix");
            }
            catch
            {
                pgmSceneGizmoID = 0;
            }
        }

        private void CleanupScene3DGizmoResources()
        {
            if (sceneGizmoVao != 0)
            {
                GL.DeleteVertexArray(sceneGizmoVao);
                sceneGizmoVao = 0;
            }
            if (sceneGizmoVbo != 0)
            {
                GL.DeleteBuffer(sceneGizmoVbo);
                sceneGizmoVbo = 0;
            }
            sceneGizmoVboCapacityFloats = 0;
            DeleteProgramIfCreated(ref pgmSceneGizmoID);
            sceneGizmoShaderCompileAttempted = false;
        }

        private void RenderScene3DTransformGizmo(ref Matrix4 glView, ref Matrix4 glProj, NumVec3 activeCamPos)
        {
            if (!IsTransformGizmoActive)
            {
                return;
            }

            EnsureScene3DGizmoShaderReady();
            if (pgmSceneGizmoID == 0)
            {
                return;
            }

            Scene3DGizmoMath.ComputeGizmoBasisRH(
                scene3DGizmoWorldMatrixRH,
                scene3DGizmoSpace,
                scene3DGizmoMode,
                out var pivot,
                out var axisX,
                out var axisY,
                out var axisZ);
            float scale = Scene3DGizmoMath.ComputeGizmoWorldScale(pivot, activeCamPos);

            var activeHighlight = scene3DGizmoDragAxis != Scene3DGizmoAxis.None
                ? scene3DGizmoDragAxis
                : scene3DGizmoHoveredAxis;

            var colorX = activeHighlight == Scene3DGizmoAxis.X ? new NumVec3(1.0f, 0.92f, 0.18f) : new NumVec3(0.95f, 0.24f, 0.24f);
            var colorY = activeHighlight == Scene3DGizmoAxis.Y ? new NumVec3(1.0f, 0.92f, 0.18f) : new NumVec3(0.24f, 0.88f, 0.32f);
            var colorZ = activeHighlight == Scene3DGizmoAxis.Z ? new NumVec3(1.0f, 0.92f, 0.18f) : new NumVec3(0.24f, 0.58f, 0.98f);
            var colorCenter = activeHighlight == Scene3DGizmoAxis.Uniform ? new NumVec3(1.0f, 0.92f, 0.18f) : new NumVec3(0.94f, 0.96f, 0.98f);

            var verts = sceneGizmoVertScratch;
            verts.Clear();

            if (scene3DGizmoMode == Scene3DGizmoMode.Translate)
            {
                AppendGizmoCube(verts, pivot, axisX, axisY, axisZ, scale * 0.065f, colorCenter);
                AppendGizmoArrow(verts, pivot, axisX, axisY, axisZ, scale, activeHighlight == Scene3DGizmoAxis.X, colorX);
                AppendGizmoArrow(verts, pivot, axisY, axisZ, axisX, scale, activeHighlight == Scene3DGizmoAxis.Y, colorY);
                AppendGizmoArrow(verts, pivot, axisZ, axisX, axisY, scale, activeHighlight == Scene3DGizmoAxis.Z, colorZ);
            }
            else if (scene3DGizmoMode == Scene3DGizmoMode.Rotate)
            {
                AppendGizmoCube(verts, pivot, axisX, axisY, axisZ, scale * 0.055f, colorCenter);
                AppendGizmoRing(verts, pivot, axisX, axisY, axisZ, scale * 0.95f, scale * (activeHighlight == Scene3DGizmoAxis.X ? 0.036f : 0.022f), colorX);
                AppendGizmoRing(verts, pivot, axisY, axisZ, axisX, scale * 0.95f, scale * (activeHighlight == Scene3DGizmoAxis.Y ? 0.036f : 0.022f), colorY);
                AppendGizmoRing(verts, pivot, axisZ, axisX, axisY, scale * 0.95f, scale * (activeHighlight == Scene3DGizmoAxis.Z ? 0.036f : 0.022f), colorZ);

                if (scene3DGizmoDragAxis is Scene3DGizmoAxis.X or Scene3DGizmoAxis.Y or Scene3DGizmoAxis.Z)
                {
                    float spokeAngle = gizmoDragStartAngleRad + gizmoDragCurrentAngleDeltaRad;
                    var spokeDir = NumVec3.Normalize(gizmoDragStartAxisU * MathF.Cos(spokeAngle) + gizmoDragStartAxisV * MathF.Sin(spokeAngle));
                    AppendGizmoCylinder(verts, pivot, pivot + spokeDir * (scale * 0.95f), gizmoDragStartAxisDirRH, NumVec3.Cross(spokeDir, gizmoDragStartAxisDirRH), scale * 0.016f, new NumVec3(1.0f, 0.95f, 0.25f), 6);
                }
            }
            else
            {
                AppendGizmoCube(verts, pivot, axisX, axisY, axisZ, scale * (activeHighlight == Scene3DGizmoAxis.Uniform ? 0.125f : 0.095f), colorCenter);
                AppendGizmoScaleHandle(verts, pivot, axisX, axisY, axisZ, scale, activeHighlight == Scene3DGizmoAxis.X, colorX);
                AppendGizmoScaleHandle(verts, pivot, axisY, axisZ, axisX, scale, activeHighlight == Scene3DGizmoAxis.Y, colorY);
                AppendGizmoScaleHandle(verts, pivot, axisZ, axisX, axisY, scale, activeHighlight == Scene3DGizmoAxis.Z, colorZ);
            }

            int totalFloats = verts.Count;
            int totalVertices = totalFloats / 9; // pos(3) + normal(3) + color(3)
            if (totalVertices < 3)
            {
                return;
            }

            var spanArray = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(verts);
            if (sceneGizmoVao == 0)
            {
                sceneGizmoVao = GL.GenVertexArray();
                sceneGizmoVbo = GL.GenBuffer();
                GL.BindVertexArray(sceneGizmoVao);
                GL.BindBuffer(BufferTarget.ArrayBuffer, sceneGizmoVbo);
                sceneGizmoVboCapacityFloats = Math.Max(totalFloats, 8192);
                GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(sceneGizmoVboCapacityFloats * sizeof(float)), IntPtr.Zero, BufferUsageHint.StreamDraw);
                const int stride = 9 * sizeof(float);
                GL.EnableVertexAttribArray(0);
                GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, stride, 0);
                GL.EnableVertexAttribArray(1);
                GL.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, stride, 3 * sizeof(float));
                GL.EnableVertexAttribArray(2);
                GL.VertexAttribPointer(2, 3, VertexAttribPointerType.Float, false, stride, 6 * sizeof(float));
            }
            else
            {
                GL.BindVertexArray(sceneGizmoVao);
                GL.BindBuffer(BufferTarget.ArrayBuffer, sceneGizmoVbo);
                if (totalFloats > sceneGizmoVboCapacityFloats)
                {
                    sceneGizmoVboCapacityFloats = Math.Max(totalFloats, sceneGizmoVboCapacityFloats * 2);
                    GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(sceneGizmoVboCapacityFloats * sizeof(float)), IntPtr.Zero, BufferUsageHint.StreamDraw);
                }
            }

            unsafe
            {
                fixed (float* ptr = spanArray)
                {
                    GL.BufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, (IntPtr)(totalFloats * sizeof(float)), (IntPtr)ptr);
                }
            }

            GL.UseProgram(pgmSceneGizmoID);
            if (uniformViewMatrixSceneGizmo >= 0) GL.UniformMatrix4(uniformViewMatrixSceneGizmo, false, ref glView);
            if (uniformProjMatrixSceneGizmo >= 0) GL.UniformMatrix4(uniformProjMatrixSceneGizmo, false, ref glProj);

            GL.Disable(EnableCap.DepthTest);
            GL.Disable(EnableCap.CullFace);
            GL.DrawArrays(PrimitiveType.Triangles, 0, totalVertices);
            GL.Enable(EnableCap.DepthTest);
            GL.BindVertexArray(0);
        }

        private static void AppendGizmoArrow(
            List<float> dst,
            NumVec3 pivot,
            NumVec3 axis,
            NumVec3 orthoU,
            NumVec3 orthoV,
            float scale,
            bool highlighted,
            NumVec3 color)
        {
            float shaftRadius = scale * (highlighted ? 0.032f : 0.022f);
            float coneRadius = scale * (highlighted ? 0.095f : 0.075f);
            var shaftStart = pivot + axis * (scale * 0.08f);
            var shaftEnd = pivot + axis * (scale * 0.86f);
            var tip = pivot + axis * (scale * 1.14f);

            AppendGizmoCylinder(dst, shaftStart, shaftEnd, orthoU, orthoV, shaftRadius, color, 8);
            AppendGizmoCone(dst, shaftEnd, tip, axis, orthoU, orthoV, coneRadius, color, 12);
        }

        private static void AppendGizmoScaleHandle(
            List<float> dst,
            NumVec3 pivot,
            NumVec3 axis,
            NumVec3 orthoU,
            NumVec3 orthoV,
            float scale,
            bool highlighted,
            NumVec3 color)
        {
            float shaftRadius = scale * (highlighted ? 0.030f : 0.020f);
            float cubeHalf = scale * (highlighted ? 0.090f : 0.070f);
            var shaftStart = pivot + axis * (scale * 0.10f);
            var shaftEnd = pivot + axis * (scale * 0.92f);
            var cubeCenter = pivot + axis * (scale * 0.98f);

            AppendGizmoCylinder(dst, shaftStart, shaftEnd, orthoU, orthoV, shaftRadius, color, 8);
            AppendGizmoCube(dst, cubeCenter, axis, orthoU, orthoV, cubeHalf, color);
        }

        private static void AppendGizmoRing(
            List<float> dst,
            NumVec3 pivot,
            NumVec3 normal,
            NumVec3 u,
            NumVec3 v,
            float majorRadius,
            float tubeRadius,
            NumVec3 color)
        {
            const int majorSegs = 48;
            const int minorSegs = 6;
            float majorStep = MathF.Tau / majorSegs;
            float minorStep = MathF.Tau / minorSegs;

            for (int i = 0; i < majorSegs; i++)
            {
                float a0 = i * majorStep;
                float a1 = (i + 1) * majorStep;
                var r0 = u * MathF.Cos(a0) + v * MathF.Sin(a0);
                var r1 = u * MathF.Cos(a1) + v * MathF.Sin(a1);
                var c0 = pivot + r0 * majorRadius;
                var c1 = pivot + r1 * majorRadius;

                for (int j = 0; j < minorSegs; j++)
                {
                    float b0 = j * minorStep;
                    float b1 = (j + 1) * minorStep;
                    float cb0 = MathF.Cos(b0), sb0 = MathF.Sin(b0);
                    float cb1 = MathF.Cos(b1), sb1 = MathF.Sin(b1);

                    var n00 = r0 * cb0 + normal * sb0;
                    var n01 = r0 * cb1 + normal * sb1;
                    var n10 = r1 * cb0 + normal * sb0;
                    var n11 = r1 * cb1 + normal * sb1;

                    var p00 = c0 + n00 * tubeRadius;
                    var p01 = c0 + n01 * tubeRadius;
                    var p10 = c1 + n10 * tubeRadius;
                    var p11 = c1 + n11 * tubeRadius;

                    AppendTri(dst, p00, n00, p10, n10, p11, n11, color);
                    AppendTri(dst, p00, n00, p11, n11, p01, n01, color);
                }
            }
        }

        private static void AppendGizmoCylinder(
            List<float> dst,
            NumVec3 start,
            NumVec3 end,
            NumVec3 u,
            NumVec3 v,
            float radius,
            NumVec3 color,
            int sides)
        {
            float step = MathF.Tau / sides;
            for (int i = 0; i < sides; i++)
            {
                float a0 = i * step;
                float a1 = (i + 1) * step;
                var d0 = u * MathF.Cos(a0) + v * MathF.Sin(a0);
                var d1 = u * MathF.Cos(a1) + v * MathF.Sin(a1);

                var s0 = start + d0 * radius;
                var s1 = start + d1 * radius;
                var e0 = end + d0 * radius;
                var e1 = end + d1 * radius;

                AppendTri(dst, s0, d0, e0, d0, e1, d1, color);
                AppendTri(dst, s0, d0, e1, d1, s1, d1, color);
            }
        }

        private static void AppendGizmoCone(
            List<float> dst,
            NumVec3 baseCenter,
            NumVec3 tip,
            NumVec3 axis,
            NumVec3 u,
            NumVec3 v,
            float radius,
            NumVec3 color,
            int sides)
        {
            float step = MathF.Tau / sides;
            for (int i = 0; i < sides; i++)
            {
                float a0 = i * step;
                float a1 = (i + 1) * step;
                var d0 = u * MathF.Cos(a0) + v * MathF.Sin(a0);
                var d1 = u * MathF.Cos(a1) + v * MathF.Sin(a1);
                var b0 = baseCenter + d0 * radius;
                var b1 = baseCenter + d1 * radius;
                var sideN = NumVec3.Normalize(d0 + d1 + axis * 0.5f);

                AppendTri(dst, b0, sideN, tip, sideN, b1, sideN, color);
                AppendTri(dst, baseCenter, -axis, b1, -axis, b0, -axis, color);
            }
        }

        private static void AppendGizmoCube(
            List<float> dst,
            NumVec3 center,
            NumVec3 ax,
            NumVec3 ay,
            NumVec3 az,
            float half,
            NumVec3 color)
        {
            var hx = ax * half;
            var hy = ay * half;
            var hz = az * half;

            void Face(NumVec3 n, NumVec3 a, NumVec3 b, NumVec3 c, NumVec3 d)
            {
                AppendTri(dst, a, n, b, n, c, n, color);
                AppendTri(dst, a, n, c, n, d, n, color);
            }

            var p000 = center - hx - hy - hz;
            var p100 = center + hx - hy - hz;
            var p110 = center + hx + hy - hz;
            var p010 = center - hx + hy - hz;
            var p001 = center - hx - hy + hz;
            var p101 = center + hx - hy + hz;
            var p111 = center + hx + hy + hz;
            var p011 = center - hx + hy + hz;

            Face(ax, p100, p110, p111, p101);
            Face(-ax, p001, p011, p010, p000);
            Face(ay, p010, p011, p111, p110);
            Face(-ay, p001, p000, p100, p101);
            Face(az, p001, p101, p111, p011);
            Face(-az, p100, p000, p010, p110);
        }

        private static void AppendTri(
            List<float> dst,
            NumVec3 p0, NumVec3 n0,
            NumVec3 p1, NumVec3 n1,
            NumVec3 p2, NumVec3 n2,
            NumVec3 color)
        {
            dst.Add(p0.X); dst.Add(p0.Y); dst.Add(p0.Z);
            dst.Add(n0.X); dst.Add(n0.Y); dst.Add(n0.Z);
            dst.Add(color.X); dst.Add(color.Y); dst.Add(color.Z);

            dst.Add(p1.X); dst.Add(p1.Y); dst.Add(p1.Z);
            dst.Add(n1.X); dst.Add(n1.Y); dst.Add(n1.Z);
            dst.Add(color.X); dst.Add(color.Y); dst.Add(color.Z);

            dst.Add(p2.X); dst.Add(p2.Y); dst.Add(p2.Z);
            dst.Add(n2.X); dst.Add(n2.Y); dst.Add(n2.Z);
            dst.Add(color.X); dst.Add(color.Y); dst.Add(color.Z);
        }
    }
}
