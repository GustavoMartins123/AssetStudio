#nullable enable
using System;
using AssetStudio.Avalonia.ViewModels;
using OpenTK.Graphics.OpenGL;
using Matrix4 = OpenTK.Mathematics.Matrix4;
using static AssetStudio.Avalonia.Services.Viewport.SceneGlShaders;
using static AssetStudio.Avalonia.Services.Viewport.SceneDrawPlanner;

namespace AssetStudio.Avalonia.Services.Viewport;

internal readonly record struct SceneLiveTextureBindings(int Base, int Normal, int Mask, int Emission, bool HasAlpha);

/// <summary>OpenGL inspection pass. Programs and locations belong to the current context.
/// Mesh, instance and texture storage are borrowed from their stores for this draw only.</summary>
internal sealed class SceneGlDrawPass
{
    private int pgmSceneInstancedID;
    private int uniformViewMatrixSceneInstanced;
    private int uniformProjMatrixSceneInstanced;
    private int uniformSceneInstancedMainTex;
    private int uniformSceneInstancedHasTexture;
    private int uniformSceneInstancedAlphaTest;
    private int uniformSceneInstancedCameraPos;
    private int pgmScenePbrInstancedID;
    private bool scenePbrShaderCompileAttempted;
    private int uniformViewMatrixScenePbr;
    private int uniformProjMatrixScenePbr;
    private int uniformScenePbrCameraPos;
    private int uniformScenePbrBaseMap;
    private int uniformScenePbrNormalMap;
    private int uniformScenePbrMaskMap;
    private int uniformScenePbrEmissionMap;
    private int uniformScenePbrHasTexture;
    private int uniformScenePbrAlphaTest;
    private int uniformScenePbrHasNormalMap;
    private int uniformScenePbrNormalScale;
    private int uniformScenePbrHasMaskMap;
    private int uniformScenePbrMaskPackingKind;
    private int uniformScenePbrHasEmissionMap;
    private int uniformScenePbrIsDoubleSided;
    private int uniformScenePbrIsToon;
    private int uniformScenePbrDisplayMode;
    private int uniformScenePbrMeshDebugMode = -1;
    private int uniformScenePbrShadingMode;
    private int uniformScenePbrKeyLightDir;
    private int uniformScenePbrKeyLightColor;
    private int uniformScenePbrFillLightDir;
    private int uniformScenePbrFillLightColor;
    private int uniformScenePbrAmbientColor;

    internal bool PbrAttempted => scenePbrShaderCompileAttempted;
    internal int PbrProgram => pgmScenePbrInstancedID;
    internal int BasicProgram => pgmSceneInstancedID;

    internal void InitializeBasic(int program)
    {
        if (pgmSceneInstancedID != 0 && pgmSceneInstancedID != program)
        {
            GL.DeleteProgram(pgmSceneInstancedID);
        }
        pgmSceneInstancedID = program;
        uniformViewMatrixSceneInstanced = GL.GetUniformLocation(pgmSceneInstancedID, "viewMatrix");
        uniformProjMatrixSceneInstanced = GL.GetUniformLocation(pgmSceneInstancedID, "projMatrix");
        uniformSceneInstancedMainTex = GL.GetUniformLocation(pgmSceneInstancedID, "uMainTex");
        uniformSceneInstancedHasTexture = GL.GetUniformLocation(pgmSceneInstancedID, "uHasTexture");
        uniformSceneInstancedAlphaTest = GL.GetUniformLocation(pgmSceneInstancedID, "uAlphaTest");
        uniformSceneInstancedCameraPos = GL.GetUniformLocation(pgmSceneInstancedID, "uCameraPos");
    }

    internal void ResetForContextLoss()
    {
        pgmSceneInstancedID = 0;
        pgmScenePbrInstancedID = 0;
        scenePbrShaderCompileAttempted = false;
    }

    internal void ReleaseBasic()
    {
        if (pgmSceneInstancedID != 0) GL.DeleteProgram(pgmSceneInstancedID);
        pgmSceneInstancedID = 0;
    }

