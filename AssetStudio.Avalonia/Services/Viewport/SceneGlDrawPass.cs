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

    // Per-program uniform state caches (program uniforms persist across frames in OpenGL).
    private bool _basicUniformsValid;
    private bool _basicSamplerInitialized;
    private Matrix4 _basicView;
    private Matrix4 _basicProj;
    private System.Numerics.Vector3 _basicCamPos;
    private int _basicHasTex = -1;
    private int _basicAlphaTest = -1;

    private bool _pbrUniformsValid;
    private bool _pbrSamplersInitialized;
    private Matrix4 _pbrView;
    private Matrix4 _pbrProj;
    private System.Numerics.Vector3 _pbrCamPos;
    private int _pbrDisplayMode = -1;
    private int _pbrMeshDebugMode = -1;
    private System.Numerics.Vector3 _pbrKeyLightDir;
    private System.Numerics.Vector3 _pbrKeyLightColor;
    private System.Numerics.Vector3 _pbrFillLightDir;
    private System.Numerics.Vector3 _pbrFillLightColor;
    private System.Numerics.Vector3 _pbrAmbientColor;
    private int _pbrHasTex = -1;
    private int _pbrAlphaTest = -1;
    private int _pbrHasNormal = -1;
    private int _pbrNormalScaleQ = -1;
    private int _pbrHasMask = -1;
    private int _pbrMaskKind = -1;
    private int _pbrHasEmission = -1;
    private int _pbrDoubleSided = -1;
    private int _pbrToon = -1;
    private int _pbrShadingMode = -1;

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
        ResetBasicUniformCache();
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
        ResetBasicUniformCache();
        ResetPbrUniformCache();
    }

    internal void ReleaseBasic()
    {
        if (pgmSceneInstancedID != 0) GL.DeleteProgram(pgmSceneInstancedID);
        pgmSceneInstancedID = 0;
        ResetBasicUniformCache();
    }

    internal void ReleasePbr()
    {
        if (pgmScenePbrInstancedID != 0) GL.DeleteProgram(pgmScenePbrInstancedID);
        pgmScenePbrInstancedID = 0;
        scenePbrShaderCompileAttempted = false;
        ResetPbrUniformCache();
    }

    private void ResetBasicUniformCache()
    {
        _basicUniformsValid = false;
        _basicSamplerInitialized = false;
        _basicHasTex = -1;
        _basicAlphaTest = -1;
    }

    private void ResetPbrUniformCache()
    {
        _pbrUniformsValid = false;
        _pbrSamplersInitialized = false;
        _pbrDisplayMode = -1;
        _pbrMeshDebugMode = -1;
        _pbrHasTex = -1;
        _pbrAlphaTest = -1;
        _pbrHasNormal = -1;
        _pbrNormalScaleQ = -1;
        _pbrHasMask = -1;
        _pbrMaskKind = -1;
        _pbrHasEmission = -1;
        _pbrDoubleSided = -1;
        _pbrToon = -1;
        _pbrShadingMode = -1;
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
            ResetPbrUniformCache();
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
        bool isGles, bool supportsBaseInstanceDraw, Func<Scene3DUniqueMesh, Mesh?>? resolveDebugMesh,
        Scene3DDiagnosticBufferMode diagnosticBufferMode = Scene3DDiagnosticBufferMode.None)
    {
        GL.UseProgram(activeProgram);

        Scene3DDisplayMode primaryDisplayMode = isUnifiedSingle && wireFrameMode == 1
            ? Scene3DDisplayMode.Wireframe
            : displayMode;
        if (usePbrShader)
        {
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(snapshot.SceneLights, useSceneLights, snapshot.Environment, activeCamPos);
            if (!_pbrUniformsValid || _pbrView != glView)
            {
                GL.UniformMatrix4(uniformViewMatrixScenePbr, false, ref glView);
                _pbrView = glView;
            }
            if (!_pbrUniformsValid || _pbrProj != glProj)
            {
                GL.UniformMatrix4(uniformProjMatrixScenePbr, false, ref glProj);
                _pbrProj = glProj;
            }
            if (uniformScenePbrCameraPos >= 0 && (!_pbrUniformsValid || _pbrCamPos != activeCamPos))
            {
                GL.Uniform3(uniformScenePbrCameraPos, activeCamPos.X, activeCamPos.Y, activeCamPos.Z);
                _pbrCamPos = activeCamPos;
            }
            if (!_pbrSamplersInitialized)
            {
                if (uniformScenePbrBaseMap >= 0) GL.Uniform1(uniformScenePbrBaseMap, 0);
                if (uniformScenePbrNormalMap >= 0) GL.Uniform1(uniformScenePbrNormalMap, 1);
                if (uniformScenePbrMaskMap >= 0) GL.Uniform1(uniformScenePbrMaskMap, 2);
                if (uniformScenePbrEmissionMap >= 0) GL.Uniform1(uniformScenePbrEmissionMap, 3);
                _pbrSamplersInitialized = true;
            }
            int desiredDisplayMode = !isUnifiedSingle
                && primaryDisplayMode == Scene3DDisplayMode.LitPbr
                && diagnosticBufferMode == Scene3DDiagnosticBufferMode.BaseColor
                    ? 5
                    : (int)primaryDisplayMode;
            if (uniformScenePbrDisplayMode >= 0 && desiredDisplayMode != _pbrDisplayMode)
            {
                GL.Uniform1(uniformScenePbrDisplayMode, desiredDisplayMode);
                _pbrDisplayMode = desiredDisplayMode;
            }
            int desiredDebugMode = isUnifiedSingle ? 0 : (int)debugMode;
            if (uniformScenePbrMeshDebugMode >= 0 && desiredDebugMode != _pbrMeshDebugMode)
            {
                GL.Uniform1(uniformScenePbrMeshDebugMode, desiredDebugMode);
                _pbrMeshDebugMode = desiredDebugMode;
            }
            if (!isUnifiedSingle && debugMode != Scene3DMeshDebugMode.None)
            {
                GL.VertexAttrib4(3, 0f, 0f, 0f, 0f);
            }
            if (uniformScenePbrKeyLightDir >= 0 && (!_pbrUniformsValid || _pbrKeyLightDir != lighting.KeyLightDirection))
            {
                GL.Uniform3(uniformScenePbrKeyLightDir, lighting.KeyLightDirection.X, lighting.KeyLightDirection.Y, lighting.KeyLightDirection.Z);
                _pbrKeyLightDir = lighting.KeyLightDirection;
            }
            if (uniformScenePbrKeyLightColor >= 0 && (!_pbrUniformsValid || _pbrKeyLightColor != lighting.KeyLightColor))
            {
                GL.Uniform3(uniformScenePbrKeyLightColor, lighting.KeyLightColor.X, lighting.KeyLightColor.Y, lighting.KeyLightColor.Z);
                _pbrKeyLightColor = lighting.KeyLightColor;
            }
            if (uniformScenePbrFillLightDir >= 0 && (!_pbrUniformsValid || _pbrFillLightDir != lighting.FillLightDirection))
            {
                GL.Uniform3(uniformScenePbrFillLightDir, lighting.FillLightDirection.X, lighting.FillLightDirection.Y, lighting.FillLightDirection.Z);
                _pbrFillLightDir = lighting.FillLightDirection;
            }
            if (uniformScenePbrFillLightColor >= 0 && (!_pbrUniformsValid || _pbrFillLightColor != lighting.FillLightColor))
            {
                GL.Uniform3(uniformScenePbrFillLightColor, lighting.FillLightColor.X, lighting.FillLightColor.Y, lighting.FillLightColor.Z);
                _pbrFillLightColor = lighting.FillLightColor;
            }
            if (uniformScenePbrAmbientColor >= 0 && (!_pbrUniformsValid || _pbrAmbientColor != lighting.AmbientColor))
            {
                GL.Uniform3(uniformScenePbrAmbientColor, lighting.AmbientColor.X, lighting.AmbientColor.Y, lighting.AmbientColor.Z);
                _pbrAmbientColor = lighting.AmbientColor;
            }
            _pbrUniformsValid = true;
        }
        else
        {
            if (!_basicUniformsValid || _basicView != glView)
            {
                GL.UniformMatrix4(uniformViewMatrixSceneInstanced, false, ref glView);
                _basicView = glView;
            }
            if (!_basicUniformsValid || _basicProj != glProj)
            {
                GL.UniformMatrix4(uniformProjMatrixSceneInstanced, false, ref glProj);
                _basicProj = glProj;
            }
            if (uniformSceneInstancedCameraPos >= 0 && (!_basicUniformsValid || _basicCamPos != activeCamPos))
            {
                GL.Uniform3(uniformSceneInstancedCameraPos, activeCamPos.X, activeCamPos.Y, activeCamPos.Z);
                _basicCamPos = activeCamPos;
            }
            if (!_basicSamplerInitialized)
            {
                if (uniformSceneInstancedMainTex >= 0) GL.Uniform1(uniformSceneInstancedMainTex, 0);
                _basicSamplerInitialized = true;
            }
            _basicUniformsValid = true;
        }

        // Context state (texture units/bindings, VAO, raster state) is shadowed per Draw call
        // so external passes never leave stale assumptions here or observe leaked state after Draw.
        int activeTexUnit = -1;
        int touchedTexUnitsMask = 0;
        int boundBaseTexId = -1;
        int boundNormalTexId = -1;
        int boundMaskTexId = -1;
        int boundEmissionTexId = -1;
        int boundVao = -1;
        bool vaoDirty = false;
        int cullFaceEnabled = -1;
        int frontFaceCw = -1;
        bool cullFaceConfigured = false;
        int depthMaskEnabled = -1;
        int polyOffsetFillEnabled = -1;
        int polyOffsetLineEnabled = -1;
        float polyOffsetFactor = float.NaN;
        float polyOffsetUnits = float.NaN;
        int polyModeLine = -1;
        bool needsDebugAttrVbo = !isUnifiedSingle && debugMode is Scene3DMeshDebugMode.Tangents or Scene3DMeshDebugMode.BoneWeights;

        void SetActiveTextureAndBind2D(int unit, int texId)
        {
            if (activeTexUnit != unit)
            {
                GL.ActiveTexture(TextureUnit.Texture0 + unit);
                activeTexUnit = unit;
            }
            GL.BindTexture(TextureTarget.Texture2D, texId);
            if (texId != 0)
            {
                touchedTexUnitsMask |= 1 << unit;
            }
        }

        void RestoreExitState()
        {
            if (!isGles)
            {
                SetPolygonOffsetLine(false);
            }
            SetPolygonOffsetFill(false);
            if (!isGles)
            {
                SetPolygonModeLine(false);
            }
            SetDepthMask(true);
            SetFrontFaceCw(false);
            SetCullFace(false);
            if (touchedTexUnitsMask != 0)
            {
                for (int unit = 3; unit >= 0; unit--)
                {
                    if (((touchedTexUnitsMask >> unit) & 1) != 0)
                    {
                        SetActiveTextureAndBind2D(unit, 0);
                    }
                }
            }
            if (activeTexUnit != 0 && activeTexUnit != -1)
            {
                GL.ActiveTexture(TextureUnit.Texture0);
                activeTexUnit = 0;
            }
            if (vaoDirty)
            {
                GL.BindVertexArray(0);
                vaoDirty = false;
                boundVao = -1;
            }
        }

        void SetDepthMask(bool enabled)
        {
            int state = enabled ? 1 : 0;
            if (depthMaskEnabled != state)
            {
                GL.DepthMask(enabled);
                depthMaskEnabled = state;
            }
        }

        void SetFrontFaceCw(bool clockwise)
        {
            int state = clockwise ? 1 : 0;
            if (frontFaceCw != state)
            {
                GL.FrontFace(clockwise ? FrontFaceDirection.Cw : FrontFaceDirection.Ccw);
                frontFaceCw = state;
            }
        }

        void SetCullFace(bool enabled)
        {
            int state = enabled ? 1 : 0;
            if (cullFaceEnabled != state)
            {
                if (enabled)
                {
                    GL.Enable(EnableCap.CullFace);
                    if (!cullFaceConfigured)
                    {
                        GL.CullFace(CullFaceMode.Back);
                        SetFrontFaceCw(false);
                        cullFaceConfigured = true;
                    }
                }
                else
                {
                    GL.Disable(EnableCap.CullFace);
                }
                cullFaceEnabled = state;
            }
        }

        void SetPolygonOffsetFill(bool enabled)
        {
            int state = enabled ? 1 : 0;
            if (polyOffsetFillEnabled != state)
            {
                if (enabled) GL.Enable(EnableCap.PolygonOffsetFill);
                else GL.Disable(EnableCap.PolygonOffsetFill);
                polyOffsetFillEnabled = state;
            }
        }

        void SetPolygonOffsetLine(bool enabled)
        {
            int state = enabled ? 1 : 0;
            if (polyOffsetLineEnabled != state)
            {
                if (enabled) GL.Enable(EnableCap.PolygonOffsetLine);
                else GL.Disable(EnableCap.PolygonOffsetLine);
                polyOffsetLineEnabled = state;
            }
        }

        void SetPolygonOffset(float factor, float units)
        {
            if (polyOffsetFactor != factor || polyOffsetUnits != units)
            {
                GL.PolygonOffset(factor, units);
                polyOffsetFactor = factor;
                polyOffsetUnits = units;
            }
        }

        void SetPolygonModeLine(bool lineMode)
        {
            int state = lineMode ? 1 : 0;
            if (polyModeLine != state)
            {
                GL.PolygonMode(MaterialFace.FrontAndBack, lineMode ? PolygonMode.Line : PolygonMode.Fill);
                polyModeLine = state;
            }
        }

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

            if (usePbrShader)
            {
                if (hasTex != _pbrHasTex)
                {
                    GL.Uniform1(uniformScenePbrHasTexture, hasTex);
                    _pbrHasTex = hasTex;
                }
                if (alphaTest != _pbrAlphaTest)
                {
                    GL.Uniform1(uniformScenePbrAlphaTest, alphaTest);
                    _pbrAlphaTest = alphaTest;
                }
            }
            else
            {
                if (hasTex != _basicHasTex)
                {
                    GL.Uniform1(uniformSceneInstancedHasTexture, hasTex);
                    _basicHasTex = hasTex;
                }
                if (alphaTest != _basicAlphaTest)
                {
                    GL.Uniform1(uniformSceneInstancedAlphaTest, alphaTest);
                    _basicAlphaTest = alphaTest;
                }
            }
            if (baseTexId != 0 && baseTexId != boundBaseTexId)
            {
                SetActiveTextureAndBind2D(0, baseTexId);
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
            if (hasNormal != _pbrHasNormal)
            {
                if (uniformScenePbrHasNormalMap >= 0) GL.Uniform1(uniformScenePbrHasNormalMap, hasNormal == 1 ? 1.0f : 0.0f);
                _pbrHasNormal = hasNormal;
            }
            if (hasNormal == 1)
            {
                if (key.NormalScaleQuantized != _pbrNormalScaleQ)
                {
                    if (uniformScenePbrNormalScale >= 0) GL.Uniform1(uniformScenePbrNormalScale, key.NormalScaleQuantized * 0.01f);
                    _pbrNormalScaleQ = key.NormalScaleQuantized;
                }
                if (normalTexId != boundNormalTexId)
                {
                    SetActiveTextureAndBind2D(1, normalTexId);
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
            if (hasMask != _pbrHasMask)
            {
                if (uniformScenePbrHasMaskMap >= 0) GL.Uniform1(uniformScenePbrHasMaskMap, hasMask == 1 ? 1.0f : 0.0f);
                _pbrHasMask = hasMask;
            }
            if (hasMask == 1)
            {
                if (key.MaskPackingKind != _pbrMaskKind)
                {
                    if (uniformScenePbrMaskPackingKind >= 0) GL.Uniform1(uniformScenePbrMaskPackingKind, key.MaskPackingKind);
                    _pbrMaskKind = key.MaskPackingKind;
                }
                if (maskTexId != boundMaskTexId)
                {
                    SetActiveTextureAndBind2D(2, maskTexId);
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
            if (hasEmission != _pbrHasEmission)
            {
                if (uniformScenePbrHasEmissionMap >= 0) GL.Uniform1(uniformScenePbrHasEmissionMap, hasEmission == 1 ? 1.0f : 0.0f);
                _pbrHasEmission = hasEmission;
            }
            if (hasEmission == 1 && emissionTexId != boundEmissionTexId)
            {
                SetActiveTextureAndBind2D(3, emissionTexId);
                boundEmissionTexId = emissionTexId;
            }

            int isDs = key.IsDoubleSided ? 1 : 0;
            if (isDs != _pbrDoubleSided)
            {
                if (uniformScenePbrIsDoubleSided >= 0) GL.Uniform1(uniformScenePbrIsDoubleSided, isDs == 1 ? 1.0f : 0.0f);
                _pbrDoubleSided = isDs;
            }

            int isToon = key.IsToon ? 1 : 0;
            if (isToon != _pbrToon)
            {
                if (uniformScenePbrIsToon >= 0) GL.Uniform1(uniformScenePbrIsToon, isToon == 1 ? 1.0f : 0.0f);
                _pbrToon = isToon;
            }

            if (key.ShadingMode != _pbrShadingMode)
            {
                if (uniformScenePbrShadingMode >= 0) GL.Uniform1(uniformScenePbrShadingMode, key.ShadingMode);
                _pbrShadingMode = key.ShadingMode;
            }
        }

        void IssueSpanDraw(in SceneDrawSpan span, bool drawLines)
        {
            BindBatchMaterialState(span.Key);
            var meshGpu = gpuMeshes[span.Key.MeshIndex];
            if (needsDebugAttrVbo && EnsureMeshDebugAttributeVboForMesh(snapshot, span.Key.MeshIndex, meshGpu, debugMode, resolveDebugMesh))
            {
                boundVao = -1;
                vaoDirty = false;
            }

            if (supportsBaseInstanceDraw && !drawLines && meshGpu.Vao != 0 && meshGpu.Vao == boundVao)
            {
                GL.DrawElementsInstancedBaseInstance(
                    PrimitiveType.Triangles,
                    meshGpu.IndexCount,
                    DrawElementsType.UnsignedInt,
                    IntPtr.Zero,
                    span.Count,
                    span.BaseInstance);
                return;
            }

            meshes.Draw(meshGpu, span.BaseInstance, span.Count, drawLines, supportsBaseInstanceDraw);
            boundVao = meshGpu.Vao;
            vaoDirty = meshGpu.Vao != 0;
        }

        void DrawAllSceneSpans(bool drawLines = false, bool pushSolidDepthForWireOverlay = false)
        {
            SetDepthMask(true);
            if (pushSolidDepthForWireOverlay)
            {
                SetPolygonOffsetFill(true);
                SetPolygonOffset(1.0f, 1.0f);
            }

            if (plan.Cullable.Count > 0)
            {
                SetCullFace(!drawLines);
                SetFrontFaceCw(false);
                for (int i = 0; i < plan.Cullable.Count; i++)
                {
                    IssueSpanDraw(plan.Cullable[i], drawLines);
                }
            }

            if (plan.MirroredCullable.Count > 0)
            {
                SetCullFace(!drawLines);
                SetFrontFaceCw(!drawLines);
                for (int i = 0; i < plan.MirroredCullable.Count; i++)
                {
                    IssueSpanDraw(plan.MirroredCullable[i], drawLines);
                }
                SetFrontFaceCw(false);
            }

            SetCullFace(false);
            if (plan.DoubleSided.Count > 0)
            {
                for (int i = 0; i < plan.DoubleSided.Count; i++)
                {
                    IssueSpanDraw(plan.DoubleSided[i], drawLines);
                }
            }

            if (pushSolidDepthForWireOverlay)
            {
                SetPolygonOffsetFill(false);
            }

            if (plan.Overlays.Count > 0)
            {
                SetDepthMask(false);
                if (!drawLines)
                {
                    SetPolygonOffsetFill(true);
                    float offset = pushSolidDepthForWireOverlay ? 0.5f : -1.5f;
                    SetPolygonOffset(offset, offset);
                }
                for (int i = 0; i < plan.Overlays.Count; i++)
                {
                    IssueSpanDraw(plan.Overlays[i], drawLines);
                }
                if (!drawLines)
                {
                    SetPolygonOffsetFill(false);
                }
                SetDepthMask(true);
            }
        }

        bool isWireframeOnly = primaryDisplayMode == Scene3DDisplayMode.Wireframe;
        bool isOverlayWireframe = isUnifiedSingle && wireFrameMode == 2 && !isWireframeOnly;

        if (!isGles)
        {
            if (isWireframeOnly)
            {
                SetPolygonModeLine(true);
            }

            try
            {
                DrawAllSceneSpans(drawLines: false, pushSolidDepthForWireOverlay: isOverlayWireframe);

                if (isOverlayWireframe)
                {
                    if (usePbrShader && uniformScenePbrDisplayMode >= 0 && _pbrDisplayMode != (int)Scene3DDisplayMode.Wireframe)
                    {
                        GL.Uniform1(uniformScenePbrDisplayMode, (int)Scene3DDisplayMode.Wireframe);
                        _pbrDisplayMode = (int)Scene3DDisplayMode.Wireframe;
                    }
                    SetPolygonOffsetLine(true);
                    SetPolygonOffset(-1.0f, -1.0f);
                    SetPolygonModeLine(true);
                    DrawAllSceneSpans(drawLines: false);
                }
            }
            finally
            {
                RestoreExitState();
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
                    if (usePbrShader && uniformScenePbrDisplayMode >= 0 && _pbrDisplayMode != (int)Scene3DDisplayMode.Wireframe)
                    {
                        GL.Uniform1(uniformScenePbrDisplayMode, (int)Scene3DDisplayMode.Wireframe);
                        _pbrDisplayMode = (int)Scene3DDisplayMode.Wireframe;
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
                RestoreExitState();
            }
        }
    }

    private static bool EnsureMeshDebugAttributeVboForMesh(
        Scene3DPreviewSnapshot snapshot,
        int meshIndex,
        SceneUniqueGpuMesh gpuMesh,
        Scene3DMeshDebugMode mode, Func<Scene3DUniqueMesh, Mesh?>? resolveDebugMesh)
    {
        if (gpuMesh.DebugAttrPopulated && gpuMesh.DebugAttrMode == mode)
        {
            return false;
        }

        bool touchedVao = false;

        // Release any prior debug attribute VBO if switching modes
        if (gpuMesh.DebugAttrVbo != 0)
        {
            GL.BindVertexArray(gpuMesh.Vao);
            GL.DisableVertexAttribArray(3);
            GL.DeleteBuffer(gpuMesh.DebugAttrVbo);
            gpuMesh.DebugAttrVbo = 0;
            touchedVao = true;
        }

        gpuMesh.DebugAttrMode = mode;
        gpuMesh.DebugAttrPopulated = true;

        if ((uint)meshIndex >= (uint)snapshot.UniqueMeshes.Count)
        {
            return touchedVao;
        }

        var unique = snapshot.UniqueMeshes[meshIndex];
        var srcMesh = unique.SourceMesh ?? resolveDebugMesh?.Invoke(unique);
        if (srcMesh == null)
        {
            return touchedVao;
        }

        using var debugBuf = mode == Scene3DMeshDebugMode.Tangents
            ? Scene3DMeshDebugAttributeBuffer.TryBuildTangentsFromUnityMesh(srcMesh, unique.FirstSubMesh, unique.SubMeshCount, gpuMesh.VertexCount)
            : Scene3DMeshDebugAttributeBuffer.TryBuildBoneWeightsFromUnityMesh(srcMesh, unique.FirstSubMesh, unique.SubMeshCount, gpuMesh.VertexCount);
        if (debugBuf == null || !debugBuf.IsValid || debugBuf.VertexCount != gpuMesh.VertexCount)
        {
            return touchedVao;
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
            return true;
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
