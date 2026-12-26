#nullable enable
using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.ViewModels;
using OpenTK.Graphics.OpenGL;
using Matrix4 = OpenTK.Mathematics.Matrix4;
using static AssetStudio.Avalonia.Services.Viewport.SceneGlShaders;
using static AssetStudio.Avalonia.Services.Viewport.SceneDrawPlanner;

namespace AssetStudio.Avalonia.Services.Viewport;

internal readonly record struct SceneLiveTextureBindings(int Base, int Normal, int Mask, int Emission, bool HasAlpha)
{
    public int DetailAlbedo { get; init; }
    public int DetailNormal { get; init; }
    public int Height { get; init; }
}

/// <summary>OpenGL inspection pass. Programs and locations belong to the current context.
/// Mesh, instance and texture storage are borrowed from their stores for this draw only.</summary>
internal sealed class SceneGlDrawPass
{
    private const int LocationTangent = 12;
    private const int LocationTexCoord1 = 13;

    private sealed class ExtraMeshAttributes
    {
        public int MeshIndex = -1;
        public int Vao;
        public int VertexCount;
        public int TangentVbo;
        public bool TangentAttempted;
        public int Uv1Vbo;
        public bool Uv1Attempted;
    }

    private readonly Dictionary<SceneUniqueGpuMesh, ExtraMeshAttributes> _extraMeshAttrs = new();
    private readonly List<SceneUniqueGpuMesh> _evictExtraMeshKeys = new();
    private readonly int[] _boundSamplerIds = new int[7];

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
    private int uniformScenePbrHasUv1 = -1;
    private int uniformScenePbrBaseMap;
    private int uniformScenePbrNormalMap;
    private int uniformScenePbrMaskMap;
    private int uniformScenePbrEmissionMap;
    private int uniformScenePbrDetailAlbedoMap = -1;
    private int uniformScenePbrDetailNormalMap = -1;
    private int uniformScenePbrHeightMap = -1;
    private int uniformScenePbrHasTexture;
    private int uniformScenePbrAlphaTest;
    private int uniformScenePbrBaseIsSrgbTex = -1;
    private int uniformScenePbrMaskIsSrgbTex = -1;
    private int uniformScenePbrEmissionIsSrgbTex = -1;
    private int uniformScenePbrDetailAlbedoIsSrgbTex = -1;
    private int uniformScenePbrHasNormalMap;
    private int uniformScenePbrNormalScale;
    private int uniformScenePbrNormalEncoding = -1;
    private int uniformScenePbrNormalFlipGreen = -1;
    private int uniformScenePbrHasMaskMap;
    private int uniformScenePbrMaskPackingKind;
    private int uniformScenePbrHasEmissionMap;
    private int uniformScenePbrHasDetailAlbedoMap = -1;
    private int uniformScenePbrDetailAlbedoScale = -1;
    private int uniformScenePbrHasDetailNormalMap = -1;
    private int uniformScenePbrDetailNormalScale = -1;
    private int uniformScenePbrDetailNormalEncoding = -1;
    private int uniformScenePbrDetailNormalFlipGreen = -1;
    private int uniformScenePbrHasHeightMap = -1;
    private int uniformScenePbrHeightScale = -1;
    private int uniformScenePbrParallaxScale = -1;
    private int uniformScenePbrNormalUvScaleOffset = -1;
    private int uniformScenePbrMaskUvScaleOffset = -1;
    private int uniformScenePbrEmissionUvScaleOffset = -1;
    private int uniformScenePbrDetailUvScaleOffset = -1;
    private int uniformScenePbrHeightUvScaleOffset = -1;
    private int uniformScenePbrBaseUsesUv1 = -1;
    private int uniformScenePbrDetailUsesUv1 = -1;
    private int uniformScenePbrSmoothnessFromAlbedoAlpha = -1;
    private int uniformScenePbrOcclusionStrength = -1;
    private int uniformScenePbrMetallicRemap = -1;
    private int uniformScenePbrAoRemap = -1;
    private int uniformScenePbrSmoothnessRemap = -1;
    private int uniformScenePbrIsSpecularWorkflow = -1;
    private int uniformScenePbrSpecularColorLinear = -1;
    private int uniformScenePbrClearCoat = -1;
    private int uniformScenePbrClearCoatRoughness = -1;
    private int uniformScenePbrAnisotropy = -1;
    private int uniformScenePbrTransmission = -1;
    private int uniformScenePbrIor = -1;
    private int uniformScenePbrSubsurfaceMask = -1;
    private int uniformScenePbrSubsurfaceColorLinear = -1;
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
    private int _pbrHasUv1 = -1;
    private int _pbrDisplayMode = -1;
    private int _pbrMeshDebugMode = -1;
    private System.Numerics.Vector3 _pbrKeyLightDir;
    private System.Numerics.Vector3 _pbrKeyLightColor;
    private System.Numerics.Vector3 _pbrFillLightDir;
    private System.Numerics.Vector3 _pbrFillLightColor;
    private System.Numerics.Vector3 _pbrAmbientColor;
    private int _pbrHasTex = -1;
    private int _pbrAlphaTest = -1;
    private int _pbrBaseIsSrgb = -1;
    private int _pbrMaskIsSrgb = -1;
    private int _pbrEmissionIsSrgb = -1;
    private int _pbrDetailAlbedoIsSrgb = -1;
    private int _pbrHasNormal = -1;
    private int _pbrNormalScaleQ = -1;
    private int _pbrNormalEncoding = -1;
    private int _pbrNormalFlipGreen = -1;
    private int _pbrHasMask = -1;
    private int _pbrMaskKind = -1;
    private int _pbrHasEmission = -1;
    private int _pbrHasDetailAlbedo = -1;
    private int _pbrHasDetailNormal = -1;
    private int _pbrDetailNormalEncoding = -1;
    private int _pbrDetailNormalFlipGreen = -1;
    private int _pbrHasHeight = -1;
    private int _pbrBaseUsesUv1 = -1;
    private int _pbrDetailUsesUv1 = -1;
    private int _pbrSmoothnessFromAlbedoAlpha = -1;
    private int _pbrIsSpecularWorkflow = -1;
    private int _pbrDoubleSided = -1;
    private int _pbrToon = -1;
    private int _pbrShadingMode = -1;
    private bool _pbrExtValid;
    private SceneMaterialBatchParams _pbrExt;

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
        _extraMeshAttrs.Clear();
        ResetBasicUniformCache();
        ResetPbrUniformCache();
    }

    internal void ReleaseBasic()
    {
        if (pgmSceneInstancedID != 0) GL.DeleteProgram(pgmSceneInstancedID);
        pgmSceneInstancedID = 0;
        ResetBasicUniformCache();
    }

    internal void EvictExtraMeshBuffers(int meshIndex)
    {
        if (meshIndex < 0 || _extraMeshAttrs.Count == 0)
        {
            return;
        }

        _evictExtraMeshKeys.Clear();
        foreach (var kvp in _extraMeshAttrs)
        {
            if (kvp.Value.MeshIndex == meshIndex)
            {
                _evictExtraMeshKeys.Add(kvp.Key);
            }
        }

        for (int i = 0; i < _evictExtraMeshKeys.Count; i++)
        {
            var key = _evictExtraMeshKeys[i];
            if (_extraMeshAttrs.TryGetValue(key, out var entry))
            {
                if (entry.TangentVbo != 0)
                {
                    try { GL.DeleteBuffer(entry.TangentVbo); } catch { }
                    entry.TangentVbo = 0;
                }
                if (entry.Uv1Vbo != 0)
                {
                    try { GL.DeleteBuffer(entry.Uv1Vbo); } catch { }
                    entry.Uv1Vbo = 0;
                }
                _extraMeshAttrs.Remove(key);
            }
        }
        _evictExtraMeshKeys.Clear();
    }

    internal void ReleaseExtraMeshBuffers()
    {
        if (_extraMeshAttrs.Count == 0)
        {
            return;
        }

        foreach (var entry in _extraMeshAttrs.Values)
        {
            if (entry.TangentVbo != 0)
            {
                try { GL.DeleteBuffer(entry.TangentVbo); } catch { }
                entry.TangentVbo = 0;
            }
            if (entry.Uv1Vbo != 0)
            {
                try { GL.DeleteBuffer(entry.Uv1Vbo); } catch { }
                entry.Uv1Vbo = 0;
            }
        }
        _extraMeshAttrs.Clear();
    }

    internal void ReleasePbr()
    {
        ReleaseExtraMeshBuffers();
        if (pgmScenePbrInstancedID != 0) GL.DeleteProgram(pgmScenePbrInstancedID);
        pgmScenePbrInstancedID = 0;
        scenePbrShaderCompileAttempted = false;
        ResetPbrUniformCache();
    }

    internal void AttachMeshUv1(SceneUniqueGpuMesh? gpuMesh, float[]? uv1, int meshIndex = -1)
    {
        if (gpuMesh == null || gpuMesh.Vao == 0 || gpuMesh.VertexCount <= 0 || uv1 == null || uv1.Length < gpuMesh.VertexCount * 2)
        {
            return;
        }

        var entry = GetOrCreateExtraAttrs(gpuMesh, meshIndex);
        if (entry.Uv1Vbo != 0)
        {
            GL.DeleteBuffer(entry.Uv1Vbo);
            entry.Uv1Vbo = 0;
        }

        int vbo = UploadVec2AttribToVao(gpuMesh.Vao, LocationTexCoord1, uv1, gpuMesh.VertexCount * 2);
        entry.Uv1Vbo = vbo;
        entry.Uv1Attempted = true;
    }

    private ExtraMeshAttributes GetOrCreateExtraAttrs(SceneUniqueGpuMesh gpuMesh, int meshIndex = -1)
    {
        if (_extraMeshAttrs.TryGetValue(gpuMesh, out var existing))
        {
            if (meshIndex >= 0)
            {
                existing.MeshIndex = meshIndex;
            }
            if (existing.Vao == gpuMesh.Vao && existing.VertexCount == gpuMesh.VertexCount)
            {
                return existing;
            }
            if (existing.TangentVbo != 0)
            {
                GL.DeleteBuffer(existing.TangentVbo);
            }
            if (existing.Uv1Vbo != 0)
            {
                GL.DeleteBuffer(existing.Uv1Vbo);
            }
            existing.Vao = gpuMesh.Vao;
            existing.VertexCount = gpuMesh.VertexCount;
            existing.TangentVbo = 0;
            existing.TangentAttempted = false;
            existing.Uv1Vbo = 0;
            existing.Uv1Attempted = false;
            return existing;
        }

        var created = new ExtraMeshAttributes
        {
            MeshIndex = meshIndex,
            Vao = gpuMesh.Vao,
            VertexCount = gpuMesh.VertexCount
        };
        _extraMeshAttrs[gpuMesh] = created;
        return created;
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
        _pbrHasUv1 = -1;
        _pbrDisplayMode = -1;
        _pbrMeshDebugMode = -1;
        _pbrHasTex = -1;
        _pbrAlphaTest = -1;
        _pbrBaseIsSrgb = -1;
        _pbrMaskIsSrgb = -1;
        _pbrEmissionIsSrgb = -1;
        _pbrDetailAlbedoIsSrgb = -1;
        _pbrHasNormal = -1;
        _pbrNormalScaleQ = -1;
        _pbrNormalEncoding = -1;
        _pbrNormalFlipGreen = -1;
        _pbrHasMask = -1;
        _pbrMaskKind = -1;
        _pbrHasEmission = -1;
        _pbrHasDetailAlbedo = -1;
        _pbrHasDetailNormal = -1;
        _pbrDetailNormalEncoding = -1;
        _pbrDetailNormalFlipGreen = -1;
        _pbrHasHeight = -1;
        _pbrBaseUsesUv1 = -1;
        _pbrDetailUsesUv1 = -1;
        _pbrSmoothnessFromAlbedoAlpha = -1;
        _pbrIsSpecularWorkflow = -1;
        _pbrDoubleSided = -1;
        _pbrToon = -1;
        _pbrShadingMode = -1;
        _pbrExtValid = false;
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
            uniformScenePbrHasUv1 = GL.GetUniformLocation(pgmScenePbrInstancedID, "uHasUv1");
            uniformScenePbrBaseMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uBaseMap");
            uniformScenePbrNormalMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uNormalMap");
            uniformScenePbrMaskMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uMaskMap");
            uniformScenePbrEmissionMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uEmissionMap");
            uniformScenePbrDetailAlbedoMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uDetailAlbedoMap");
            uniformScenePbrDetailNormalMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uDetailNormalMap");
            uniformScenePbrHeightMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uHeightMap");
            uniformScenePbrHasTexture = GL.GetUniformLocation(pgmScenePbrInstancedID, "uHasTexture");
            uniformScenePbrAlphaTest = GL.GetUniformLocation(pgmScenePbrInstancedID, "uAlphaTest");
            uniformScenePbrBaseIsSrgbTex = GL.GetUniformLocation(pgmScenePbrInstancedID, "uBaseIsSrgbTex");
            uniformScenePbrMaskIsSrgbTex = GL.GetUniformLocation(pgmScenePbrInstancedID, "uMaskIsSrgbTex");
            uniformScenePbrEmissionIsSrgbTex = GL.GetUniformLocation(pgmScenePbrInstancedID, "uEmissionIsSrgbTex");
            uniformScenePbrDetailAlbedoIsSrgbTex = GL.GetUniformLocation(pgmScenePbrInstancedID, "uDetailAlbedoIsSrgbTex");
            uniformScenePbrHasNormalMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uHasNormalMap");
            uniformScenePbrNormalScale = GL.GetUniformLocation(pgmScenePbrInstancedID, "uNormalScale");
            uniformScenePbrNormalEncoding = GL.GetUniformLocation(pgmScenePbrInstancedID, "uNormalEncoding");
            uniformScenePbrNormalFlipGreen = GL.GetUniformLocation(pgmScenePbrInstancedID, "uNormalFlipGreen");
            uniformScenePbrHasMaskMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uHasMaskMap");
            uniformScenePbrMaskPackingKind = GL.GetUniformLocation(pgmScenePbrInstancedID, "uMaskPackingKind");
            uniformScenePbrHasEmissionMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uHasEmissionMap");
            uniformScenePbrHasDetailAlbedoMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uHasDetailAlbedoMap");
            uniformScenePbrDetailAlbedoScale = GL.GetUniformLocation(pgmScenePbrInstancedID, "uDetailAlbedoScale");
            uniformScenePbrHasDetailNormalMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uHasDetailNormalMap");
            uniformScenePbrDetailNormalScale = GL.GetUniformLocation(pgmScenePbrInstancedID, "uDetailNormalScale");
            uniformScenePbrDetailNormalEncoding = GL.GetUniformLocation(pgmScenePbrInstancedID, "uDetailNormalEncoding");
            uniformScenePbrDetailNormalFlipGreen = GL.GetUniformLocation(pgmScenePbrInstancedID, "uDetailNormalFlipGreen");
            uniformScenePbrHasHeightMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uHasHeightMap");
            uniformScenePbrHeightScale = GL.GetUniformLocation(pgmScenePbrInstancedID, "uHeightScale");
            uniformScenePbrParallaxScale = GL.GetUniformLocation(pgmScenePbrInstancedID, "uParallaxScale");
            uniformScenePbrNormalUvScaleOffset = GL.GetUniformLocation(pgmScenePbrInstancedID, "uNormalUvScaleOffset");
            uniformScenePbrMaskUvScaleOffset = GL.GetUniformLocation(pgmScenePbrInstancedID, "uMaskUvScaleOffset");
            uniformScenePbrEmissionUvScaleOffset = GL.GetUniformLocation(pgmScenePbrInstancedID, "uEmissionUvScaleOffset");
            uniformScenePbrDetailUvScaleOffset = GL.GetUniformLocation(pgmScenePbrInstancedID, "uDetailUvScaleOffset");
            uniformScenePbrHeightUvScaleOffset = GL.GetUniformLocation(pgmScenePbrInstancedID, "uHeightUvScaleOffset");
            uniformScenePbrBaseUsesUv1 = GL.GetUniformLocation(pgmScenePbrInstancedID, "uBaseUsesUv1");
            uniformScenePbrDetailUsesUv1 = GL.GetUniformLocation(pgmScenePbrInstancedID, "uDetailUsesUv1");
            uniformScenePbrSmoothnessFromAlbedoAlpha = GL.GetUniformLocation(pgmScenePbrInstancedID, "uSmoothnessFromAlbedoAlpha");
            uniformScenePbrOcclusionStrength = GL.GetUniformLocation(pgmScenePbrInstancedID, "uOcclusionStrength");
            uniformScenePbrMetallicRemap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uMetallicRemap");
            uniformScenePbrAoRemap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uAoRemap");
            uniformScenePbrSmoothnessRemap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uSmoothnessRemap");
            uniformScenePbrIsSpecularWorkflow = GL.GetUniformLocation(pgmScenePbrInstancedID, "uIsSpecularWorkflow");
            uniformScenePbrSpecularColorLinear = GL.GetUniformLocation(pgmScenePbrInstancedID, "uSpecularColorLinear");
            uniformScenePbrClearCoat = GL.GetUniformLocation(pgmScenePbrInstancedID, "uClearCoat");
            uniformScenePbrClearCoatRoughness = GL.GetUniformLocation(pgmScenePbrInstancedID, "uClearCoatRoughness");
            uniformScenePbrAnisotropy = GL.GetUniformLocation(pgmScenePbrInstancedID, "uAnisotropy");
            uniformScenePbrTransmission = GL.GetUniformLocation(pgmScenePbrInstancedID, "uTransmission");
            uniformScenePbrIor = GL.GetUniformLocation(pgmScenePbrInstancedID, "uIor");
            uniformScenePbrSubsurfaceMask = GL.GetUniformLocation(pgmScenePbrInstancedID, "uSubsurfaceMask");
            uniformScenePbrSubsurfaceColorLinear = GL.GetUniformLocation(pgmScenePbrInstancedID, "uSubsurfaceColorLinear");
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
        Scene3DDiagnosticBufferMode diagnosticBufferMode = Scene3DDiagnosticBufferMode.None,
        SceneGlTextureStore? textureStore = null)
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
                if (uniformScenePbrDetailAlbedoMap >= 0) GL.Uniform1(uniformScenePbrDetailAlbedoMap, 4);
                if (uniformScenePbrDetailNormalMap >= 0) GL.Uniform1(uniformScenePbrDetailNormalMap, 5);
                if (uniformScenePbrHeightMap >= 0) GL.Uniform1(uniformScenePbrHeightMap, 6);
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
            GL.VertexAttrib4(LocationTangent, 0f, 0f, 0f, 0f);
            GL.VertexAttrib2(LocationTexCoord1, 0f, 0f);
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

        int activeTexUnit = -1;
        int touchedTexUnitsMask = 0;
        Array.Clear(_boundSamplerIds);
        int boundBaseTexId = -1;
        int boundNormalTexId = -1;
        int boundMaskTexId = -1;
        int boundEmissionTexId = -1;
        int boundDetailAlbedoTexId = -1;
        int boundDetailNormalTexId = -1;
        int boundHeightTexId = -1;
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

        void ClearBoundTexCache(int unit)
        {
            switch (unit)
            {
                case 0: boundBaseTexId = -1; break;
                case 1: boundNormalTexId = -1; break;
                case 2: boundMaskTexId = -1; break;
                case 3: boundEmissionTexId = -1; break;
                case 4: boundDetailAlbedoTexId = -1; break;
                case 5: boundDetailNormalTexId = -1; break;
                case 6: boundHeightTexId = -1; break;
            }
        }

        void ClearSlotSampler(int unit)
        {
            if (_boundSamplerIds[unit] != 0)
            {
                GL.BindSampler(unit, 0);
                _boundSamplerIds[unit] = 0;
            }
        }

        void MaybeApplySlotSampler(int unit, int texIndex, SceneSamplerBatchKey samplerKey)
        {
            if (textureStore == null || texIndex < 0 || !samplerKey.HasExplicit)
            {
                ClearSlotSampler(unit);
                return;
            }

            if (textureStore.TryBindSlotSamplerObject(unit, texIndex, samplerKey.ToSettings(), out int samplerId, out bool unboundTexture))
            {
                if (unboundTexture)
                {
                    activeTexUnit = unit;
                    ClearBoundTexCache(unit);
                }
                _boundSamplerIds[unit] = samplerId;
                return;
            }

            ClearSlotSampler(unit);
            if (activeTexUnit != unit)
            {
                GL.ActiveTexture(TextureUnit.Texture0 + unit);
                activeTexUnit = unit;
            }
            if (textureStore.ApplySampler(texIndex, samplerKey.ToSettings()))
            {
                ClearBoundTexCache(unit);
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
            for (int unit = 6; unit >= 0; unit--)
            {
                ClearSlotSampler(unit);
            }
            if (touchedTexUnitsMask != 0)
            {
                for (int unit = 6; unit >= 0; unit--)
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

        int ResolveRegularTexId(int idx)
            => (idx >= 0 && gpuTextures != null && idx < gpuTextures.Length) ? gpuTextures[idx] : 0;

        int IsSlotLinearFlag(int texIndex)
            => textureStore != null && texIndex >= 0 && textureStore.IsSlotAlreadyLinear(texIndex) ? 1 : 0;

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
                    ClearSlotSampler(0);
                }
                else if (TryDecodeSessionSentinel(key.TexIndex, out int baseSlotIndex, out _))
                {
                    var slot = (uint)baseSlotIndex < (uint)sessionSlots.Length ? sessionSlots[baseSlotIndex] : null;
                    baseTexId = slot?.BaseTexId ?? 0;
                    alphaTest = (baseTexId != 0 && slot!.BaseHasAlpha) ? 1 : 0;
                    ClearSlotSampler(0);
                }
                else
                {
                    baseTexId = ResolveRegularTexId(key.TexIndex);
                    alphaTest = (baseTexId != 0 && gpuTexAlpha != null && key.TexIndex < gpuTexAlpha.Length && gpuTexAlpha[key.TexIndex]) ? 1 : 0;
                    if (baseTexId != 0) MaybeApplySlotSampler(0, key.TexIndex, key.Extended.BaseSampler);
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
                int baseLinear = IsSlotLinearFlag(key.TexIndex);
                if (uniformScenePbrBaseIsSrgbTex >= 0 && baseLinear != _pbrBaseIsSrgb)
                {
                    GL.Uniform1(uniformScenePbrBaseIsSrgbTex, baseLinear);
                    _pbrBaseIsSrgb = baseLinear;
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
                    : ResolveRegularTexId(key.NormalTexIndex))
                : 0;
            if (normalTexId != 0) MaybeApplySlotSampler(1, key.NormalTexIndex, key.Extended.NormalSampler);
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
                if (uniformScenePbrNormalEncoding >= 0 && key.Extended.NormalEncoding != _pbrNormalEncoding)
                {
                    GL.Uniform1(uniformScenePbrNormalEncoding, key.Extended.NormalEncoding);
                    _pbrNormalEncoding = key.Extended.NormalEncoding;
                }
                int flipGreen = (key.MaterialFlags & BatchFlagNormalFlipGreen) != 0 ? 1 : 0;
                if (uniformScenePbrNormalFlipGreen >= 0 && flipGreen != _pbrNormalFlipGreen)
                {
                    GL.Uniform1(uniformScenePbrNormalFlipGreen, flipGreen);
                    _pbrNormalFlipGreen = flipGreen;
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
                    : ResolveRegularTexId(key.MaskTexIndex))
                : 0;
            int hasMask = maskTexId != 0 && key.MaskPackingKind > 0 ? 1 : 0;
            if (hasMask == 1) MaybeApplySlotSampler(2, key.MaskTexIndex, key.Extended.MaskSampler);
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
                int maskLinear = IsSlotLinearFlag(key.MaskTexIndex);
                if (uniformScenePbrMaskIsSrgbTex >= 0 && maskLinear != _pbrMaskIsSrgb)
                {
                    GL.Uniform1(uniformScenePbrMaskIsSrgbTex, maskLinear);
                    _pbrMaskIsSrgb = maskLinear;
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
                    : ResolveRegularTexId(key.EmissionTexIndex))
                : 0;
            if (emissionTexId != 0) MaybeApplySlotSampler(3, key.EmissionTexIndex, key.Extended.EmissionSampler);
            int hasEmission = emissionTexId != 0 ? 1 : 0;
            if (hasEmission != _pbrHasEmission)
            {
                if (uniformScenePbrHasEmissionMap >= 0) GL.Uniform1(uniformScenePbrHasEmissionMap, hasEmission == 1 ? 1.0f : 0.0f);
                _pbrHasEmission = hasEmission;
            }
            if (hasEmission == 1)
            {
                int emissionLinear = IsSlotLinearFlag(key.EmissionTexIndex);
                if (uniformScenePbrEmissionIsSrgbTex >= 0 && emissionLinear != _pbrEmissionIsSrgb)
                {
                    GL.Uniform1(uniformScenePbrEmissionIsSrgbTex, emissionLinear);
                    _pbrEmissionIsSrgb = emissionLinear;
                }
                if (emissionTexId != boundEmissionTexId)
                {
                    SetActiveTextureAndBind2D(3, emissionTexId);
                    boundEmissionTexId = emissionTexId;
                }
            }

            int detailAlbedoTexId = enableSceneTextures
                ? (key.DetailAlbedoTexIndex == LiveOverrideDetailAlbedoTexSentinel
                    ? live.DetailAlbedo
                    : key.DetailAlbedoTexIndex >= 0 ? ResolveRegularTexId(key.DetailAlbedoTexIndex) : 0)
                : 0;
            if (detailAlbedoTexId != 0) MaybeApplySlotSampler(4, key.DetailAlbedoTexIndex, key.Extended.DetailAlbedoSampler);
            int hasDetailAlbedo = detailAlbedoTexId != 0 ? 1 : 0;
            if (uniformScenePbrHasDetailAlbedoMap >= 0 && hasDetailAlbedo != _pbrHasDetailAlbedo)
            {
                GL.Uniform1(uniformScenePbrHasDetailAlbedoMap, hasDetailAlbedo == 1 ? 1.0f : 0.0f);
                _pbrHasDetailAlbedo = hasDetailAlbedo;
            }
            if (hasDetailAlbedo == 1)
            {
                int detailLinear = IsSlotLinearFlag(key.DetailAlbedoTexIndex);
                if (uniformScenePbrDetailAlbedoIsSrgbTex >= 0 && detailLinear != _pbrDetailAlbedoIsSrgb)
                {
                    GL.Uniform1(uniformScenePbrDetailAlbedoIsSrgbTex, detailLinear);
                    _pbrDetailAlbedoIsSrgb = detailLinear;
                }
                if (detailAlbedoTexId != boundDetailAlbedoTexId)
                {
                    SetActiveTextureAndBind2D(4, detailAlbedoTexId);
                    boundDetailAlbedoTexId = detailAlbedoTexId;
                }
            }

            int detailNormalTexId = enableSceneTextures
                ? (key.DetailNormalTexIndex == LiveOverrideDetailNormalTexSentinel
                    ? live.DetailNormal
                    : key.DetailNormalTexIndex >= 0 ? ResolveRegularTexId(key.DetailNormalTexIndex) : 0)
                : 0;
            if (detailNormalTexId != 0) MaybeApplySlotSampler(5, key.DetailNormalTexIndex, key.Extended.DetailNormalSampler);
            int hasDetailNormal = detailNormalTexId != 0 ? 1 : 0;
            if (uniformScenePbrHasDetailNormalMap >= 0 && hasDetailNormal != _pbrHasDetailNormal)
            {
                GL.Uniform1(uniformScenePbrHasDetailNormalMap, hasDetailNormal == 1 ? 1.0f : 0.0f);
                _pbrHasDetailNormal = hasDetailNormal;
            }
            if (hasDetailNormal == 1)
            {
                if (uniformScenePbrDetailNormalEncoding >= 0 && key.Extended.DetailNormalEncoding != _pbrDetailNormalEncoding)
                {
                    GL.Uniform1(uniformScenePbrDetailNormalEncoding, key.Extended.DetailNormalEncoding);
                    _pbrDetailNormalEncoding = key.Extended.DetailNormalEncoding;
                }
                int detailFlipGreen = (key.MaterialFlags & BatchFlagDetailNormalFlipGreen) != 0 ? 1 : 0;
                if (uniformScenePbrDetailNormalFlipGreen >= 0 && detailFlipGreen != _pbrDetailNormalFlipGreen)
                {
                    GL.Uniform1(uniformScenePbrDetailNormalFlipGreen, detailFlipGreen);
                    _pbrDetailNormalFlipGreen = detailFlipGreen;
                }
                if (detailNormalTexId != boundDetailNormalTexId)
                {
                    SetActiveTextureAndBind2D(5, detailNormalTexId);
                    boundDetailNormalTexId = detailNormalTexId;
                }
            }

            int heightTexId = enableSceneTextures
                ? (key.HeightTexIndex == LiveOverrideHeightTexSentinel
                    ? live.Height
                    : key.HeightTexIndex >= 0 ? ResolveRegularTexId(key.HeightTexIndex) : 0)
                : 0;
            if (heightTexId != 0) MaybeApplySlotSampler(6, key.HeightTexIndex, key.Extended.HeightSampler);
            int hasHeight = heightTexId != 0 ? 1 : 0;
            if (uniformScenePbrHasHeightMap >= 0 && hasHeight != _pbrHasHeight)
            {
                GL.Uniform1(uniformScenePbrHasHeightMap, hasHeight == 1 ? 1.0f : 0.0f);
                _pbrHasHeight = hasHeight;
            }
            if (hasHeight == 1 && heightTexId != boundHeightTexId)
            {
                SetActiveTextureAndBind2D(6, heightTexId);
                boundHeightTexId = heightTexId;
            }

            int baseUsesUv1 = (key.MaterialFlags & BatchFlagBaseUsesUv1) != 0 ? 1 : 0;
            if (uniformScenePbrBaseUsesUv1 >= 0 && baseUsesUv1 != _pbrBaseUsesUv1)
            {
                GL.Uniform1(uniformScenePbrBaseUsesUv1, baseUsesUv1);
                _pbrBaseUsesUv1 = baseUsesUv1;
            }
            int detailUsesUv1 = (key.MaterialFlags & BatchFlagDetailUsesUv1) != 0 ? 1 : 0;
            if (uniformScenePbrDetailUsesUv1 >= 0 && detailUsesUv1 != _pbrDetailUsesUv1)
            {
                GL.Uniform1(uniformScenePbrDetailUsesUv1, detailUsesUv1);
                _pbrDetailUsesUv1 = detailUsesUv1;
            }
            int smoothFromAlpha = (key.MaterialFlags & BatchFlagSmoothnessFromAlbedoAlpha) != 0 ? 1 : 0;
            if (uniformScenePbrSmoothnessFromAlbedoAlpha >= 0 && smoothFromAlpha != _pbrSmoothnessFromAlbedoAlpha)
            {
                GL.Uniform1(uniformScenePbrSmoothnessFromAlbedoAlpha, smoothFromAlpha);
                _pbrSmoothnessFromAlbedoAlpha = smoothFromAlpha;
            }
            int isSpecWorkflow = (key.MaterialFlags & BatchFlagIsSpecularWorkflow) != 0 ? 1 : 0;
            if (uniformScenePbrIsSpecularWorkflow >= 0 && isSpecWorkflow != _pbrIsSpecularWorkflow)
            {
                GL.Uniform1(uniformScenePbrIsSpecularWorkflow, isSpecWorkflow);
                _pbrIsSpecularWorkflow = isSpecWorkflow;
            }

            var ext = key.Extended;
            if (!_pbrExtValid || ext.OcclusionStrength != _pbrExt.OcclusionStrength)
                if (uniformScenePbrOcclusionStrength >= 0) GL.Uniform1(uniformScenePbrOcclusionStrength, ext.OcclusionStrength);
            if (!_pbrExtValid || ext.MetallicRemap != _pbrExt.MetallicRemap)
                if (uniformScenePbrMetallicRemap >= 0) GL.Uniform2(uniformScenePbrMetallicRemap, ext.MetallicRemap.X, ext.MetallicRemap.Y == 0f && ext.MetallicRemap.X == 0f ? 1f : ext.MetallicRemap.Y);
            if (!_pbrExtValid || ext.AoRemap != _pbrExt.AoRemap)
                if (uniformScenePbrAoRemap >= 0) GL.Uniform2(uniformScenePbrAoRemap, ext.AoRemap.X, ext.AoRemap.Y == 0f && ext.AoRemap.X == 0f ? 1f : ext.AoRemap.Y);
            if (!_pbrExtValid || ext.SmoothnessRemap != _pbrExt.SmoothnessRemap)
                if (uniformScenePbrSmoothnessRemap >= 0) GL.Uniform2(uniformScenePbrSmoothnessRemap, ext.SmoothnessRemap.X, ext.SmoothnessRemap.Y == 0f && ext.SmoothnessRemap.X == 0f ? 1f : ext.SmoothnessRemap.Y);
            if (!_pbrExtValid || ext.SpecularColorLinear != _pbrExt.SpecularColorLinear)
                if (uniformScenePbrSpecularColorLinear >= 0) GL.Uniform3(uniformScenePbrSpecularColorLinear, ext.SpecularColorLinear.X, ext.SpecularColorLinear.Y, ext.SpecularColorLinear.Z);
            if (!_pbrExtValid || ext.NormalUvScaleOffset != _pbrExt.NormalUvScaleOffset)
                SetStUniform(uniformScenePbrNormalUvScaleOffset, ext.NormalUvScaleOffset);
            if (!_pbrExtValid || ext.MaskUvScaleOffset != _pbrExt.MaskUvScaleOffset)
                SetStUniform(uniformScenePbrMaskUvScaleOffset, ext.MaskUvScaleOffset);
            if (!_pbrExtValid || ext.EmissionUvScaleOffset != _pbrExt.EmissionUvScaleOffset)
                SetStUniform(uniformScenePbrEmissionUvScaleOffset, ext.EmissionUvScaleOffset);
            if (!_pbrExtValid || ext.DetailUvScaleOffset != _pbrExt.DetailUvScaleOffset)
                SetStUniform(uniformScenePbrDetailUvScaleOffset, ext.DetailUvScaleOffset);
            if (!_pbrExtValid || ext.HeightUvScaleOffset != _pbrExt.HeightUvScaleOffset)
                SetStUniform(uniformScenePbrHeightUvScaleOffset, ext.HeightUvScaleOffset);
            if (!_pbrExtValid || ext.DetailAlbedoScale != _pbrExt.DetailAlbedoScale)
                if (uniformScenePbrDetailAlbedoScale >= 0) GL.Uniform1(uniformScenePbrDetailAlbedoScale, ext.DetailAlbedoScale);
            if (!_pbrExtValid || ext.DetailNormalScale != _pbrExt.DetailNormalScale)
                if (uniformScenePbrDetailNormalScale >= 0) GL.Uniform1(uniformScenePbrDetailNormalScale, ext.DetailNormalScale);
            if (!_pbrExtValid || ext.HeightScale != _pbrExt.HeightScale)
                if (uniformScenePbrHeightScale >= 0) GL.Uniform1(uniformScenePbrHeightScale, ext.HeightScale);
            if (!_pbrExtValid || ext.ParallaxScale != _pbrExt.ParallaxScale)
                if (uniformScenePbrParallaxScale >= 0) GL.Uniform1(uniformScenePbrParallaxScale, ext.ParallaxScale);
            if (!_pbrExtValid || ext.ClearCoat != _pbrExt.ClearCoat)
                if (uniformScenePbrClearCoat >= 0) GL.Uniform1(uniformScenePbrClearCoat, ext.ClearCoat);
            if (!_pbrExtValid || ext.ClearCoatRoughness != _pbrExt.ClearCoatRoughness)
                if (uniformScenePbrClearCoatRoughness >= 0) GL.Uniform1(uniformScenePbrClearCoatRoughness, ext.ClearCoatRoughness);
            if (!_pbrExtValid || ext.Anisotropy != _pbrExt.Anisotropy)
                if (uniformScenePbrAnisotropy >= 0) GL.Uniform1(uniformScenePbrAnisotropy, ext.Anisotropy);
            if (!_pbrExtValid || ext.Transmission != _pbrExt.Transmission)
                if (uniformScenePbrTransmission >= 0) GL.Uniform1(uniformScenePbrTransmission, ext.Transmission);
            if (!_pbrExtValid || ext.Ior != _pbrExt.Ior)
                if (uniformScenePbrIor >= 0) GL.Uniform1(uniformScenePbrIor, ext.Ior > 1.0f ? ext.Ior : 1.5f);
            if (!_pbrExtValid || ext.SubsurfaceMask != _pbrExt.SubsurfaceMask)
                if (uniformScenePbrSubsurfaceMask >= 0) GL.Uniform1(uniformScenePbrSubsurfaceMask, ext.SubsurfaceMask);
            if (!_pbrExtValid || ext.SubsurfaceColorLinear != _pbrExt.SubsurfaceColorLinear)
                if (uniformScenePbrSubsurfaceColorLinear >= 0) GL.Uniform3(uniformScenePbrSubsurfaceColorLinear, ext.SubsurfaceColorLinear.X, ext.SubsurfaceColorLinear.Y, ext.SubsurfaceColorLinear.Z);
            _pbrExt = ext;
            _pbrExtValid = true;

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

            if (usePbrShader)
            {
                bool needsTangent = _pbrHasNormal == 1
                    || _pbrHasDetailNormal == 1
                    || _pbrHasHeight == 1
                    || MathF.Abs(span.Key.Extended.Anisotropy) > 1e-4f;
                bool needsUv1 = _pbrBaseUsesUv1 == 1 || _pbrDetailUsesUv1 == 1;
                bool hasUv1 = EnsureExtraMeshAttributes(snapshot, span.Key.MeshIndex, meshGpu, needsTangent, needsUv1, resolveDebugMesh, out bool touchedExtraVao);
                if (touchedExtraVao)
                {
                    boundVao = -1;
                    vaoDirty = false;
                }
                int hasUv1Int = hasUv1 ? 1 : 0;
                if (uniformScenePbrHasUv1 >= 0 && hasUv1Int != _pbrHasUv1)
                {
                    GL.Uniform1(uniformScenePbrHasUv1, hasUv1Int);
                    _pbrHasUv1 = hasUv1Int;
                }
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

    private static void SetStUniform(int location, System.Numerics.Vector4 st)
    {
        if (location < 0) return;
        if (MathF.Abs(st.X) <= 1e-6f && MathF.Abs(st.Y) <= 1e-6f)
        {
            GL.Uniform4(location, 1f, 1f, float.IsFinite(st.Z) ? st.Z : 0f, float.IsFinite(st.W) ? st.W : 0f);
        }
        else
        {
            GL.Uniform4(location, st.X, st.Y, st.Z, st.W);
        }
    }

    private bool EnsureExtraMeshAttributes(
        Scene3DPreviewSnapshot snapshot,
        int meshIndex,
        SceneUniqueGpuMesh gpuMesh,
        bool needsTangent,
        bool needsUv1,
        Func<Scene3DUniqueMesh, Mesh?>? resolveDebugMesh,
        out bool touchedVao)
    {
        touchedVao = false;
        if (gpuMesh.Vao == 0 || gpuMesh.VertexCount <= 0 || (!needsTangent && !needsUv1))
        {
            return _extraMeshAttrs.TryGetValue(gpuMesh, out var cached)
                && cached.Vao == gpuMesh.Vao
                && cached.Uv1Vbo != 0;
        }

        var entry = GetOrCreateExtraAttrs(gpuMesh, meshIndex);
        if ((needsTangent && !entry.TangentAttempted) || (needsUv1 && !entry.Uv1Attempted))
        {
            if ((uint)meshIndex < (uint)snapshot.UniqueMeshes.Count)
            {
                var unique = snapshot.UniqueMeshes[meshIndex];
                var srcMesh = unique.SourceMesh ?? resolveDebugMesh?.Invoke(unique);
                if (needsTangent && !entry.TangentAttempted)
                {
                    entry.TangentAttempted = true;
                    if (srcMesh != null)
                    {
                        using var tangentBuf = Scene3DMeshDebugAttributeBuffer.TryBuildTangentsFromUnityMesh(
                            srcMesh, unique.FirstSubMesh, unique.SubMeshCount, gpuMesh.VertexCount);
                        if (tangentBuf != null && tangentBuf.IsValid && tangentBuf.VertexCount == gpuMesh.VertexCount)
                        {
                            entry.TangentVbo = UploadVec4AttribToVao(gpuMesh.Vao, LocationTangent, tangentBuf.Values);
                            touchedVao = true;
                        }
                    }
                }

                if (needsUv1 && !entry.Uv1Attempted)
                {
                    entry.Uv1Attempted = true;
                    if (srcMesh != null)
                    {
                        float[]? uv1 = TryBuildUv1FromUnityMesh(srcMesh, gpuMesh.VertexCount);
                        if (uv1 != null && uv1.Length >= gpuMesh.VertexCount * 2)
                        {
                            entry.Uv1Vbo = UploadVec2AttribToVao(gpuMesh.Vao, LocationTexCoord1, uv1, gpuMesh.VertexCount * 2);
                            touchedVao = true;
                        }
                    }
                }
            }
            else
            {
                if (needsTangent) entry.TangentAttempted = true;
                if (needsUv1) entry.Uv1Attempted = true;
            }
        }

        return entry.Uv1Vbo != 0;
    }

    private static float[]? TryBuildUv1FromUnityMesh(Mesh mesh, int expectedVertexCount)
    {
        bool wasProcessed = mesh.IsDataProcessed;
        bool processedHere = false;
        try
        {
            if (!wasProcessed && mesh.assetsFile != null)
            {
                mesh.EnsureProcessed();
                processedHere = true;
            }

            int vCount = mesh.m_VertexCount;
            if (vCount <= 0 || vCount != expectedVertexCount || mesh.m_UV1 == null || mesh.m_UV1.Length < vCount * 2)
            {
                return null;
            }

            int stride = mesh.m_UV1.Length / vCount;
            if (stride is < 2 or > 4 || mesh.m_UV1.Length < vCount * stride)
            {
                return null;
            }

            var result = new float[vCount * 2];
            for (int v = 0; v < vCount; v++)
            {
                int o = v * stride;
                float u = mesh.m_UV1[o];
                float vv = mesh.m_UV1[o + 1];
                result[v * 2] = float.IsFinite(u) ? u : 0f;
                result[v * 2 + 1] = float.IsFinite(vv) ? vv : 0f;
            }
            return result;
        }
        finally
        {
            if (processedHere && !wasProcessed && mesh.CanReleaseProcessedData)
            {
                mesh.ReleaseProcessedData();
            }
        }
    }

    private static unsafe int UploadVec4AttribToVao(int vao, int location, ReadOnlySpan<float> values)
    {
        int attrVbo = 0;
        try
        {
            attrVbo = GL.GenBuffer();
            GL.BindVertexArray(vao);
            GL.BindBuffer(BufferTarget.ArrayBuffer, attrVbo);
            fixed (float* ptr = values)
            {
                GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(values.Length * sizeof(float)), (IntPtr)ptr, BufferUsageHint.StaticDraw);
            }
            GL.EnableVertexAttribArray(location);
            GL.VertexAttribPointer(location, 4, VertexAttribPointerType.Float, false, 4 * sizeof(float), 0);
            GL.VertexAttribDivisor(location, 0);
            int created = attrVbo;
            attrVbo = 0;
            return created;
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

    private static unsafe int UploadVec2AttribToVao(int vao, int location, ReadOnlySpan<float> values, int floatCount)
    {
        int attrVbo = 0;
        try
        {
            attrVbo = GL.GenBuffer();
            GL.BindVertexArray(vao);
            GL.BindBuffer(BufferTarget.ArrayBuffer, attrVbo);
            fixed (float* ptr = values)
            {
                GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(floatCount * sizeof(float)), (IntPtr)ptr, BufferUsageHint.StaticDraw);
            }
            GL.EnableVertexAttribArray(location);
            GL.VertexAttribPointer(location, 2, VertexAttribPointerType.Float, false, 2 * sizeof(float), 0);
            GL.VertexAttribDivisor(location, 0);
            int created = attrVbo;
            attrVbo = 0;
            return created;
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

        int attrVbo = UploadVec4AttribToVao(gpuMesh.Vao, 3, debugBuf.Values);
        gpuMesh.DebugAttrVbo = attrVbo;
        return true;
    }
}