    internal void ReleasePbr()
    {
        if (pgmScenePbrInstancedID != 0) GL.DeleteProgram(pgmScenePbrInstancedID);
        pgmScenePbrInstancedID = 0;
        scenePbrShaderCompileAttempted = false;
    }

    internal void EnsurePbr(bool isGles)
    {
        if (pgmScenePbrInstancedID != 0 || scenePbrShaderCompileAttempted)
        {
            return;
        }

        scenePbrShaderCompileAttempted = true;
        try
        {
            string glslVersion = isGles ? "#version 300 es" : "#version 330 core";
            string precision = isGles ? "precision mediump float;" : "";
            pgmScenePbrInstancedID = SceneGlProgramFactory.CreateShaderProgram(
                glslVersion,
                precision,
                vsScenePbrInstancedSource,
                fsScenePbrInstancedSource,
                nameof(pgmScenePbrInstancedID));
            uniformViewMatrixScenePbr = GL.GetUniformLocation(pgmScenePbrInstancedID, "viewMatrix");
            uniformProjMatrixScenePbr = GL.GetUniformLocation(pgmScenePbrInstancedID, "projMatrix");
            uniformScenePbrCameraPos = GL.GetUniformLocation(pgmScenePbrInstancedID, "uCameraPos");
            uniformScenePbrBaseMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uBaseMap");
            uniformScenePbrNormalMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uNormalMap");
            uniformScenePbrMaskMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uMaskMap");
            uniformScenePbrEmissionMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uEmissionMap");
            uniformScenePbrHasTexture = GL.GetUniformLocation(pgmScenePbrInstancedID, "uHasTexture");
            uniformScenePbrAlphaTest = GL.GetUniformLocation(pgmScenePbrInstancedID, "uAlphaTest");
            uniformScenePbrHasNormalMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uHasNormalMap");
            uniformScenePbrNormalScale = GL.GetUniformLocation(pgmScenePbrInstancedID, "uNormalScale");
            uniformScenePbrHasMaskMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uHasMaskMap");
            uniformScenePbrMaskPackingKind = GL.GetUniformLocation(pgmScenePbrInstancedID, "uMaskPackingKind");
            uniformScenePbrHasEmissionMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uHasEmissionMap");
            uniformScenePbrIsDoubleSided = GL.GetUniformLocation(pgmScenePbrInstancedID, "uIsDoubleSided");
            uniformScenePbrIsToon = GL.GetUniformLocation(pgmScenePbrInstancedID, "uIsToon");
            uniformScenePbrDisplayMode = GL.GetUniformLocation(pgmScenePbrInstancedID, "uDisplayMode");
            uniformScenePbrMeshDebugMode = GL.GetUniformLocation(pgmScenePbrInstancedID, "uMeshDebugMode");
            uniformScenePbrShadingMode = GL.GetUniformLocation(pgmScenePbrInstancedID, "uShadingMode");
            uniformScenePbrKeyLightDir = GL.GetUniformLocation(pgmScenePbrInstancedID, "uKeyLightDir");
            uniformScenePbrKeyLightColor = GL.GetUniformLocation(pgmScenePbrInstancedID, "uKeyLightColor");
            uniformScenePbrFillLightDir = GL.GetUniformLocation(pgmScenePbrInstancedID, "uFillLightDir");
            uniformScenePbrFillLightColor = GL.GetUniformLocation(pgmScenePbrInstancedID, "uFillLightColor");
            uniformScenePbrAmbientColor = GL.GetUniformLocation(pgmScenePbrInstancedID, "uAmbientColor");
        }
        catch
        {
            if (pgmScenePbrInstancedID != 0) GL.DeleteProgram(pgmScenePbrInstancedID);
            pgmScenePbrInstancedID = 0;
        }
    }

