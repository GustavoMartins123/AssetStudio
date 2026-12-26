using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Rules;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Shaders.Binding;

internal interface IConstantValueResolver
{
    NumericsMatrix4x4 ResolveMatrix(string name, int arraySize, int element);
    NumericsVector4 ResolveVector(string name, int arraySize, int element);
    bool TryResolveInt32(string name, int arraySize, int element, out int value)
    {
        value = 0;
        return false;
    }
}

internal readonly struct ComputeConstantResolver(ShaderPreviewProgramOperation operation) : IConstantValueResolver
{
    public NumericsMatrix4x4 ResolveMatrix(string name, int arraySize, int element) => throw DrawConstantResolver.MissingValue(name);
    public NumericsVector4 ResolveVector(string name, int arraySize, int element) =>
        operation.TryGetVector(name, arraySize, element, out var value) ? value : throw DrawConstantResolver.MissingValue(name);
}

/// <summary>
/// Zero-allocation <c>readonly struct</c> uniform resolver used on the per-frame constant buffer binding hot path.
/// </summary>
internal readonly struct DrawConstantResolver : IConstantValueResolver
{
    private static readonly string[] VertexLightUniforms =
    [
        "unity_LightColor",
        "unity_LightPosition",
        "unity_LightAtten",
        "unity_SpotDirection"
    ];

    private readonly ShaderPreviewScene _scene;
    private readonly ShaderPreviewDraw _draw;
    private readonly ShaderPreviewBuffer _buffer;
    private readonly NumericsMatrix4x4 _view;
    private readonly NumericsMatrix4x4 _projection;
    private readonly NumericsVector3 _eye;
    private readonly int _safeWidth;
    private readonly int _safeHeight;
    private readonly IReadOnlySet<string> _captures;
    private readonly float _time;
    private readonly float _deltaTime;
    private readonly BuiltInLightingPreview? _lighting;
    private readonly IReadOnlyDictionary<string, ShaderPreviewTexture>? _cameraTextures;
    private readonly MotionPreviewFrame? _motion;
    private readonly NumericsMatrix4x4? _billboardTransform;
    private readonly ShaderPreviewLight _light;
    private readonly bool _volumetric;
    private readonly IRenderPipelineProvider? _provider;
    private readonly bool _allowSoft;
    private readonly bool _isForwardBase;
    private readonly bool _isLinear;
    private readonly PipelineUniformContext _uniformCtx;
    private readonly List<ShaderVariantIncompatibility>? _diagnostics;

    internal DrawConstantResolver(
        ShaderPreviewScene scene, ShaderPreviewDraw draw, ShaderPreviewBuffer buffer,
        NumericsMatrix4x4 view, NumericsMatrix4x4 projection, NumericsVector3 eye,
        int safeWidth, int safeHeight, IReadOnlySet<string> captures,
        float time, float deltaTime, BuiltInLightingPreview? lighting,
        IReadOnlyDictionary<string, ShaderPreviewTexture>? cameraTextures,
        MotionPreviewFrame? motion, NumericsMatrix4x4? billboardTransform,
        IRenderPipelineProvider? provider, bool allowSoft,
        List<ShaderVariantIncompatibility>? diagnostics = null)
    {
        _scene = scene;
        _draw = draw;
        _buffer = buffer;
        _view = view;
        _projection = projection;
        _eye = eye;
        _safeWidth = safeWidth;
        _safeHeight = safeHeight;
        _captures = captures;
        _time = time;
        _deltaTime = deltaTime;
        _lighting = lighting;
        _cameraTextures = cameraTextures;
        _motion = motion;
        _billboardTransform = billboardTransform;
        _light = draw.Light;
        _volumetric = scene.ImageEffect == ImageEffectPass.VolumetricCamera;
        _provider = provider;
        _allowSoft = allowSoft;
        _isForwardBase = draw.Pass.LightMode.Equals("ForwardBase", StringComparison.OrdinalIgnoreCase);
        _isLinear = scene.LinearColorSpace;
        _uniformCtx = new PipelineUniformContext(scene, draw, view, projection, eye, safeWidth, time, deltaTime,
            lighting, motion, billboardTransform, safeHeight);
        _diagnostics = diagnostics;
    }

    public bool TryResolveInt32(string name, int arraySize, int element, out int value)
    {
        if (arraySize == 1 && element == 0 && _scene.IntValues != null)
        {
            if (_scene.IntValues.TryGetValue(name, out value))
            {
                return true;
            }
            if (InstancedParameterUnwrapper.TryUnwrapInstancedParameterName(name, out string canonical, out bool isElem0)
                && isElem0
                && !ReferenceEquals(canonical, name)
                && _scene.IntValues.TryGetValue(canonical, out value))
            {
                return true;
            }
        }
        value = 0;
        return false;
    }

    private void RecordUnresolvedConstant(ShaderResourceIncompatibilityKind kind, string name, string detail)
    {
        _diagnostics?.Add(new ShaderVariantIncompatibility(
            kind,
            name,
            _buffer.Slot,
            Detail: detail));
    }

    public NumericsMatrix4x4 ResolveMatrix(string name, int arraySize, int element)
    {
        bool wasUnwrapped = InstancedParameterUnwrapper.TryUnwrapInstancedParameterName(name, out string canonicalName, out bool isStructElement0);
        bool isElement0 = element == 0 && isStructElement0;
        if (isElement0 && _draw.Matrices?.TryGetValue(name, out var matrixValue) == true)
        {
            return matrixValue;
        }
        if (isElement0 && (wasUnwrapped || arraySize > 1) && _draw.Matrices?.TryGetValue(canonicalName, out var instancedMatrix) == true)
        {
            return instancedMatrix;
        }
        if (_provider == null && _scene.UniversalPipeline)
        {
            if (arraySize != 1 || wasUnwrapped)
            {
                return ResolveArrayOrInstancedMatrix(name, canonicalName, arraySize, element, isElement0);
            }
            return ResolveUniversalMatrix(wasUnwrapped ? canonicalName : name, arraySize, GetObjectToWorld(), _view, _projection);
        }
        if (arraySize != 1 || wasUnwrapped)
        {
            return ResolveArrayOrInstancedMatrix(name, canonicalName, arraySize, element, isElement0);
        }
        if (_provider != null && _provider.Kind != RenderPipelineKind.BuiltIn &&
            _provider.TryResolveMatrix(name, arraySize, element, _uniformCtx, out var srpMatrix))
        {
            return srpMatrix;
        }

        if (ResolveBuiltInMatrix(name) is { } builtInMatrix)
        {
            return builtInMatrix;
        }
        if (_provider != null && _provider.TryResolveMatrix(name, arraySize, element, _uniformCtx, out var fallbackMatrix))
        {
            return fallbackMatrix;
        }
        if (_allowSoft)
        {
            RecordUnresolvedConstant(ShaderResourceIncompatibilityKind.MissingConstantBuffer, name, $"Matrix uniform '{name}' fell back to soft default.");
            return SoftUniformDefaults.ResolveMatrix(name, _uniformCtx);
        }
        if (CustomShaderRules.IsUnsetCustomGlobal(_buffer.Name, name, _provider, _draw.Pass.LightMode))
        {
            RecordUnresolvedConstant(ShaderResourceIncompatibilityKind.MissingConstantBuffer, name, $"Custom global matrix '{name}' is unset in '{_buffer.Name}'.");
            return default;
        }
        throw MissingValue(name);
    }

    private NumericsMatrix4x4 GetObjectToWorld()
    {
        if (_draw.Matrices != null
            && (_draw.Matrices.TryGetValue("unity_ObjectToWorld", out var m)
                || _draw.Matrices.TryGetValue("_Object2World", out m)))
        {
            return m;
        }
        return _motion?.Model ?? NumericsMatrix4x4.Identity;
    }

    private NumericsMatrix4x4 ResolveArrayOrInstancedMatrix(string name, string canonicalName, int arraySize, int element, bool isElement0)
    {
        if (canonicalName is "_Object2World" or "unity_ObjectToWorld")
        {
            return isElement0 ? GetObjectToWorld() : NumericsMatrix4x4.Identity;
        }
        if (canonicalName is "_World2Object" or "unity_WorldToObject")
        {
            if (!isElement0)
            {
                return NumericsMatrix4x4.Identity;
            }
            var objToWorld = GetObjectToWorld();
            return NumericsMatrix4x4.Invert(objToWorld, out var inv) ? inv : NumericsMatrix4x4.Identity;
        }
        if (canonicalName is "glstate_matrix_mvp" or "unity_MatrixMVP")
        {
            return isElement0 ? GetObjectToWorld() * _view * _projection : NumericsMatrix4x4.Identity;
        }
        if (canonicalName is "glstate_matrix_modelview0" or "unity_MatrixMV")
        {
            return isElement0 ? GetObjectToWorld() * _view : NumericsMatrix4x4.Identity;
        }
        if (canonicalName is "glstate_matrix_transpose_modelview0" or "unity_MatrixT_MV")
        {
            return isElement0 ? NumericsMatrix4x4.Transpose(GetObjectToWorld() * _view) : NumericsMatrix4x4.Identity;
        }
        if (canonicalName is "glstate_matrix_invtrans_modelview0" or "unity_MatrixITMV")
        {
            return isElement0 ? NumericsMatrix4x4.Transpose(Inverse(GetObjectToWorld() * _view)) : NumericsMatrix4x4.Identity;
        }
        if (name == "unity_WorldToShadow" && arraySize == 4 && _scene.LightingPass == BuiltInLightingPass.CollectShadows)
        {
            return element == 0 ? _lighting!.WorldToShadow : NumericsMatrix4x4.Identity;
        }
        if (_volumetric && name == "hxVolumeMatrixOld" && arraySize == 10)
        {
            return default;
        }
        if (_provider != null && _provider.TryResolveMatrix(name, arraySize, element, _uniformCtx, out var providerArrayMatrix))
        {
            return providerArrayMatrix;
        }
        if (_allowSoft)
        {
            RecordUnresolvedConstant(ShaderResourceIncompatibilityKind.UnsupportedUniformArray, name, $"Matrix array '{name}[{element}/{arraySize}]' fell back to soft default.");
            return SoftUniformDefaults.ResolveMatrix(name, _uniformCtx);
        }
        if (CustomShaderRules.IsUnsetCustomGlobal(_buffer.Name, name, _provider, _draw.Pass.LightMode))
        {
            RecordUnresolvedConstant(ShaderResourceIncompatibilityKind.UnsupportedUniformArray, name, $"Custom global matrix array '{name}[{element}/{arraySize}]' is unset.");
            return default;
        }
        throw MissingValue(name);
    }

    private NumericsMatrix4x4? ResolveBuiltInMatrix(string name) => name switch
    {
        "glstate_matrix_mvp" or "unity_MatrixVP" when _billboardTransform.HasValue => _billboardTransform.Value,
        "unity_MatrixVP" when _scene.SerializedShader &&
            (_draw.Geometry ?? _scene.Geometry) is ShaderPreviewGeometry.ScreenQuad or ShaderPreviewGeometry.UiElements =>
            NumericsMatrix4x4.Identity,
        "glstate_matrix_mvp" when (_draw.Geometry ?? _scene.Geometry) == ShaderPreviewGeometry.ScreenQuad => NumericsMatrix4x4.Identity,
        "glstate_matrix_mvp" or "unity_MatrixMVP" => GetObjectToWorld() * _view * _projection,
        "unity_MatrixVP" => _view * _projection,
        "unity_MatrixV" => _view,
        "glstate_matrix_modelview0" or "unity_MatrixMV" => GetObjectToWorld() * _view,
        "glstate_matrix_transpose_modelview0" or "unity_MatrixT_MV" => NumericsMatrix4x4.Transpose(GetObjectToWorld() * _view),
        "glstate_matrix_projection" or "unity_MatrixP" => _projection,
        "glstate_matrix_invtrans_modelview0" or "unity_MatrixITMV" => NumericsMatrix4x4.Transpose(Inverse(GetObjectToWorld() * _view)),
        "_CameraToWorld" or "unity_CameraToWorld" when _lighting != null => NumericsMatrix4x4.CreateScale(1, 1, -1) * Inverse(_view),
        "unity_MatrixInvV" or "_CameraToWorld" => Inverse(_view),
        "_WorldToCamera" or "unity_WorldToCamera" when _lighting != null => _view * NumericsMatrix4x4.CreateScale(1, 1, -1),
        "unity_CameraProjection" when _lighting != null => BuiltInLightingPreview.DepthProjection(_projection, _scene.SerializedShader),
        "_WorldToCameraMatrix" when _scene.ImageEffect == ImageEffectPass.ScreenSpaceReflection => _view,
        "_CameraToWorldMatrix" when _scene.ImageEffect == ImageEffectPass.ScreenSpaceReflection => Inverse(_view),
        "_ProjectToPixelMatrix" when _scene.ImageEffect == ImageEffectPass.ScreenSpaceReflection => ScreenSpaceReflectionPreview.ProjectToPixel(_projection, ShaderPreviewService.RenderSize),
        "_ViewMatrix" when _scene.ShaderName == PostProcessingV2ReflectionPreview.Name => _view,
        "_InverseViewMatrix" when _scene.ShaderName == PostProcessingV2ReflectionPreview.Name => Inverse(_view),
        "_InverseProjectionMatrix" when _scene.ShaderName == PostProcessingV2ReflectionPreview.Name =>
            Inverse(BuiltInLightingPreview.DepthProjection(_projection, reversedDepth: true)),
        "InverseProjectionMatrix" when _volumetric =>
            Inverse(BuiltInLightingPreview.DepthProjection(_projection, reversedDepth: true)),
        "hxCameraToWorld" when _volumetric => NumericsMatrix4x4.CreateScale(1, 1, -1) * Inverse(_view),
        "VolumetricMVP" when _volumetric => NumericsMatrix4x4.Identity,
        "_ScreenSpaceProjectionMatrix" when _scene.ShaderName == PostProcessingV2ReflectionPreview.Name =>
            ScreenSpaceReflectionPreview.ProjectToPixel(BuiltInLightingPreview.DepthProjection(_projection, reversedDepth: true), _safeWidth),
        "_NonJitteredVP" when _scene.SerializedShader && _motion.HasValue => _view * _projection,
        "_PreviousVP" when _scene.SerializedShader && _motion is { } frame => frame.PreviousModelViewProjection,
        "_FrustumCornersWS" when _scene.ImageEffect == ImageEffectPass.GlobalFog => FrustumCorners(_view, _projection),
        "_AM_MATRIX_CURR_REPROJ" when _motion is { } frame => frame.Reprojection,
        "_AM_MATRIX_PREV_MVP" when _motion is { } frame => frame.PreviousModelViewProjection,
        "_AM_WORLD_TO_LOCAL_MATRIX" when _scene.ImageEffect == ImageEffectPass.SkinDeformation => NumericsMatrix4x4.Identity,
        "unity_CameraInvProjection" when _lighting != null => Inverse(BuiltInLightingPreview.DepthProjection(_projection, _scene.SerializedShader)),
        "unity_World2Shadow0" when _scene.LightingPass == BuiltInLightingPass.CollectShadows => _lighting!.WorldToShadow,
        "unity_World2Shadow1" or "unity_World2Shadow2" or "unity_World2Shadow3"
            when _scene.LightingPass == BuiltInLightingPass.CollectShadows => NumericsMatrix4x4.Identity,
        "unity_ProbeVolumeWorldToObject" => NumericsMatrix4x4.Identity,
        "_EnvMatrix" when _scene.Geometry == ShaderPreviewGeometry.Text && _scene.Values.TryGetValue("_EnvMatrixRotation", out var rotation) =>
            TextMeshProShaderPreview.EnvironmentMatrix(rotation),
        "_GUIClipTextureMatrix" or "unity_GUIClipTextureMatrix" =>
            NumericsMatrix4x4.CreateScale(0.5f, 0.5f, 1) * NumericsMatrix4x4.CreateTranslation(0.5f, 0.5f, 0),
        "_TerrainEngineBendTree" => NumericsMatrix4x4.CreateRotationZ(0.08f * MathF.Sin(_time)),
        "unity_BillboardToWorld" or "unity_WorldToBillboard" => NumericsMatrix4x4.Identity,
        "_Object2World" or "_World2Object" or "unity_ObjectToWorld" or "unity_WorldToObject" => NumericsMatrix4x4.Identity,
        _ => null
    };

    public NumericsVector4 ResolveVector(string name, int arraySize, int element)
    {
        if (_draw.TryGetVector(name, arraySize, element, out var perDraw))
        {
            return perDraw;
        }
        if (name is "unity_InstanceID" or "unity_BaseInstanceID")
        {
            return NumericsVector4.Zero;
        }
        if (name == "unity_InstanceCount")
        {
            return NumericsVector4.UnitX;
        }
        bool wasUnwrapped = InstancedParameterUnwrapper.TryUnwrapInstancedParameterName(name, out string canonicalName, out _);
        if (wasUnwrapped && !ReferenceEquals(canonicalName, name))
        {
            if (_draw.TryGetVector(canonicalName, 1, 0, out var instPerDraw))
            {
                return instPerDraw;
            }
            if (_scene.Values.TryGetValue(canonicalName, out var instSceneValue))
            {
                return instSceneValue;
            }
            return ResolveVector(canonicalName, 1, 0);
        }
        if (_provider == null && _scene.UniversalPipeline)
        {
            if (arraySize != 1)
            {
                return ResolveArrayVector(name, canonicalName, arraySize, element);
            }
            if (_scene.Values.TryGetValue(name, out var universalProperty))
            {
                return universalProperty;
            }
            if (ResolveUniversalVector(name, _scene, _draw, _light, _view, _projection, _safeWidth, _safeHeight, _time, _isLinear) is { } universal)
            {
                return universal;
            }
        }
        if (TryVertexLight(name, arraySize, element, _scene.Lights, _view, _isForwardBase, out var vertexLight) ||
            TryTerrainImposterLight(name, arraySize, element, _scene.Lights, out vertexLight))
        {
            return vertexLight;
        }
        if (arraySize != 1)
        {
            return ResolveArrayVector(name, canonicalName, arraySize, element);
        }
        if (_scene.NoiseSettings is { } noise && name is "_GrainOffsetScale" or "_ScratchOffsetScale" or "_Intensity")
        {
            return noise.GetValue(name, _time, _safeWidth, _scene.Textures);
        }
        if (_scene.Values.TryGetValue(name, out var property))
        {
            return property;
        }
        if (TryResolveTextureCompanionUniform(name, out var companionValue))
        {
            return companionValue;
        }
        if (_provider != null && _provider.Kind != RenderPipelineKind.BuiltIn &&
            _provider.TryResolveVector(name, arraySize, element, _uniformCtx, out var srpVector))
        {
            return srpVector;
        }
        if (ResolveBuiltInVector(name) is { } builtInVector)
        {
            return builtInVector;
        }
        if (TryResolveBuiltInFoliageOrBillboardGlobal(name, _time, out var foliageVector))
        {
            return foliageVector;
        }
        if (_provider == null && _scene.UniversalPipeline)
        {
            RecordUnresolvedConstant(ShaderResourceIncompatibilityKind.MissingConstantBuffer, name, $"Universal vector uniform '{name}' had no provider or scene value.");
            return NumericsVector4.Zero;
        }
        if (_provider != null && _provider.TryResolveVector(name, arraySize, element, _uniformCtx, out var fallbackVector))
        {
            return fallbackVector;
        }
        if (_provider?.Kind == RenderPipelineKind.Urp)
        {
            RecordUnresolvedConstant(ShaderResourceIncompatibilityKind.MissingConstantBuffer, name, $"URP vector uniform '{name}' resolved to zero default.");
            return NumericsVector4.Zero;
        }
        if (_allowSoft)
        {
            RecordUnresolvedConstant(ShaderResourceIncompatibilityKind.MissingConstantBuffer, name, $"Vector uniform '{name}' fell back to soft default.");
            return SoftUniformDefaults.ResolveVector(name, _uniformCtx);
        }
        if (CustomShaderRules.IsUnsetCustomGlobal(_buffer.Name, name, _provider, _draw.Pass.LightMode))
        {
            RecordUnresolvedConstant(ShaderResourceIncompatibilityKind.MissingConstantBuffer, name, $"Custom global vector '{name}' is unset in '{_buffer.Name}'.");
            return default;
        }
        throw MissingValue(name);
    }

    private NumericsVector4 ResolveArrayVector(string name, string canonicalName, int arraySize, int element)
    {
        if (TryResolveBuiltInFoliageOrBillboardGlobal(name, _time, out var foliageArrayVector))
        {
            return foliageArrayVector;
        }
        if (_provider != null && _provider.TryResolveVector(name, arraySize, element, _uniformCtx, out var providerArrayVector))
        {
            return providerArrayVector;
        }
        if (_draw.TryGetVector(canonicalName, 1, 0, out var instArrayDraw))
        {
            return instArrayDraw;
        }
        if (_scene.Values.TryGetValue(canonicalName, out var instArrayValue))
        {
            return instArrayValue;
        }
        if (canonicalName is "unity_WorldTransformParams" or "unity_LightmapST" or "unity_DynamicLightmapST"
            or "unity_RenderingLayer" or "unity_SpecCube0_HDR" or "unity_SpecCube0_BoxMin" or "unity_SpecCube0_BoxMax"
            or "unity_SpecCube0_ProbePosition" or "unity_SpecCube0_Rotation"
            or "unity_SHAr" or "unity_SHAg" or "unity_SHAb" or "unity_SHBr" or "unity_SHBg" or "unity_SHBb" or "unity_SHC"
            or "unity_ProbesOcclusion" or "unity_OcclusionMaskSelector" or "unity_LightData" or "unity_LODFade")
        {
            return ResolveVector(canonicalName, 1, 0);
        }
        if (_allowSoft)
        {
            return SoftUniformDefaults.ResolveVector(name, _uniformCtx);
        }
        if (CustomShaderRules.IsUnsetCustomGlobal(_buffer.Name, name, _provider, _draw.Pass.LightMode))
        {
            return default;
        }
        throw MissingValue(name);
    }

    private bool TryResolveTextureCompanionUniform(string name, out NumericsVector4 value)
    {
        if (name.EndsWith("_TexelSize", StringComparison.Ordinal))
        {
            string slot = InstancedParameterUnwrapper.StripSuffixCached(name, "_TexelSize".Length);
            string textureName = _draw.TextureSource(slot);
            if (_draw.Inputs?.TryGetValue(slot, out var target) == true)
            {
                value = new NumericsVector4(1f / target.Size, 1f / target.Height, target.Size, target.Height);
                return true;
            }
            if (_captures.Contains(textureName))
            {
                value = new NumericsVector4(1f / _safeWidth, 1f / _safeHeight, _safeWidth, _safeHeight);
                return true;
            }
            var resources = _scene.CameraTextures.Contains(textureName) || ImageEffectPreview.ProvidesTexture(_scene.ImageEffect, textureName)
                ? _cameraTextures : _scene.Textures;
            if (resources != null && resources.TryGetValue(textureName, out var texture))
            {
                value = new NumericsVector4(1f / texture.Width, 1f / texture.Height, texture.Width, texture.Height);
                return true;
            }
        }
        if (name.EndsWith("_ST", StringComparison.Ordinal))
        {
            string baseName = InstancedParameterUnwrapper.StripSuffixCached(name, 3);
            if (_scene.CameraTextures.Contains(baseName) || _scene.Textures.ContainsKey(baseName) || _captures.Contains(baseName))
            {
                value = new NumericsVector4(1, 1, 0, 0);
                return true;
            }
        }
        if (name.EndsWith("_HDR", StringComparison.Ordinal))
        {
            string baseName = InstancedParameterUnwrapper.StripSuffixCached(name, 4);
            if (_scene.Values.TryGetValue(name, out var explicitHdr))
            {
                value = explicitHdr;
                return true;
            }
            if (_scene.Textures.TryGetValue(baseName, out var hdrTex))
            {
                bool isBuiltIn = (_provider?.Kind ?? (_scene.UniversalPipeline ? RenderPipelineKind.Urp : RenderPipelineKind.BuiltIn)) == RenderPipelineKind.BuiltIn;
                value = ComputeTextureHdrDecodeParams(hdrTex, _isLinear, isBuiltIn);
                return true;
            }
        }
        value = default;
        return false;
    }

    private NumericsVector4? ResolveBuiltInVector(string name)
    {
        var (near, far) = D3D11ShaderPreviewRenderer.ResolveProjectionNearFar(in _projection);
        bool isReversedZ = D3D11ShaderPreviewRenderer.IsReversedZProjection(in _projection);
        const float detailDistanceSquared = 100 * 100;
        return name switch
        {
            "_WorldSpaceCameraPos" => new NumericsVector4(_eye, 1),
            "CameraFoward" when _volumetric => new NumericsVector4(-_view.M13, -_view.M23, -_view.M33, 0),
            "_CameraWS" when _scene.ImageEffect == ImageEffectPass.GlobalFog => new NumericsVector4(_eye, 1),
            "_HeightParams" when _scene.ImageEffect == ImageEffectPass.GlobalFog =>
                new NumericsVector4(1, _eye.Y - 1, _eye.Y <= 1 ? 1 : 0, 1),
            "_SunPosition" when _scene.ImageEffect == ImageEffectPass.SunShafts => ImageEffectPreview.SunPosition(_view, _projection, _time),
            "_SunColor" when _scene.ImageEffect == ImageEffectPass.SunShafts => ImageEffectPreview.SunPosition(_view, _projection, _time).Z >= 0
                ? new NumericsVector4(1.15f) : NumericsVector4.Zero,
            "_CurveParams" when _scene.ImageEffect == ImageEffectPass.DepthOfField => ImageEffectPreview.DepthOfFieldCurve(_view),
            "_Screen" when _draw.PointPass == ShaderPreviewPointPass.Draw => new NumericsVector4(1f / _safeWidth, 1f / _safeHeight, 2, 0),
            "_AM_OBJECT_ID" when _motion.HasValue => new NumericsVector4(1f / 255, 0, 0, 0),
            "_AM_MOTION_SCALE" when _motion is { } frame => new NumericsVector4(frame.Scale, 0, 0, 0),
            "_AM_MIN_VELOCITY" when _motion.HasValue => new NumericsVector4(MotionPreview.MinVelocity, 0, 0, 0),
            "_AM_MAX_VELOCITY" when _motion.HasValue => new NumericsVector4(MotionPreview.MaxVelocity, 0, 0, 0),
            "_AM_RCP_TOTAL_VELOCITY" when _motion.HasValue => new NumericsVector4(1f / (MotionPreview.MaxVelocity - MotionPreview.MinVelocity), 0, 0, 0),
            "_AM_BONE_TEXEL_SIZE" when _scene.ImageEffect == ImageEffectPass.SkinDeformation => BoneTexelSize(),
            "_AM_BONE_TEXEL_HALFSIZE" when _scene.ImageEffect == ImageEffectPass.SkinDeformation => BoneTexelSize() * 0.5f,
            "_ScreenParams" => new NumericsVector4(_safeWidth, _draw.Output?.Height ?? _safeHeight, 1f + 1f / _safeWidth,
                1f + 1f / (_draw.Output?.Height ?? _safeHeight)),
            "_ClipRange" or "_ClipRange0" or "_ClipRange1" or "_ClipRange2" or "_ClipRange3" => new NumericsVector4(0, 0, 1, 1),
            "_ClipArgs0" or "_ClipArgs1" or "_ClipArgs2" or "_ClipArgs3" => new NumericsVector4(16, 16, 0, 1),
            "_ClipSharpness" => new NumericsVector4(16, 16, 0, 0),
            "_ClipRect" => TextMeshProShaderPreview.DefaultUnclippedRect,
            "_UIMaskSoftnessX" or "_UIMaskSoftnessY" or "_UIVertexColorAlwaysGammaSpace" => NumericsVector4.Zero,
            "_TextureSampleAdd" => _scene.Textures.TryGetValue("_MainTex", out var main) && main.Format == PreviewTextureFormat.A8Unorm
                ? new NumericsVector4(1, 1, 1, 0) : NumericsVector4.Zero,
            "_UndoOutputSRGB" when _scene.ImageEffect == ImageEffectPass.RenderTargetDisplay => NumericsVector4.Zero,
            "_Phase" when _scene.ImageEffect == ImageEffectPass.PostProcessingGrain =>
                new NumericsVector4(_scene.ShaderName == PostProcessingV2Preview.GrainBaker ? _time % 10 : _time / 20f),
            "_BOHUserSettingsColors" when _scene.SerializedShader => new NumericsVector4(1, 1, 0, 1),
            "_ProjInfo" when _scene.ImageEffect == ImageEffectPass.ScreenSpaceReflection => ScreenSpaceReflectionPreview.ProjectionInfo(_projection, ShaderPreviewService.RenderSize),
            "_PixelsPerMeterAtOneMeter" when _scene.ImageEffect == ImageEffectPass.ScreenSpaceReflection =>
                new NumericsVector4(-ShaderPreviewService.RenderSize * _projection.M22 / 2f),
            "_Level" when _scene.ShaderName == "Hidden/CubeBlend" => NumericsVector4.Zero,
            "_BoxMin" when _scene.Geometry == ShaderPreviewGeometry.Volume => new NumericsVector4(-1.0102f, -1.0102f, -1.0102f, 0),
            "_BoxMax" when _scene.Geometry == ShaderPreviewGeometry.Volume => new NumericsVector4(1.0102f, 1.0102f, 1.0102f, 0),
            "_Color" when _scene.Geometry == ShaderPreviewGeometry.Volume => new NumericsVector4(0.5f, 0.6f, 0.7f, 1),
            "_Visibility" when _scene.Geometry == ShaderPreviewGeometry.Volume => new NumericsVector4(5, 0, 0, 0),
            "_WaveScale4" => WaveScale(),
            "_WaveOffset" => WaveOffset(),
            "_HalfOverCutoff" => new NumericsVector4(0.5f / MathF.Max(_scene.Values.TryGetValue("_Cutoff", out var cutoffVal) ? cutoffVal.X : 0.5f, 1e-4f)),
            "_Wind" => new NumericsVector4(0.09f, 0, 0.04f, 0.4f),
            "_SquashAmount" => NumericsVector4.One,
            "_SquashPlaneNormal" => new NumericsVector4(0, 1, 0, 0),
            "_TreeInstanceColor" or "_TreeInstanceScale" or "_WavingTint" => NumericsVector4.One,
            "_TranslucencyColor" or "_VertexLitTranslucencyColor" => new NumericsVector4(0.7f, 0.8f, 0.65f, 1),
            "_TranslucencyViewDependency" => new NumericsVector4(0.7f, 0, 0, 0),
            "_CameraPosition" => new NumericsVector4(_eye, 1f / detailDistanceSquared),
            "_CameraRight" or "_TreeBillboardCameraRight" => new NumericsVector4(_view.M11, _view.M21, _view.M31, 0),
            "_CameraUp" or "_TreeBillboardCameraUp" => new NumericsVector4(_view.M12, _view.M22, _view.M32, 0),
            "_TreeBillboardCameraFront" => new NumericsVector4(_view.M13, _view.M23, _view.M33, 0),
            "_TreeBillboardCameraPos" => new NumericsVector4(_eye, MathF.Abs(_view.M23)),
            "_TreeBillboardDistances" => new NumericsVector4(detailDistanceSquared, 0, 0, 0),
            "_WaveAndDistance" => new NumericsVector4(_time * 0.45f, 1, 0.22f, detailDistanceSquared),
            "_ProjectionParams" => new NumericsVector4(_lighting != null ? -1 : 1, near, far, 1f / MathF.Max(far, 1e-5f)),
            "_ZBufferParams" => isReversedZ || _scene.SerializedShader
                ? D3D11ShaderPreviewRenderer.ReversedDepthParameters(near, far)
                : DepthParameters(near, far),
            "unity_OrthoParams" when _lighting != null => PipelineUniformContext.OrthographicParameters(_projection),
            "unity_LightmapFade" or "unity_ShadowFadeCenterAndType" when _lighting != null => NumericsVector4.Zero,
            "_LightSplitsNear" when _scene.SerializedShader && _scene.LightingPass == BuiltInLightingPass.CollectShadows => new(near, far, far, far),
            "_LightSplitsFar" when _scene.SerializedShader && _scene.LightingPass == BuiltInLightingPass.CollectShadows => new(far, 0, 0, 0),
            "_LightShadowData" when _lighting != null => new NumericsVector4(0.25f, 0, 0.25f, -3),
            "_LightAsQuad" when _lighting != null => new NumericsVector4(1, 0, 0, 0),
            "_LightDir" when _lighting != null => new NumericsVector4(-_light.Direction, 0),
            "_LightColor" when _lighting != null => new NumericsVector4(_light.Color, 1),
            "_Time" => new NumericsVector4(_time / 20, _time, _time * 2, _time * 3),
            "_TimeEditor" when _scene.SerializedShader => NumericsVector4.Zero,
            "_SinTime" => new NumericsVector4(MathF.Sin(_time / 8), MathF.Sin(_time / 4), MathF.Sin(_time / 2), MathF.Sin(_time)),
            "_CosTime" => new NumericsVector4(MathF.Cos(_time / 8), MathF.Cos(_time / 4), MathF.Cos(_time / 2), MathF.Cos(_time)),
            "unity_DeltaTime" => _deltaTime > 0 ? new NumericsVector4(_deltaTime, 1 / _deltaTime, _deltaTime, 1 / _deltaTime) : NumericsVector4.Zero,
            "_WorldSpaceLightPos0" => new NumericsVector4(_light.Direction, 0),
            "_LightColor0" => new NumericsVector4(_light.Color, 1),
            "unity_ColorSpaceLuminance" => _isLinear
                ? new NumericsVector4(0.2126729f, 0.7151522f, 0.0721750f, 0f)
                : new NumericsVector4(0.22f, 0.707f, 0.071f, 0f),
            "unity_ColorSpaceDielectricSpec" => _isLinear
                ? new NumericsVector4(0.04f, 0.04f, 0.04f, 0.96f)
                : new NumericsVector4(0.2209163f, 0.2209163f, 0.2209163f, 0.7790837f),
            "unity_ColorSpaceDouble" => _isLinear
                ? new NumericsVector4(4.5947938f, 4.5947938f, 4.5947938f, 2.0f)
                : new NumericsVector4(2f),
            "unity_ColorSpaceGrey" => _isLinear
                ? new NumericsVector4(0.214041144f, 0.214041144f, 0.214041144f, 0.5f)
                : new NumericsVector4(0.5f, 0.5f, 0.5f, 0.5f),
            "unity_WorldTransformParams" => new NumericsVector4(0f, 0f, 0f, UrpRenderPipelineProvider.ComputeWorldTransformSign(_draw.Matrices)),
            "unity_FogParams" => new NumericsVector4(0f, 0f, 0f, 1f),
            "unity_SHAr" => _isLinear
                ? UrpRenderPipelineProvider.ComputeHemisphereSh(_scene.AmbientLinear, _light).ShAr
                : new NumericsVector4(0, 0, 0, _scene.AmbientLinear.X),
            "unity_SHAg" => _isLinear
                ? UrpRenderPipelineProvider.ComputeHemisphereSh(_scene.AmbientLinear, _light).ShAg
                : new NumericsVector4(0, 0, 0, _scene.AmbientLinear.Y),
            "unity_SHAb" => _isLinear
                ? UrpRenderPipelineProvider.ComputeHemisphereSh(_scene.AmbientLinear, _light).ShAb
                : new NumericsVector4(0, 0, 0, _scene.AmbientLinear.Z),
            "unity_SHBr" or "unity_SHBg" or "unity_SHBb" or "unity_SHC" => NumericsVector4.Zero,
            "unity_OcclusionMaskSelector" => new NumericsVector4(1, 0, 0, 0),
            "unity_ProbesOcclusion" => NumericsVector4.One,
            "unity_ProbeVolumeParams" or "unity_ProbeVolumeMin" => NumericsVector4.Zero,
            "unity_ProbeVolumeSizeInv" => NumericsVector4.One,
            "unity_VertexLightParams" => new NumericsVector4(_scene.Lights.Count, 0, 0, 0),
            "glstate_lightmodel_ambient" or "UNITY_LIGHTMODEL_AMBIENT" => _isLinear
                ? new NumericsVector4(_scene.AmbientLinear, 1f)
                : new NumericsVector4(ToGamma(_scene.AmbientLinear), 1f),
            "unity_AmbientSky" => _isLinear
                ? new NumericsVector4(UrpRenderPipelineProvider.ComputeAmbientSky(_scene.AmbientLinear), 1f)
                : new NumericsVector4(ToGamma(_scene.AmbientLinear), 1f),
            "unity_AmbientEquator" => _isLinear
                ? new NumericsVector4(UrpRenderPipelineProvider.ComputeAmbientEquator(_scene.AmbientLinear), 1f)
                : new NumericsVector4(ToGamma(_scene.AmbientLinear), 1f),
            "unity_AmbientGround" => _isLinear
                ? new NumericsVector4(UrpRenderPipelineProvider.ComputeAmbientGround(_scene.AmbientLinear), 1f)
                : new NumericsVector4(ToGamma(_scene.AmbientLinear), 1f),
            "unity_SpecCube0_HDR" or "unity_SpecCube1_HDR" => ResolveSpecCubeHdr(name),
            "unity_SpecCube0_ProbePosition" or "unity_SpecCube1_ProbePosition" => NumericsVector4.Zero,
            "unity_SpecCube0_BoxMin" or "unity_SpecCube1_BoxMin" => new NumericsVector4(-1, -1, -1, 1),
            "unity_SpecCube0_BoxMax" or "unity_SpecCube1_BoxMax" => new NumericsVector4(1, 1, 1, 1),
            "unity_SpecCube0_Rotation" or "unity_SpecCube0_ProbeRotation" or "unity_SpecCube1_Rotation" or "unity_SpecCube1_ProbeRotation" => NumericsVector4.UnitW,
            "unity_LODFade" => new NumericsVector4(1f, 16f, 0f, 0f),
            _ => null
        };
    }

    private NumericsVector4 ResolveSpecCubeHdr(string name)
    {
        if (_scene.Values.TryGetValue(name, out var explicitHdr))
        {
            return explicitHdr;
        }
        bool isBuiltIn = (_provider?.Kind ?? (_scene.UniversalPipeline ? RenderPipelineKind.Urp : RenderPipelineKind.BuiltIn)) == RenderPipelineKind.BuiltIn;
        string texName = name.StartsWith("unity_SpecCube1", StringComparison.Ordinal) ? "unity_SpecCube1" : "unity_SpecCube0";
        if (_scene.Textures.TryGetValue(texName, out var tex))
        {
            return ComputeTextureHdrDecodeParams(tex, _isLinear, isBuiltIn);
        }
        if (isBuiltIn)
        {
            return BuiltInRenderPipelineProvider.ComputeLightmapDecodeInstructions(isRgbM: true, _isLinear);
        }
        return _isLinear ? new NumericsVector4(1f, 1f, 0f, 0f) : new NumericsVector4(5f, 1f, 0f, 0f);
    }

    private static NumericsVector4 ComputeTextureHdrDecodeParams(ShaderPreviewTexture texture, bool isLinear, bool isBuiltIn)
    {
        if (texture.Format is PreviewTextureFormat.Rgba16Float or PreviewTextureFormat.R32Float or PreviewTextureFormat.Rg16Float)
        {
            return new NumericsVector4(1f, 1f, 0f, 0f);
        }
        if (isBuiltIn)
        {
            return BuiltInRenderPipelineProvider.ComputeLightmapDecodeInstructions(isRgbM: true, isLinear);
        }
        return isLinear ? new NumericsVector4(1f, 1f, 0f, 0f) : new NumericsVector4(5f, 1f, 0f, 0f);
    }

    private NumericsVector4 BoneTexelSize()
    {
        var texture = _cameraTextures![MotionPreview.BoneTexture];
        return new NumericsVector4(1f / texture.Width, 1f / texture.Height, texture.Width, texture.Height);
    }

    private NumericsVector4 WaveScale()
    {
        float scale = _scene.Values.TryGetValue("_WaveScale", out var ws) ? ws.X : 0.1f;
        return new NumericsVector4(scale, scale, scale * 0.4f, scale * 0.45f);
    }

    private NumericsVector4 WaveOffset()
    {
        var speed = _scene.Values.TryGetValue("WaveSpeed", out var sp) ? sp : NumericsVector4.Zero;
        var movement = speed * WaveScale() * (_time / 20);
        return new NumericsVector4(movement.X % 1, movement.Y % 1, movement.Z % 1, movement.W % 1);
    }

    private static bool TryResolveBuiltInFoliageOrBillboardGlobal(string name, float time, out NumericsVector4 value)
    {
        switch (name)
        {
            case "_ST_WindVector":
                value = new NumericsVector4(1f, 0f, 0f, 0f);
                return true;
            case "_ST_WindBranchAnchor":
                value = new NumericsVector4(0f, 1f, 0f, 1f);
                return true;
            case "_ST_WindGlobal":
                value = new NumericsVector4(time * 0.25f, 0f, 0f, 0f);
                return true;
            case "unity_BillboardNormal":
                value = new NumericsVector4(0f, 0f, 1f, 0f);
                return true;
            case "unity_BillboardTangent":
                value = new NumericsVector4(1f, 0f, 0f, 0f);
                return true;
            case "unity_BillboardInfo":
                value = new NumericsVector4(1f, 1f, 1f, 0f);
                return true;
            case "unity_BillboardSize":
                value = new NumericsVector4(1f, 1f, 0f, 0f);
                return true;
            case "unity_BillboardImageTexCoords":
                value = new NumericsVector4(0f, 0f, 1f, 1f);
                return true;
            case "unity_BillboardCameraParams":
                value = NumericsVector4.Zero;
                return true;
        }

        if (name.StartsWith("_ST_Wind", StringComparison.Ordinal) ||
            name.StartsWith("_SpeedTree", StringComparison.Ordinal) ||
            name.StartsWith("unity_Billboard", StringComparison.Ordinal) ||
            name.StartsWith("_Billboard", StringComparison.Ordinal) ||
            name.StartsWith("_Wind", StringComparison.Ordinal) ||
            name.StartsWith("_Shake", StringComparison.Ordinal) ||
            name.StartsWith("_HueVariation", StringComparison.Ordinal))
        {
            value = NumericsVector4.Zero;
            return true;
        }

        if (name.StartsWith("_TreeInstance", StringComparison.Ordinal))
        {
            value = NumericsVector4.One;
            return true;
        }

        value = default;
        return false;
    }

    private static NumericsMatrix4x4 ResolveUniversalMatrix(
        string name,
        int arraySize,
        NumericsMatrix4x4 model,
        NumericsMatrix4x4 view,
        NumericsMatrix4x4 projection)
    {
        if (arraySize != 1)
        {
            return default;
        }

        var viewProjection = view * projection;
        return name switch
        {
            "unity_MatrixV" or "_ViewMatrix" => view,
            "glstate_matrix_modelview0" or "unity_MatrixMV" => model * view,
            "glstate_matrix_transpose_modelview0" or "unity_MatrixT_MV" => NumericsMatrix4x4.Transpose(model * view),
            "glstate_matrix_invtrans_modelview0" or "unity_MatrixITMV" => NumericsMatrix4x4.Transpose(Inverse(model * view)),
            "unity_WorldToCamera" => view * NumericsMatrix4x4.CreateScale(1f, 1f, -1f),
            "unity_MatrixInvV" or "_InvViewMatrix" => Inverse(view),
            "unity_CameraToWorld" => NumericsMatrix4x4.CreateScale(1f, 1f, -1f) * Inverse(view),
            "unity_MatrixP" or "glstate_matrix_projection" or "unity_CameraProjection" or "_ProjMatrix" => projection,
            "unity_MatrixInvP" or "unity_CameraInvProjection" or "_InvProjMatrix" => Inverse(projection),
            "glstate_matrix_mvp" or "unity_MatrixMVP" => model * viewProjection,
            "unity_MatrixVP" or "_ViewProjMatrix" or "_NonJitteredViewProjMatrix" or "_PrevViewProjMatrix" => viewProjection,
            "unity_MatrixInvVP" or "_InvViewProjMatrix" => Inverse(viewProjection),
            _ => NumericsMatrix4x4.Identity
        };
    }

    private static NumericsVector4? ResolveUniversalVector(
        string name, ShaderPreviewScene scene, ShaderPreviewDraw draw,
        ShaderPreviewLight light, NumericsMatrix4x4 view, in NumericsMatrix4x4 projection, int width, int height, float time,
        bool isLinear = true)
    {
        int safeWidth = Math.Max(1, width);
        int safeHeight = Math.Max(1, draw.Output?.Height ?? height);
        int additionalCount = Math.Max(0, scene.Lights.Count - 1);
        var (projNear, projFar) = D3D11ShaderPreviewRenderer.ResolveProjectionNearFar(in projection);
        bool isReversedZ = D3D11ShaderPreviewRenderer.IsReversedZProjection(in projection);
        return name switch
        {
            "_MainLightPosition" => new NumericsVector4(light.Direction, 0),
            "_MainLightColor" => new NumericsVector4(light.Color, 1),
            "_MainLightOcclusionProbes" or "_MainLightOcclusionProbesChannel" => UrpRenderPipelineProvider.DefaultOcclusionProbeChannel,
            "_ShadowBias" => new NumericsVector4(-0.005f, -0.05f, 0f, 0f),
            "_LightDirection" or "_LightPosition" => new NumericsVector4(light.Direction, 0f),
            "_MainLightShadowParams" => NumericsVector4.Zero,
            "_AmbientOcclusionParam" => NumericsVector4.Zero,
            "_FPParams0" => additionalCount > 0 ? new NumericsVector4(0f, 0f, 0f, additionalCount) : NumericsVector4.Zero,
            "_FPParams1" => additionalCount > 0 ? new NumericsVector4(0f, 0f, 1f, 0f) : NumericsVector4.Zero,
            "_FPParams2" => additionalCount > 0 ? new NumericsVector4(1f, 1f, 0f, 0f) : NumericsVector4.Zero,
            "unity_LightData" => new NumericsVector4(0, additionalCount, 1, 0),
            "_AdditionalLightsCount" => new NumericsVector4(additionalCount, 0, 0, 0),
            "_GlossyEnvironmentColor" or "glossyEnvironmentColor" => isLinear
                ? new NumericsVector4(scene.AmbientLinear, 1)
                : new NumericsVector4(ToGamma(scene.AmbientLinear), 1),
            "_GlossyEnvironmentCubeMap_HDR" or "unity_SpecCube0_HDR" or "unity_SpecCube1_HDR"
                or "unity_Lightmap_HDR" or "unity_DynamicLightmap_HDR" =>
                scene.Values.TryGetValue(name, out var explicitHdr)
                    ? explicitHdr
                    : isLinear ? new NumericsVector4(1f, 1f, 0f, 0f) : new NumericsVector4(5f, 1f, 0f, 0f),
            "unity_SpecCube0_Rotation" or "unity_SpecCube0_ProbeRotation" or "unity_SpecCube1_Rotation" or "unity_SpecCube1_ProbeRotation" or "urp_ReflProbes_Rotation" => NumericsVector4.UnitW,
            "urp_ReflProbes_Count" => NumericsVector4.Zero,
            "_EnableProbeVolumes" => NumericsVector4.Zero,
            "_PoolDim_CellInMeters" or "_IndicesDim_IndexChunkSize" => NumericsVector4.One,
            "_Biases_CellInMinBrick_MinBrickSize" => new NumericsVector4(0f, 0f, 1f, 1f),
            "_Weight_MinLoadedCell" => new NumericsVector4(0f, 1f, 1f, 1f),
            "_MinCellPos_Noise" or "_LeakReductionParams" or "_MaxLoadedCell_FrameIndex" or "_SkyOcclusionParams" => NumericsVector4.Zero,
            "_NormalizationClamp_Padding12" => new NumericsVector4(1f, 0f, 0f, 0f),
            "_TimeParameters" => new NumericsVector4(time, MathF.Sin(time), MathF.Cos(time), 0),
            "_ScaledScreenParams" => new NumericsVector4(safeWidth, safeHeight, 1f + 1f / safeWidth, 1f + 1f / safeHeight),
            "_ScreenSize" => new NumericsVector4(safeWidth, safeHeight, 1f / safeWidth, 1f / safeHeight),
            "_ScreenCoordScaleBias" or "_ScaleBiasRt" or "_ScaleBias" => new NumericsVector4(1f, 1f, 0f, 0f),
            "_CameraDirection" => new NumericsVector4(-view.M13, -view.M23, -view.M33, 0f),
            "_RTHandleScale" => NumericsVector4.One,
            "unity_FogParams" => new NumericsVector4(0f, 0f, 0f, 1f),
            "unity_ColorSpaceDielectricSpec" => isLinear
                ? new NumericsVector4(0.04f, 0.04f, 0.04f, 0.96f)
                : new NumericsVector4(0.2209163f, 0.2209163f, 0.2209163f, 0.7790837f),
            "unity_ColorSpaceDouble" => isLinear
                ? new NumericsVector4(4.5947938f, 4.5947938f, 4.5947938f, 2.0f)
                : new NumericsVector4(2f),
            "unity_ColorSpaceGrey" => isLinear
                ? new NumericsVector4(0.214041144f, 0.214041144f, 0.214041144f, 0.5f)
                : new NumericsVector4(0.5f, 0.5f, 0.5f, 0.5f),
            "unity_ColorSpaceLuminance" => isLinear
                ? new NumericsVector4(0.2126729f, 0.7151522f, 0.0721750f, 0f)
                : new NumericsVector4(0.22f, 0.707f, 0.071f, 0f),
            "unity_AmbientSky" => isLinear
                ? new NumericsVector4(UrpRenderPipelineProvider.ComputeAmbientSky(scene.AmbientLinear), 1f)
                : new NumericsVector4(ToGamma(scene.AmbientLinear), 1f),
            "unity_AmbientEquator" => isLinear
                ? new NumericsVector4(UrpRenderPipelineProvider.ComputeAmbientEquator(scene.AmbientLinear), 1f)
                : new NumericsVector4(ToGamma(scene.AmbientLinear), 1f),
            "unity_AmbientGround" => isLinear
                ? new NumericsVector4(UrpRenderPipelineProvider.ComputeAmbientGround(scene.AmbientLinear), 1f)
                : new NumericsVector4(ToGamma(scene.AmbientLinear), 1f),
            "glstate_lightmodel_ambient" or "UNITY_LIGHTMODEL_AMBIENT" => isLinear
                ? new NumericsVector4(scene.AmbientLinear, 1f)
                : new NumericsVector4(ToGamma(scene.AmbientLinear), 1f),
            "unity_SHAr" => UrpRenderPipelineProvider.ComputeHemisphereSh(scene.AmbientLinear, light).ShAr,
            "unity_SHAg" => UrpRenderPipelineProvider.ComputeHemisphereSh(scene.AmbientLinear, light).ShAg,
            "unity_SHAb" => UrpRenderPipelineProvider.ComputeHemisphereSh(scene.AmbientLinear, light).ShAb,
            "unity_RenderingLayer" => new NumericsVector4(UrpRenderPipelineProvider.AllRenderingLayerBitsFloat, 0f, 0f, 0f),
            "_MainLightLayerMask" or "_DecalLayerMaskFromDecal" => new NumericsVector4(UrpRenderPipelineProvider.AllLightLayerMaskFloat, 0, 0, 0),
            "unity_WorldTransformParams" => new NumericsVector4(0f, 0f, 0f, UrpRenderPipelineProvider.ComputeWorldTransformSign(draw.Matrices)),
            "_ProjectionParams" => new NumericsVector4(-1f, projNear, projFar, 1f / MathF.Max(projFar, 1e-5f)),
            "_ZBufferParams" => isReversedZ
                ? D3D11ShaderPreviewRenderer.ReversedDepthParameters(projNear, projFar)
                : DepthParameters(projNear, projFar),
            _ => null
        };
    }

    internal static NumericsVector4 DepthParameters(float near, float far)
    {
        float x = 1f - far / near;
        float y = far / near;
        return new NumericsVector4(x, y, x / far, y / far);
    }

    private static NumericsMatrix4x4 FrustumCorners(NumericsMatrix4x4 view, NumericsMatrix4x4 projection)
    {
        const float far = ShaderPreviewCamera.Far;
        var right = new NumericsVector3(view.M11, view.M21, view.M31) * (far / projection.M11);
        var up = new NumericsVector3(view.M12, view.M22, view.M32) * (far / projection.M22);
        var forward = -new NumericsVector3(view.M13, view.M23, view.M33) * far;
        var topLeft = forward - right + up;
        var topRight = forward + right + up;
        var bottomRight = forward + right - up;
        var bottomLeft = forward - right - up;
        return new NumericsMatrix4x4(topLeft.X, topRight.X, bottomRight.X, bottomLeft.X,
            topLeft.Y, topRight.Y, bottomRight.Y, bottomLeft.Y,
            topLeft.Z, topRight.Z, bottomRight.Z, bottomLeft.Z, 0, 0, 0, 0);
    }

    private static bool TryTerrainImposterLight(string name, int arraySize, int element,
        IReadOnlyList<ShaderPreviewLight> lights, out NumericsVector4 value)
    {
        value = default;
        const string directions = "_TerrainTreeLightDirections";
        const string colors = "_TerrainTreeLightColors";
        bool direction = name.StartsWith(directions, StringComparison.Ordinal);
        if (!direction && !name.StartsWith(colors, StringComparison.Ordinal))
        {
            return false;
        }
        var suffix = name.AsSpan((direction ? directions : colors).Length);
        if (!(arraySize == 4 && suffix.IsEmpty) &&
            !(arraySize == 1 && int.TryParse(suffix, out element) && element is >= 0 and < 4))
        {
            return false;
        }
        if (element < lights.Count)
        {
            value = direction ? new NumericsVector4(lights[element].Direction, 0) : new NumericsVector4(lights[element].Color, 1);
        }
        return true;
    }

    private static bool TryVertexLight(string name, int count, int element, IReadOnlyList<ShaderPreviewLight> lights,
        NumericsMatrix4x4 view, bool isForwardBase, out NumericsVector4 value)
    {
        for (int i = 0; i < VertexLightUniforms.Length; i++)
        {
            string uniform = VertexLightUniforms[i];
            if (!name.StartsWith(uniform, StringComparison.Ordinal))
            {
                continue;
            }
            var suffix = name.AsSpan(uniform.Length);
            if (!(suffix.IsEmpty && count is > 1 and <= 8) &&
                !(count == 1 && int.TryParse(suffix, out element) && element is >= 0 and < 8))
            {
                break;
            }
            int lightIndex = isForwardBase ? element + 1 : element;
            if (lightIndex >= lights.Count)
            {
                value = NumericsVector4.Zero;
                return true;
            }
            ShaderPreviewLight light = lights[lightIndex];
            var viewDirection = NumericsVector3.TransformNormal(light.Direction, view);
            value = uniform switch
            {
                "unity_LightColor" => new NumericsVector4(light.Color, 1),
                "unity_LightPosition" => new NumericsVector4(viewDirection, 0),
                "unity_LightAtten" => new NumericsVector4(-1, 1, 0, 0),
                _ => NumericsVector4.Zero
            };
            return true;
        }
        value = default;
        return false;
    }

    private static NumericsVector3 ToGamma(NumericsVector3 value) =>
        new(MathF.Pow(value.X, 1 / 2.2f), MathF.Pow(value.Y, 1 / 2.2f), MathF.Pow(value.Z, 1 / 2.2f));

    private static NumericsMatrix4x4 Inverse(NumericsMatrix4x4 matrix) =>
        NumericsMatrix4x4.Invert(matrix, out var inverse) ? inverse
            : throw new InvalidOperationException("The shader-preview camera matrix is singular.");

    internal static NotSupportedException MissingValue(string name) =>
        new($"The shader requires '{name}', which is unavailable in this preview scene.");
}