    internal void Draw(Scene3DPreviewSnapshot snapshot, SceneDrawPlanner plan, SceneGlMeshStore meshes,
        SceneUniqueGpuMesh[] gpuMeshes, int[]? gpuTextures, bool[]? gpuTexAlpha,
        SessionMaterialSlot[] sessionSlots, SceneLiveTextureBindings live,
        ref Matrix4 glView, ref Matrix4 glProj, System.Numerics.Vector3 activeCamPos,
        int activeProgram, bool usePbrShader, bool enableSceneTextures, bool isUnifiedSingle,
        int wireFrameMode, Scene3DDisplayMode displayMode, Scene3DMeshDebugMode debugMode, bool useSceneLights,
        bool isGles, bool supportsBaseInstanceDraw, Func<Scene3DUniqueMesh, Mesh?>? resolveDebugMesh)
    {
        GL.UseProgram(activeProgram);

        Scene3DDisplayMode primaryDisplayMode = isUnifiedSingle && wireFrameMode == 1
            ? Scene3DDisplayMode.Wireframe
            : displayMode;
        if (usePbrShader)
        {
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(snapshot.SceneLights, useSceneLights, snapshot.Environment, activeCamPos);
            GL.UniformMatrix4(uniformViewMatrixScenePbr, false, ref glView);
            GL.UniformMatrix4(uniformProjMatrixScenePbr, false, ref glProj);
            if (uniformScenePbrCameraPos >= 0)
            {
                GL.Uniform3(uniformScenePbrCameraPos, activeCamPos.X, activeCamPos.Y, activeCamPos.Z);
            }
            if (uniformScenePbrBaseMap >= 0) GL.Uniform1(uniformScenePbrBaseMap, 0);
            if (uniformScenePbrNormalMap >= 0) GL.Uniform1(uniformScenePbrNormalMap, 1);
            if (uniformScenePbrMaskMap >= 0) GL.Uniform1(uniformScenePbrMaskMap, 2);
            if (uniformScenePbrEmissionMap >= 0) GL.Uniform1(uniformScenePbrEmissionMap, 3);
            if (uniformScenePbrDisplayMode >= 0) GL.Uniform1(uniformScenePbrDisplayMode, (int)primaryDisplayMode);
            if (uniformScenePbrMeshDebugMode >= 0) GL.Uniform1(uniformScenePbrMeshDebugMode, isUnifiedSingle ? 0 : (int)debugMode);
            if (!isUnifiedSingle && debugMode != Scene3DMeshDebugMode.None)
            {
                GL.VertexAttrib4(3, 0f, 0f, 0f, 0f);
            }
            if (uniformScenePbrKeyLightDir >= 0) GL.Uniform3(uniformScenePbrKeyLightDir, lighting.KeyLightDirection.X, lighting.KeyLightDirection.Y, lighting.KeyLightDirection.Z);
            if (uniformScenePbrKeyLightColor >= 0) GL.Uniform3(uniformScenePbrKeyLightColor, lighting.KeyLightColor.X, lighting.KeyLightColor.Y, lighting.KeyLightColor.Z);
            if (uniformScenePbrFillLightDir >= 0) GL.Uniform3(uniformScenePbrFillLightDir, lighting.FillLightDirection.X, lighting.FillLightDirection.Y, lighting.FillLightDirection.Z);
            if (uniformScenePbrFillLightColor >= 0) GL.Uniform3(uniformScenePbrFillLightColor, lighting.FillLightColor.X, lighting.FillLightColor.Y, lighting.FillLightColor.Z);
            if (uniformScenePbrAmbientColor >= 0) GL.Uniform3(uniformScenePbrAmbientColor, lighting.AmbientColor.X, lighting.AmbientColor.Y, lighting.AmbientColor.Z);
        }
        else
        {
            GL.UniformMatrix4(uniformViewMatrixSceneInstanced, false, ref glView);
            GL.UniformMatrix4(uniformProjMatrixSceneInstanced, false, ref glProj);
            if (uniformSceneInstancedCameraPos >= 0)
            {
                GL.Uniform3(uniformSceneInstancedCameraPos, activeCamPos.X, activeCamPos.Y, activeCamPos.Z);
            }
            GL.Uniform1(uniformSceneInstancedMainTex, 0);
        }

        int boundBaseTexId = -1;
        int boundNormalTexId = -1;
        int boundMaskTexId = -1;
        int boundEmissionTexId = -1;
        int boundHasTex = -1;
        int boundAlphaTest = -1;
        int boundHasNormal = -1;
        int boundNormalScaleQ = -1;
        int boundHasMask = -1;
        int boundMaskKind = -1;
        int boundHasEmission = -1;
        int boundDoubleSided = -1;
        int boundToon = -1;
        int boundShadingMode = -1;

        void BindBatchMaterialState(in SceneBatchKey key)
        {
            int baseTexId = 0;
            int alphaTest = 0;
            if (enableSceneTextures)
            {
                if (key.TexIndex == LiveOverrideBaseTexSentinel)
                {
                    baseTexId = live.Base;
                    alphaTest = (baseTexId != 0 && live.HasAlpha) ? 1 : 0;
                }
                else if (TryDecodeSessionSentinel(key.TexIndex, out int baseSlotIndex, out _))
                {
                    var slot = (uint)baseSlotIndex < (uint)sessionSlots.Length ? sessionSlots[baseSlotIndex] : null;
                    baseTexId = slot?.BaseTexId ?? 0;
                    alphaTest = (baseTexId != 0 && slot!.BaseHasAlpha) ? 1 : 0;
                }
                else
                {
                    baseTexId = (key.TexIndex >= 0 && gpuTextures != null && key.TexIndex < gpuTextures.Length) ? gpuTextures[key.TexIndex] : 0;
                    alphaTest = (baseTexId != 0 && gpuTexAlpha != null && key.TexIndex < gpuTexAlpha.Length && gpuTexAlpha[key.TexIndex]) ? 1 : 0;
                }
            }
            int hasTex = baseTexId != 0 ? 1 : 0;

            if (hasTex != boundHasTex)
            {
                GL.Uniform1(usePbrShader ? uniformScenePbrHasTexture : uniformSceneInstancedHasTexture, hasTex);
                boundHasTex = hasTex;
            }
            if (alphaTest != boundAlphaTest)
            {
                GL.Uniform1(usePbrShader ? uniformScenePbrAlphaTest : uniformSceneInstancedAlphaTest, alphaTest);
                boundAlphaTest = alphaTest;
            }
            if (baseTexId != 0 && baseTexId != boundBaseTexId)
            {
                GL.ActiveTexture(TextureUnit.Texture0);
                GL.BindTexture(TextureTarget.Texture2D, baseTexId);
                boundBaseTexId = baseTexId;
            }

            if (!usePbrShader)
            {
                return;
            }

            int normalTexId = enableSceneTextures
                ? (key.NormalTexIndex == LiveOverrideNormalTexSentinel
                    ? live.Normal
                    : key.NormalTexIndex <= SessionOverrideSentinelBase
                    ? ResolveSessionSentinelTexId(sessionSlots, key.NormalTexIndex)
                    : ((key.NormalTexIndex >= 0 && gpuTextures != null && key.NormalTexIndex < gpuTextures.Length) ? gpuTextures[key.NormalTexIndex] : 0))
                : 0;
            int hasNormal = normalTexId != 0 ? 1 : 0;
            if (hasNormal != boundHasNormal)
            {
                if (uniformScenePbrHasNormalMap >= 0) GL.Uniform1(uniformScenePbrHasNormalMap, hasNormal == 1 ? 1.0f : 0.0f);
                boundHasNormal = hasNormal;
            }
            if (hasNormal == 1)
            {
                if (key.NormalScaleQuantized != boundNormalScaleQ)
                {
                    if (uniformScenePbrNormalScale >= 0) GL.Uniform1(uniformScenePbrNormalScale, key.NormalScaleQuantized * 0.01f);
                    boundNormalScaleQ = key.NormalScaleQuantized;
                }
                if (normalTexId != boundNormalTexId)
                {
                    GL.ActiveTexture(TextureUnit.Texture1);
                    GL.BindTexture(TextureTarget.Texture2D, normalTexId);
                    boundNormalTexId = normalTexId;
                }
            }

            int maskTexId = enableSceneTextures
                ? (key.MaskTexIndex == LiveOverrideMaskTexSentinel
                    ? live.Mask
                    : key.MaskTexIndex <= SessionOverrideSentinelBase
                    ? ResolveSessionSentinelTexId(sessionSlots, key.MaskTexIndex)
                    : ((key.MaskTexIndex >= 0 && gpuTextures != null && key.MaskTexIndex < gpuTextures.Length) ? gpuTextures[key.MaskTexIndex] : 0))
                : 0;
            int hasMask = maskTexId != 0 && key.MaskPackingKind > 0 ? 1 : 0;
            if (hasMask != boundHasMask)
            {
                if (uniformScenePbrHasMaskMap >= 0) GL.Uniform1(uniformScenePbrHasMaskMap, hasMask == 1 ? 1.0f : 0.0f);
                boundHasMask = hasMask;
            }
            if (hasMask == 1)
            {
                if (key.MaskPackingKind != boundMaskKind)
                {
                    if (uniformScenePbrMaskPackingKind >= 0) GL.Uniform1(uniformScenePbrMaskPackingKind, key.MaskPackingKind);
                    boundMaskKind = key.MaskPackingKind;
                }
                if (maskTexId != boundMaskTexId)
                {
                    GL.ActiveTexture(TextureUnit.Texture2);
                    GL.BindTexture(TextureTarget.Texture2D, maskTexId);
                    boundMaskTexId = maskTexId;
                }
            }

            int emissionTexId = enableSceneTextures
                ? (key.EmissionTexIndex == LiveOverrideEmissionTexSentinel
                    ? live.Emission
                    : key.EmissionTexIndex <= SessionOverrideSentinelBase
                    ? ResolveSessionSentinelTexId(sessionSlots, key.EmissionTexIndex)
                    : ((key.EmissionTexIndex >= 0 && gpuTextures != null && key.EmissionTexIndex < gpuTextures.Length) ? gpuTextures[key.EmissionTexIndex] : 0))
                : 0;
            int hasEmission = emissionTexId != 0 ? 1 : 0;
            if (hasEmission != boundHasEmission)
            {
                if (uniformScenePbrHasEmissionMap >= 0) GL.Uniform1(uniformScenePbrHasEmissionMap, hasEmission == 1 ? 1.0f : 0.0f);
                boundHasEmission = hasEmission;
            }
            if (hasEmission == 1 && emissionTexId != boundEmissionTexId)
            {
                GL.ActiveTexture(TextureUnit.Texture3);
                GL.BindTexture(TextureTarget.Texture2D, emissionTexId);
                boundEmissionTexId = emissionTexId;
            }

            int isDs = key.IsDoubleSided ? 1 : 0;
            if (isDs != boundDoubleSided)
            {
                if (uniformScenePbrIsDoubleSided >= 0) GL.Uniform1(uniformScenePbrIsDoubleSided, isDs == 1 ? 1.0f : 0.0f);
                boundDoubleSided = isDs;
            }

            int isToon = key.IsToon ? 1 : 0;
            if (isToon != boundToon)
            {
                if (uniformScenePbrIsToon >= 0) GL.Uniform1(uniformScenePbrIsToon, isToon == 1 ? 1.0f : 0.0f);
                boundToon = isToon;
            }

            if (key.ShadingMode != boundShadingMode)
            {
                if (uniformScenePbrShadingMode >= 0) GL.Uniform1(uniformScenePbrShadingMode, key.ShadingMode);
                boundShadingMode = key.ShadingMode;
            }
        }

        void DrawAllSceneSpans(bool drawLines = false, bool pushSolidDepthForWireOverlay = false)
        {
            // 1) Solid single-sided positive-determinant opaque pass (front-to-back + hardware backface culling)
            GL.DepthMask(true);
            if (pushSolidDepthForWireOverlay)
            {
                GL.Enable(EnableCap.PolygonOffsetFill);
                GL.PolygonOffset(1.0f, 1.0f);
            }

            if (plan.Cullable.Count > 0)
            {
                if (!drawLines)
                {
                    GL.Enable(EnableCap.CullFace);
                    GL.CullFace(CullFaceMode.Back);
                    GL.FrontFace(FrontFaceDirection.Ccw);
                }
                else
                {
                    GL.Disable(EnableCap.CullFace);
                }
                for (int i = 0; i < plan.Cullable.Count; i++)
                {
                    var span = plan.Cullable[i];
                    BindBatchMaterialState(span.Key);
                    var meshGpu = gpuMeshes[span.Key.MeshIndex];
                    if (!isUnifiedSingle && debugMode is Scene3DMeshDebugMode.Tangents or Scene3DMeshDebugMode.BoneWeights)
                    {
                        EnsureMeshDebugAttributeVboForMesh(snapshot, span.Key.MeshIndex, meshGpu, debugMode, resolveDebugMesh);
                    }
                    meshes.Draw(meshGpu, span.BaseInstance, span.Count, drawLines, supportsBaseInstanceDraw);
                }
            }

            // 2) Double-sided opaque / cutout / negative-determinant mirrored pass (CullFace disabled)
            GL.Disable(EnableCap.CullFace);
            if (plan.DoubleSided.Count > 0)
            {
                for (int i = 0; i < plan.DoubleSided.Count; i++)
                {
                    var span = plan.DoubleSided[i];
                    BindBatchMaterialState(span.Key);
                    var meshGpu = gpuMeshes[span.Key.MeshIndex];
                    if (!isUnifiedSingle && debugMode is Scene3DMeshDebugMode.Tangents or Scene3DMeshDebugMode.BoneWeights)
                    {
                        EnsureMeshDebugAttributeVboForMesh(snapshot, span.Key.MeshIndex, meshGpu, debugMode, resolveDebugMesh);
                    }
                    meshes.Draw(meshGpu, span.BaseInstance, span.Count, drawLines, supportsBaseInstanceDraw);
                }
            }

            if (pushSolidDepthForWireOverlay)
            {
                GL.Disable(EnableCap.PolygonOffsetFill);
            }

            // 3) Translucent colliders / inactive overlays pass
            if (plan.Overlays.Count > 0)
            {
                GL.DepthMask(false);
                if (!drawLines)
                {
                    GL.Enable(EnableCap.PolygonOffsetFill);
                    GL.PolygonOffset(pushSolidDepthForWireOverlay ? 0.5f : -1.5f, pushSolidDepthForWireOverlay ? 0.5f : -1.5f);
                }
                for (int i = 0; i < plan.Overlays.Count; i++)
                {
                    var span = plan.Overlays[i];
                    BindBatchMaterialState(span.Key);
                    var meshGpu = gpuMeshes[span.Key.MeshIndex];
                    if (!isUnifiedSingle && debugMode is Scene3DMeshDebugMode.Tangents or Scene3DMeshDebugMode.BoneWeights)
                    {
                        EnsureMeshDebugAttributeVboForMesh(snapshot, span.Key.MeshIndex, meshGpu, debugMode, resolveDebugMesh);
                    }
                    meshes.Draw(meshGpu, span.BaseInstance, span.Count, drawLines, supportsBaseInstanceDraw);
                }
                if (!drawLines)
                {
                    GL.Disable(EnableCap.PolygonOffsetFill);
                }
                GL.DepthMask(true);
            }
        }

        bool isWireframeOnly = primaryDisplayMode == Scene3DDisplayMode.Wireframe;
        bool isOverlayWireframe = isUnifiedSingle && wireFrameMode == 2 && !isWireframeOnly;

        if (!isGles)
        {
            if (isWireframeOnly)
            {
                GL.PolygonMode(MaterialFace.FrontAndBack, PolygonMode.Line);
            }

            try
            {
                DrawAllSceneSpans(drawLines: false, pushSolidDepthForWireOverlay: isOverlayWireframe);

                if (isOverlayWireframe)
                {
                    if (usePbrShader && uniformScenePbrDisplayMode >= 0)
                    {
                        GL.Uniform1(uniformScenePbrDisplayMode, (int)Scene3DDisplayMode.Wireframe);
                    }
                    GL.Enable(EnableCap.PolygonOffsetLine);
                    GL.PolygonOffset(-1.0f, -1.0f);
                    GL.PolygonMode(MaterialFace.FrontAndBack, PolygonMode.Line);
                    DrawAllSceneSpans(drawLines: false);
                }
            }
            finally
            {
                if (isOverlayWireframe)
                {
                    GL.Disable(EnableCap.PolygonOffsetLine);
                    GL.Disable(EnableCap.PolygonOffsetFill);
                }
                if (isWireframeOnly || isOverlayWireframe)
                {
                    GL.PolygonMode(MaterialFace.FrontAndBack, PolygonMode.Fill);
                }
            }
        }
        else
        {
            try
            {
                if (isWireframeOnly)
                {
                    DrawAllSceneSpans(drawLines: true);
                }
                else if (isOverlayWireframe)
                {
                    DrawAllSceneSpans(drawLines: false, pushSolidDepthForWireOverlay: true);
                    if (usePbrShader && uniformScenePbrDisplayMode >= 0)
                    {
                        GL.Uniform1(uniformScenePbrDisplayMode, (int)Scene3DDisplayMode.Wireframe);
                    }
                    DrawAllSceneSpans(drawLines: true);
                }
                else
                {
                    DrawAllSceneSpans(drawLines: false);
                }
            }
            finally
            {
                if (isOverlayWireframe)
                {
                    GL.Disable(EnableCap.PolygonOffsetFill);
                }
            }
        }    }

    private static void EnsureMeshDebugAttributeVboForMesh(
        Scene3DPreviewSnapshot snapshot,
        int meshIndex,
        SceneUniqueGpuMesh gpuMesh,
        Scene3DMeshDebugMode mode, Func<Scene3DUniqueMesh, Mesh?>? resolveDebugMesh)
    {
        if (gpuMesh.DebugAttrPopulated && gpuMesh.DebugAttrMode == mode)
        {
            return;
        }

        // Release any prior debug attribute VBO if switching modes
        if (gpuMesh.DebugAttrVbo != 0)
        {
            GL.BindVertexArray(gpuMesh.Vao);
            GL.DisableVertexAttribArray(3);
            GL.DeleteBuffer(gpuMesh.DebugAttrVbo);
            gpuMesh.DebugAttrVbo = 0;
        }

        gpuMesh.DebugAttrMode = mode;
        gpuMesh.DebugAttrPopulated = true;

        if ((uint)meshIndex >= (uint)snapshot.UniqueMeshes.Count)
        {
            return;
        }

        var unique = snapshot.UniqueMeshes[meshIndex];
        var srcMesh = unique.SourceMesh ?? resolveDebugMesh?.Invoke(unique);
        if (srcMesh == null)
        {
            return;
        }

        using var debugBuf = mode == Scene3DMeshDebugMode.Tangents
            ? Scene3DMeshDebugAttributeBuffer.TryBuildTangentsFromUnityMesh(srcMesh, unique.FirstSubMesh, unique.SubMeshCount, gpuMesh.VertexCount)
            : Scene3DMeshDebugAttributeBuffer.TryBuildBoneWeightsFromUnityMesh(srcMesh, unique.FirstSubMesh, unique.SubMeshCount, gpuMesh.VertexCount);
        if (debugBuf == null || !debugBuf.IsValid || debugBuf.VertexCount != gpuMesh.VertexCount)
        {
            return;
        }

        int attrVbo = 0;
        try
        {
            attrVbo = GL.GenBuffer();
            GL.BindVertexArray(gpuMesh.Vao);
            GL.BindBuffer(BufferTarget.ArrayBuffer, attrVbo);
            var vals = debugBuf.Values;
            unsafe
            {
                fixed (float* ptr = vals)
                {
                    GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(vals.Length * sizeof(float)), (IntPtr)ptr, BufferUsageHint.StaticDraw);
                }
            }
            GL.EnableVertexAttribArray(3);
            GL.VertexAttribPointer(3, 4, VertexAttribPointerType.Float, false, 4 * sizeof(float), 0);
            GL.VertexAttribDivisor(3, 0);
            gpuMesh.DebugAttrVbo = attrVbo;
            attrVbo = 0;
        }
        finally
        {
            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
            GL.BindVertexArray(0);
            if (attrVbo != 0)
            {
                GL.DeleteBuffer(attrVbo);
            }
        }
    }
}
