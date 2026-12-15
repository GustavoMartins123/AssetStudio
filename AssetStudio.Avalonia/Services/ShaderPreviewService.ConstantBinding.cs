using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsVector4 = System.Numerics.Vector4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;

namespace AssetStudio.Avalonia.Services;

internal static partial class ShaderPreviewService
{
    internal static byte[] BindConstants(ShaderPreviewScene scene, ShaderPreviewDraw draw, ShaderPreviewBuffer buffer,
        NumericsMatrix4x4 view, NumericsMatrix4x4 projection, NumericsVector3 eye, int size, IReadOnlySet<string> captures,
        float time, float deltaTime, BuiltInLightingPreview? lighting, IReadOnlyDictionary<string, ShaderPreviewTexture>? cameraTextures,
        MotionPreviewFrame? motion, NumericsMatrix4x4? billboardTransform, ShaderPreviewParameter? unusedVertexParameter) =>
        BindConstants(scene, draw, buffer, view, projection, eye, size, size, captures, time, deltaTime,
            lighting, cameraTextures, motion, billboardTransform, unusedVertexParameter);

    internal static byte[] BindConstants(ShaderPreviewScene scene, ShaderPreviewDraw draw, ShaderPreviewBuffer buffer,
        NumericsMatrix4x4 view, NumericsMatrix4x4 projection, NumericsVector3 eye, int width, int height, IReadOnlySet<string> captures,
        float time, float deltaTime, BuiltInLightingPreview? lighting, IReadOnlyDictionary<string, ShaderPreviewTexture>? cameraTextures,
        MotionPreviewFrame? motion, NumericsMatrix4x4? billboardTransform, ShaderPreviewParameter? unusedVertexParameter)
    {
        var data = new byte[(buffer.Size + 15) & ~15];
        BindConstantsInto(data, scene, draw, buffer, view, projection, eye, width, height, captures, time, deltaTime,
            lighting, cameraTextures, motion, billboardTransform, unusedVertexParameter);
        return data;
    }

    internal static void BindConstantsInto(Span<byte> destination, ShaderPreviewScene scene, ShaderPreviewDraw draw, ShaderPreviewBuffer buffer,
        NumericsMatrix4x4 view, NumericsMatrix4x4 projection, NumericsVector3 eye, int size, IReadOnlySet<string> captures,
        float time, float deltaTime, BuiltInLightingPreview? lighting, IReadOnlyDictionary<string, ShaderPreviewTexture>? cameraTextures,
        MotionPreviewFrame? motion, NumericsMatrix4x4? billboardTransform, ShaderPreviewParameter? unusedVertexParameter) =>
        BindConstantsInto(destination, scene, draw, buffer, view, projection, eye, size, size, captures, time, deltaTime,
            lighting, cameraTextures, motion, billboardTransform, unusedVertexParameter);

    private static readonly ConcurrentDictionary<string, (string CanonicalName, bool IsElement0, bool WasUnwrapped)> InstancedNameCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string> SuffixStripCache = new(StringComparer.Ordinal);
    private static readonly string[] VertexLightUniforms = ["unity_LightColor", "unity_LightPosition", "unity_LightAtten", "unity_SpotDirection"];

    private static string StripSuffixCached(string name, int suffixLength)
    {
        if (SuffixStripCache.TryGetValue(name, out string? cached))
        {
            return cached;
        }
        string stripped = name[..^suffixLength];
        if (SuffixStripCache.Count < 8192)
        {
            SuffixStripCache.TryAdd(name, stripped);
        }
        return stripped;
    }

    internal static bool TryUnwrapInstancedParameterName(string name, out string canonicalName, out bool isElement0)
    {
        ReadOnlySpan<char> span = name.AsSpan();
        int lastDot = span.LastIndexOf('.');
        bool hasArraySuffix = span.Length > 5 && span.EndsWith("Array", StringComparison.Ordinal);
        if (lastDot < 0 && !hasArraySuffix)
        {
            canonicalName = name;
            isElement0 = true;
            return false;
        }

        if (InstancedNameCache.TryGetValue(name, out var cached))
        {
            canonicalName = cached.CanonicalName;
            isElement0 = cached.IsElement0;
            return cached.WasUnwrapped;
        }

        isElement0 = true;
        bool unwrapped = false;
        if (lastDot >= 0 && lastDot < span.Length - 1)
        {
            ReadOnlySpan<char> prefix = span[..lastDot];
            int cursor = 0;
            while (cursor < prefix.Length)
            {
                int open = prefix[cursor..].IndexOf('[');
                if (open < 0)
                {
                    break;
                }
                open += cursor;
                int close = prefix[(open + 1)..].IndexOf(']');
                if (close < 0)
                {
                    break;
                }
                close += open + 1;
                if (int.TryParse(prefix.Slice(open + 1, close - open - 1), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int idx) && idx != 0)
                {
                    isElement0 = false;
                }
                cursor = close + 1;
            }
            span = span[(lastDot + 1)..];
            unwrapped = true;
        }

        bool result;
        if (span.Length > 5 && span.EndsWith("Array", StringComparison.Ordinal)
            && (span[0] == '_' || span.StartsWith("unity_", StringComparison.Ordinal)))
        {
            canonicalName = span[..^5].ToString();
            result = true;
        }
        else
        {
            canonicalName = unwrapped ? span.ToString() : name;
            result = unwrapped;
        }

        if (InstancedNameCache.Count < 8192)
        {
            InstancedNameCache.TryAdd(name, (canonicalName, isElement0, result));
        }
        return result;
    }

    private interface IConstantValueResolver
    {
        NumericsMatrix4x4 ResolveMatrix(string name, int arraySize, int element);
        NumericsVector4 ResolveVector(string name, int arraySize, int element);
    }

    private readonly struct ComputeConstantResolver(ShaderPreviewProgramOperation operation) : IConstantValueResolver
    {
        public NumericsMatrix4x4 ResolveMatrix(string name, int arraySize, int element) => throw MissingValue(name);
        public NumericsVector4 ResolveVector(string name, int arraySize, int element) =>
            operation.TryGetVector(name, arraySize, element, out var value) ? value : throw MissingValue(name);
    }

    private readonly struct DrawConstantResolver : IConstantValueResolver
    {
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

        public DrawConstantResolver(
            ShaderPreviewScene scene, ShaderPreviewDraw draw, ShaderPreviewBuffer buffer,
            NumericsMatrix4x4 view, NumericsMatrix4x4 projection, NumericsVector3 eye,
            int safeWidth, int safeHeight, IReadOnlySet<string> captures,
            float time, float deltaTime, BuiltInLightingPreview? lighting,
            IReadOnlyDictionary<string, ShaderPreviewTexture>? cameraTextures,
            MotionPreviewFrame? motion, NumericsMatrix4x4? billboardTransform,
            IRenderPipelineProvider? provider, bool allowSoft)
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
            _isLinear = scene.LinearColorSpace || scene.UniversalPipeline || scene.PipelineKind != RenderPipelineKind.BuiltIn;
            _uniformCtx = new PipelineUniformContext(scene, draw, view, projection, eye, safeWidth, time, deltaTime,
                lighting, motion, billboardTransform, safeHeight);
        }

        public NumericsMatrix4x4 ResolveMatrix(string name, int arraySize, int element)
        {
            bool wasUnwrapped = TryUnwrapInstancedParameterName(name, out string canonicalName, out bool isStructElement0);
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
                if ((arraySize != 1 || wasUnwrapped) && !isElement0)
                {
                    return NumericsMatrix4x4.Identity;
                }
                return ResolveUniversalMatrix(wasUnwrapped ? canonicalName : name, arraySize, _view, _projection);
            }
            if (arraySize != 1 || wasUnwrapped)
            {
                if (canonicalName is "_Object2World" or "_World2Object" or "unity_ObjectToWorld" or "unity_WorldToObject")
                {
                    return NumericsMatrix4x4.Identity;
                }
                if (canonicalName is "glstate_matrix_mvp" or "unity_MatrixMVP")
                {
                    return isElement0 ? _view * _projection : NumericsMatrix4x4.Identity;
                }
                if (canonicalName is "glstate_matrix_modelview0" or "unity_MatrixMV")
                {
                    return isElement0 ? _view : NumericsMatrix4x4.Identity;
                }
                if (canonicalName is "glstate_matrix_invtrans_modelview0" or "unity_MatrixITMV")
                {
                    return isElement0 ? NumericsMatrix4x4.Transpose(Inverse(_view)) : NumericsMatrix4x4.Identity;
                }
                if (name == "unity_WorldToShadow" && arraySize == 4 && _scene.LightingPass == BuiltInLightingPass.CollectShadows)
                {
                    // Only cascade zero is active in the preview.
                    return element == 0 ? _lighting!.WorldToShadow : default;
                }
                if (_volumetric && name == "hxVolumeMatrixOld" && arraySize == 10)
                {
                    // The directional preview has no local density volumes.
                    return default;
                }
                if (_provider != null && _provider.TryResolveMatrix(name, arraySize, element, _uniformCtx, out var providerArrayMatrix))
                {
                    return providerArrayMatrix;
                }
                if (_allowSoft)
                {
                    return SoftUniformDefaults.ResolveMatrix(name, _uniformCtx);
                }
                if (IsUnsetCustomGlobal(_buffer.Name, name, _provider, _draw.Pass.LightMode))
                {
                    return default;
                }
                throw MissingValue(name);
            }
            if (_provider != null && _provider.Kind != RenderPipelineKind.BuiltIn &&
                _provider.TryResolveMatrix(name, arraySize, element, _uniformCtx, out var srpMatrix))
            {
                return srpMatrix;
            }
            NumericsMatrix4x4? builtInMatrix = name switch
            {
                "glstate_matrix_mvp" or "unity_MatrixVP" when _billboardTransform.HasValue => _billboardTransform.Value,
                "unity_MatrixVP" when _scene.SerializedShader &&
                    (_draw.Geometry ?? _scene.Geometry) is ShaderPreviewGeometry.ScreenQuad or ShaderPreviewGeometry.UiElements =>
                    NumericsMatrix4x4.Identity,
                "glstate_matrix_mvp" when (_draw.Geometry ?? _scene.Geometry) == ShaderPreviewGeometry.ScreenQuad => NumericsMatrix4x4.Identity,
                "glstate_matrix_mvp" when _motion is { } frame => frame.Model * _view * _projection,
                "glstate_matrix_mvp" or "unity_MatrixMVP" or "unity_MatrixVP" => _view * _projection,
                "glstate_matrix_modelview0" or "unity_MatrixV" or "unity_MatrixMV" => _view,
                "glstate_matrix_projection" or "unity_MatrixP" => _projection,
                "glstate_matrix_invtrans_modelview0" or "unity_MatrixITMV" => NumericsMatrix4x4.Transpose(Inverse(_view)),
                "_CameraToWorld" or "unity_CameraToWorld" when _lighting != null => NumericsMatrix4x4.CreateScale(1, 1, -1) * Inverse(_view),
                "unity_MatrixInvV" or "_CameraToWorld" => Inverse(_view),
                "_WorldToCamera" or "unity_WorldToCamera" when _lighting != null => _view * NumericsMatrix4x4.CreateScale(1, 1, -1),
                "unity_CameraProjection" when _lighting != null => BuiltInLightingPreview.DepthProjection(_projection, _scene.SerializedShader),
                "_WorldToCameraMatrix" when _scene.ImageEffect == ImageEffectPass.ScreenSpaceReflection => _view,
                "_CameraToWorldMatrix" when _scene.ImageEffect == ImageEffectPass.ScreenSpaceReflection => Inverse(_view),
                "_ProjectToPixelMatrix" when _scene.ImageEffect == ImageEffectPass.ScreenSpaceReflection => ScreenSpaceReflectionPreview.ProjectToPixel(_projection, RenderSize),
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
                    when _scene.LightingPass == BuiltInLightingPass.CollectShadows => default,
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
            if (builtInMatrix.HasValue)
            {
                return builtInMatrix.Value;
            }
            if (_provider != null && _provider.TryResolveMatrix(name, arraySize, element, _uniformCtx, out var fallbackMatrix))
            {
                return fallbackMatrix;
            }
            if (_allowSoft)
            {
                return SoftUniformDefaults.ResolveMatrix(name, _uniformCtx);
            }
            if (IsUnsetCustomGlobal(_buffer.Name, name, _provider, _draw.Pass.LightMode))
            {
                return default;
            }
            throw MissingValue(name);
        }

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
            bool wasUnwrapped = TryUnwrapInstancedParameterName(name, out string canonicalName, out _);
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
                    return NumericsVector4.Zero;
                }
                if (_scene.Values.TryGetValue(name, out var universalProperty))
                {
                    return universalProperty;
                }
                if (ResolveUniversalVector(name, _scene, _draw, _light, _view, _safeWidth, _safeHeight, _time) is { } universal)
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
                if (IsUnsetCustomGlobal(_buffer.Name, name, _provider, _draw.Pass.LightMode))
                {
                    return default;
                }
                throw MissingValue(name);
            }
            if (_scene.NoiseSettings is { } noise && name is "_GrainOffsetScale" or "_ScratchOffsetScale" or "_Intensity")
            {
                return noise.GetValue(name, _time, _safeWidth, _scene.Textures);
            }
            if (_scene.Values.TryGetValue(name, out var property))
            {
                return property;
            }
            if (name.EndsWith("_TexelSize", StringComparison.Ordinal))
            {
                string slot = StripSuffixCached(name, "_TexelSize".Length);
                string textureName = _draw.TextureSource(slot);
                if (_draw.Inputs?.TryGetValue(slot, out var target) == true)
                {
                    return new NumericsVector4(1f / target.Size, 1f / target.Height, target.Size, target.Height);
                }
                if (_captures.Contains(textureName))
                {
                    return new NumericsVector4(1f / _safeWidth, 1f / _safeHeight, _safeWidth, _safeHeight);
                }
                var resources = _scene.CameraTextures.Contains(textureName) || ImageEffectPreview.ProvidesTexture(_scene.ImageEffect, textureName)
                    ? _cameraTextures : _scene.Textures;
                if (resources != null && resources.TryGetValue(textureName, out var texture))
                {
                    return new NumericsVector4(1f / texture.Width, 1f / texture.Height, texture.Width, texture.Height);
                }
            }
            if (name.EndsWith("_ST", StringComparison.Ordinal))
            {
                string baseName = StripSuffixCached(name, 3);
                if (_scene.CameraTextures.Contains(baseName) || _scene.Textures.ContainsKey(baseName) || _captures.Contains(baseName))
                {
                    // Targets or pipeline-provided textures without explicit material tiling default to identity UVs.
                    return new NumericsVector4(1, 1, 0, 0);
                }
            }
            if (name.EndsWith("_HDR", StringComparison.Ordinal))
            {
                string baseName = StripSuffixCached(name, 4);
                if (_scene.Textures.ContainsKey(baseName))
                {
                    // The preview samples unencoded LDR color or linear BC6H.
                    return new NumericsVector4(1, 1, 0, 0);
                }
            }
            if (_provider != null && _provider.Kind != RenderPipelineKind.BuiltIn &&
                _provider.TryResolveVector(name, arraySize, element, _uniformCtx, out var srpVector))
            {
                return srpVector;
            }
            float near = ShaderPreviewCamera.Near, far = ShaderPreviewCamera.Far;
            const float detailDistanceSquared = 100 * 100;
            NumericsVector4? builtInVector = name switch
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
                // BOHColorCorrection sets (1 / gamma, contrast, color-blind shift, brightness).
                "_BOHUserSettingsColors" when _scene.SerializedShader => new NumericsVector4(1, 1, 0, 1),
                "_ProjInfo" when _scene.ImageEffect == ImageEffectPass.ScreenSpaceReflection => ScreenSpaceReflectionPreview.ProjectionInfo(_projection, RenderSize),
                "_PixelsPerMeterAtOneMeter" when _scene.ImageEffect == ImageEffectPass.ScreenSpaceReflection =>
                    new NumericsVector4(-RenderSize * _projection.M22 / 2f),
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
                "_ProjectionParams" => new NumericsVector4(_lighting != null ? -1 : 1, near, far, 1f / far),
                "_ZBufferParams" => BuiltInLightingPreview.DepthParameters(_scene.SerializedShader),
                "unity_OrthoParams" when _lighting != null => PipelineUniformContext.OrthographicParameters(_projection),
                "unity_LightmapFade" or "unity_ShadowFadeCenterAndType" when _lighting != null => NumericsVector4.Zero,
                "_LightSplitsNear" when _scene.SerializedShader && _scene.LightingPass == BuiltInLightingPass.CollectShadows => new(near, far, far, far),
                "_LightSplitsFar" when _scene.SerializedShader && _scene.LightingPass == BuiltInLightingPass.CollectShadows => new(far, 0, 0, 0),
                "_LightShadowData" when _lighting != null => new NumericsVector4(0.25f, 0, 0.25f, -3),
                "_LightAsQuad" when _lighting != null => new NumericsVector4(1, 0, 0, 0),
                "_LightDir" when _lighting != null => new NumericsVector4(-_light.Direction, 0),
                "_LightColor" when _lighting != null => new NumericsVector4(_light.Color, 1),
                "_Time" => new NumericsVector4(_time / 20, _time, _time * 2, _time * 3),
                // The editor-panning offset is zero during playback. Player time comes from _Time.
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
                // The shader dots the selector with the unoccluded mask even with the proxy volume disabled.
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
                "unity_SpecCube0_HDR" or "unity_SpecCube1_HDR" => new NumericsVector4(1, 1, 0, 0),
                "unity_SpecCube0_ProbePosition" or "unity_SpecCube1_ProbePosition" => NumericsVector4.Zero,
                "unity_SpecCube0_BoxMin" or "unity_SpecCube1_BoxMin" => new NumericsVector4(-1, -1, -1, 1),
                "unity_SpecCube0_BoxMax" or "unity_SpecCube1_BoxMax" => new NumericsVector4(1, 1, 1, 1),
                "unity_SpecCube0_Rotation" or "unity_SpecCube0_ProbeRotation" or "unity_SpecCube1_Rotation" or "unity_SpecCube1_ProbeRotation" => NumericsVector4.UnitW,
                "unity_LODFade" => new NumericsVector4(1f, 16f, 0f, 0f),
                _ => null
            };
            if (builtInVector.HasValue)
            {
                return builtInVector.Value;
            }
            if (TryResolveBuiltInFoliageOrBillboardGlobal(name, _time, out var foliageVector))
            {
                return foliageVector;
            }
            if (_provider == null && _scene.UniversalPipeline)
            {
                return NumericsVector4.Zero;
            }
            if (_provider != null && _provider.TryResolveVector(name, arraySize, element, _uniformCtx, out var fallbackVector))
            {
                return fallbackVector;
            }
            if (_provider?.Kind == RenderPipelineKind.Urp)
            {
                // All known URP globals are resolved above; unknown URP flags/factors default to zero
                // rather than 1.0 so uninitialized darken/shadow/dissolve parameters never corrupt shading.
                return NumericsVector4.Zero;
            }
            if (_allowSoft)
            {
                return SoftUniformDefaults.ResolveVector(name, _uniformCtx);
            }
            if (IsUnsetCustomGlobal(_buffer.Name, name, _provider, _draw.Pass.LightMode))
            {
                return default;
            }
            throw MissingValue(name);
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
    }

    internal static void BindConstantsInto(Span<byte> destination, ShaderPreviewScene scene, ShaderPreviewDraw draw, ShaderPreviewBuffer buffer,
        NumericsMatrix4x4 view, NumericsMatrix4x4 projection, NumericsVector3 eye, int width, int height, IReadOnlySet<string> captures,
        float time, float deltaTime, BuiltInLightingPreview? lighting, IReadOnlyDictionary<string, ShaderPreviewTexture>? cameraTextures,
        MotionPreviewFrame? motion, NumericsMatrix4x4? billboardTransform, ShaderPreviewParameter? unusedVertexParameter)
    {
        int safeWidth = Math.Max(1, width);
        int safeHeight = Math.Max(1, height);
        var provider = scene.PipelineProvider;
        bool allowSoft = provider?.AllowSoftUniformFallbacks == true || scene.UniversalPipeline;
        var resolver = new DrawConstantResolver(
            scene, draw, buffer, view, projection, eye, safeWidth, safeHeight, captures,
            time, deltaTime, lighting, cameraTextures, motion, billboardTransform, provider, allowSoft);
        PackConstantsInto(destination, buffer, in resolver, unusedVertexParameter, allowSoft);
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

    // Unity's D3D11 runtime zero-initializes custom script-driven globals in $Globals when no controller sets them.
    // Engine constant buffers, reserved Unity/SRP engine uniforms, and underscore-prefixed unknowns on tagless ('Always')
    // Built-in passes remain strictly validated.
    private static bool IsUnsetCustomGlobal(string bufferName, string name, IRenderPipelineProvider? provider, string lightMode)
    {
        if (bufferName != "$Globals" || name.Length == 0 || provider == null)
        {
            return false;
        }
        if (name.StartsWith("unity_", StringComparison.Ordinal)
            || name.StartsWith("UNITY_", StringComparison.Ordinal)
            || name.StartsWith("g_", StringComparison.Ordinal)
            || name.StartsWith("hlslcc_", StringComparison.Ordinal)
            || name.StartsWith("glstate_", StringComparison.Ordinal))
        {
            return false;
        }
        if (provider.Kind == RenderPipelineKind.Hdrp)
        {
            return name[0] != '_';
        }
        if (provider.Kind == RenderPipelineKind.BuiltIn)
        {
            if (name[0] != '_')
            {
                return true;
            }
            return IsBuiltInLightingLightMode(lightMode) && !IsReservedEngineGlobal(name);
        }
        return false;
    }

    private static bool IsBuiltInLightingLightMode(string lightMode) =>
        lightMode.Equals("ForwardBase", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("ForwardAdd", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("Deferred", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("PrepassBase", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("PrepassFinal", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("Vertex", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("VertexLM", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("VertexLMRGBM", StringComparison.OrdinalIgnoreCase)
        || lightMode.Equals("ShadowCaster", StringComparison.OrdinalIgnoreCase);

    private static bool IsReservedEngineGlobal(string name) =>
        name is "_Time" or "_SinTime" or "_CosTime"
            or "_WorldSpaceCameraPos" or "_WorldSpaceLightPos0" or "_LightColor0"
            or "_Object2World" or "_World2Object"
            or "_ProjectionParams" or "_ScreenParams" or "_ZBufferParams"
            or "_LightShadowData" or "_LightSplitsNear" or "_LightSplitsFar"
            or "_LightMatrix0" or "_LightPositionRange" or "_LightProjectionParams"
            or "_WorldToCamera" or "_CameraToWorld" or "_World2Shadow"
            or "_MainLightPosition" or "_MainLightColor" or "_AdditionalLightsCount"
            or "_SubtractiveShadowColor" or "_GlossyEnvironmentColor"
            or "_Color" or "_EmissionColor"
        || name.StartsWith("_MainLight", StringComparison.Ordinal)
        || name.StartsWith("_AdditionalLight", StringComparison.Ordinal)
        || name.StartsWith("_CascadeShadow", StringComparison.Ordinal)
        || name.StartsWith("_Camera", StringComparison.Ordinal)
        || name.StartsWith("_WorldSpace", StringComparison.Ordinal);

    internal static byte[] BindComputeConstants(ShaderPreviewBuffer buffer, ShaderPreviewProgramOperation operation)
    {
        var resolver = new ComputeConstantResolver(operation);
        var data = new byte[(buffer.Size + 15) & ~15];
        PackConstantsInto(data, buffer, in resolver);
        return data;
    }

    private static void PackConstantsInto<TResolver>(Span<byte> data, ShaderPreviewBuffer buffer,
        in TResolver resolver, ShaderPreviewParameter? unusedParameter = null, bool allowSoftConversions = false)
        where TResolver : struct, IConstantValueResolver
    {
        int alignedSize = (buffer.Size + 15) & ~15;
        if (data.Length < alignedSize)
        {
            throw new ArgumentException("Destination buffer is smaller than the aligned constant buffer size.", nameof(data));
        }
        data = data[..alignedSize];
        data.Clear();
        var parameters = buffer.Parameters;
        for (int pIdx = 0; pIdx < parameters.Length; pIdx++)
        {
            var parameter = parameters[pIdx];
            if (ReferenceEquals(parameter, unusedParameter))
            {
                continue;
            }
            // Unity ShaderParamType: 0=Float, 1=Int, 2=Bool, 3=Half (32-bit float in D3D11 CB), 4=Short (32-bit int), 5=UInt.
            if (parameter.Type is not (0 or 1 or 2 or 3 or 4 or 5) || parameter.ArraySize < 1 || parameter.Offset < 0)
            {
                if (allowSoftConversions)
                {
                    continue;
                }
                throw new NotSupportedException($"Unsupported shader parameter format for '{parameter.Name}'.");
            }
            bool isFloatType = parameter.Type is 0 or 3;
            if (parameter.IsMatrix)
            {
                int rowBytes = parameter.Columns * sizeof(float);
                int strideBytes = parameter.Rows * 16;
                if (!isFloatType || parameter.Rows is < 1 or > 4 || parameter.Columns is < 1 or > 4 ||
                    (!allowSoftConversions && (parameter.Rows != 4 || parameter.Columns != 4)) ||
                    parameter.Offset > data.Length - strideBytes ||
                    parameter.ArraySize > (data.Length - parameter.Offset) / strideBytes)
                {
                    if (allowSoftConversions)
                    {
                        continue;
                    }
                    throw new NotSupportedException($"Unsupported shader matrix layout for '{parameter.Name}'.");
                }
                for (int element = 0; element < parameter.ArraySize; element++)
                {
                    var matrix = resolver.ResolveMatrix(parameter.Name, parameter.ArraySize, element);
                    int elemOffset = parameter.Offset + strideBytes * element;
                    if (parameter.Rows == 4 && parameter.Columns == 4)
                    {
                        MemoryMarshal.Write(data[elemOffset..], in matrix);
                    }
                    else
                    {
                        var matrixBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in matrix, 1));
                        for (int r = 0; r < parameter.Rows; r++)
                        {
                            matrixBytes.Slice(r * 16, rowBytes).CopyTo(data.Slice(elemOffset + r * 16, rowBytes));
                        }
                    }
                }
            }
            else
            {
                int length = parameter.Columns * sizeof(float);
                if (parameter.Rows != 1 || parameter.Columns is < 1 or > 4 ||
                    parameter.Offset > data.Length - length || parameter.ArraySize - 1 > (data.Length - length - parameter.Offset) / 16)
                {
                    if (allowSoftConversions)
                    {
                        continue;
                    }
                    throw new NotSupportedException($"Unsupported shader vector layout for '{parameter.Name}'.");
                }
                for (int element = 0; element < parameter.ArraySize; element++)
                {
                    NumericsVector4 value = resolver.ResolveVector(parameter.Name, parameter.ArraySize, element);
                    var destination = data.Slice(parameter.Offset + 16 * element, length);
                    var components = MemoryMarshal.Cast<NumericsVector4, float>(MemoryMarshal.CreateReadOnlySpan(in value, 1));
                    if (isFloatType)
                    {
                        MemoryMarshal.AsBytes(components)[..length].CopyTo(destination);
                    }
                    else
                    {
                        for (int component = 0; component < parameter.Columns; component++)
                        {
                            float integer = components[component];
                            if (parameter.Type == 2)
                            {
                                if (!allowSoftConversions && integer is not (0f or 1f))
                                {
                                    throw new InvalidDataException($"Shader parameter '{parameter.Name}' requires a Boolean.");
                                }
                                BinaryPrimitives.WriteInt32LittleEndian(destination[(component * 4)..], integer != 0f ? 1 : 0);
                                continue;
                            }
                            if (parameter.Type == 5)
                            {
                                if (IsRenderingLayerMaskParameter(parameter.Name))
                                {
                                    uint maskBits = BitConverter.SingleToUInt32Bits(integer);
                                    BinaryPrimitives.WriteUInt32LittleEndian(
                                        destination[(component * 4)..],
                                        maskBits == BitConverter.SingleToUInt32Bits(UrpRenderPipelineProvider.AllRenderingLayerBitsFloat)
                                            ? uint.MaxValue
                                            : maskBits);
                                    continue;
                                }
                                if (!float.IsFinite(integer) || (!allowSoftConversions && (MathF.Truncate(integer) != integer || integer < 0 || integer >= 4294967296f)))
                                {
                                    throw new InvalidDataException($"Shader parameter '{parameter.Name}' requires an unsigned 32-bit integer.");
                                }
                                uint uval = integer <= 0f ? 0u : integer >= 4294967295f ? uint.MaxValue : (uint)MathF.Truncate(integer);
                                BinaryPrimitives.WriteUInt32LittleEndian(destination[(component * 4)..], uval);
                                continue;
                            }
                            if (IsRenderingLayerMaskParameter(parameter.Name) &&
                                BitConverter.SingleToUInt32Bits(integer) == BitConverter.SingleToUInt32Bits(UrpRenderPipelineProvider.AllRenderingLayerBitsFloat))
                            {
                                BinaryPrimitives.WriteInt32LittleEndian(destination[(component * 4)..], -1);
                                continue;
                            }
                            if (!float.IsFinite(integer) || (!allowSoftConversions && (MathF.Truncate(integer) != integer || integer < int.MinValue || integer >= 2147483648f)))
                            {
                                throw new InvalidDataException($"Shader parameter '{parameter.Name}' requires a 32-bit integer.");
                            }
                            int ival = integer <= int.MinValue ? int.MinValue : integer >= 2147483647f ? int.MaxValue : (int)MathF.Truncate(integer);
                            BinaryPrimitives.WriteInt32LittleEndian(destination[(component * 4)..], ival);
                        }
                    }
                }
            }
        }
    }

    private static bool IsRenderingLayerMaskParameter(string name) =>
        name is "_MainLightLayerMask" or "_AdditionalLightsLayerMasks" or "unity_RenderingLayer"
            or HdrpRenderPipelineProvider.DecalLayerMaskFromDecalUniform;

    internal static bool HasAnimatedOperations(IReadOnlyList<ShaderPreviewOperation> operations)
    {
        for (int i = 0; i < operations.Count; i++)
        {
            if (operations[i] is not ShaderPreviewDraw draw)
            {
                continue;
            }
            if (draw.Billboard.HasValue)
            {
                return true;
            }
            foreach (var stage in draw.Pass.Stages)
            {
                if (HasActiveTimeUniform(stage))
                {
                    return true;
                }
            }
        }
        return false;
    }

    internal static bool HasActiveTimeUniform(ShaderPreviewStage stage)
    {
        List<(uint Slot, uint Register, bool IsPerFrameBoilerplate)>? candidates = null;
        foreach (var buffer in stage.Buffers)
        {
            bool perFrameBoilerplate = buffer.Name is "UnityPerFrame" or "UnityPerCamera";
            foreach (var parameter in buffer.Parameters)
            {
                if (parameter.Name is "_Time" or "_SinTime" or "_CosTime" or "_TimeParameters" or "unity_DeltaTime" or "_WaveOffset")
                {
                    if (parameter.Offset < 0)
                    {
                        continue;
                    }
                    candidates ??= [];
                    bool isBoilerplate = perFrameBoilerplate && parameter.Name is "_TimeParameters" or "unity_DeltaTime";
                    candidates.Add(((uint)buffer.Slot, (uint)(parameter.Offset / 16), isBoilerplate));
                }
            }
        }

        if (candidates == null)
        {
            return false;
        }

        // Verify against the actual DXBC SM4/5 instruction stream when available:
        // Unity 6 URP declares UnityPerFrame._TimeParameters in almost every static Lit/SimpleLit CB,
        // even though FXC eliminates all unused reads. Only mark animated when an executable instruction reads it.
        if (TryGetDxbcProgramChunk(stage.Bytecode, out var program) &&
            TryCheckDxbcReadsAnyConstantRegister(program, candidates, out bool readsTime))
        {
            return readsTime;
        }

        // Non-DXBC / minimal stub fallback: ignore standard UnityPerFrame/UnityPerCamera boilerplate declarations.
        for (int i = 0; i < candidates.Count; i++)
        {
            if (!candidates[i].IsPerFrameBoilerplate)
            {
                return true;
            }
        }
        return false;
    }

    private static bool TryGetDxbcProgramChunk(ReadOnlySpan<byte> bytecode, out ReadOnlySpan<byte> program)
    {
        program = default;
        if (bytecode.Length < 32 || !bytecode[..4].SequenceEqual("DXBC"u8))
        {
            return false;
        }
        uint totalSize = BinaryPrimitives.ReadUInt32LittleEndian(bytecode[24..]);
        if (totalSize != (uint)bytecode.Length)
        {
            return false;
        }
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(bytecode[28..]);
        if (count > 64 || count * 4 > (uint)(bytecode.Length - 32))
        {
            return false;
        }
        for (uint i = 0; i < count; i++)
        {
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(bytecode[(int)(32 + i * 4)..]);
            if (offset < 32 + count * 4 || offset > (uint)(bytecode.Length - 8))
            {
                return false;
            }
            var chunk = bytecode[(int)offset..];
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            if (length > (uint)(chunk.Length - 8))
            {
                return false;
            }
            if (chunk[..4].SequenceEqual("SHDR"u8) || chunk[..4].SequenceEqual("SHEX"u8))
            {
                if (length < 8 || (length & 3) != 0)
                {
                    return false;
                }
                program = chunk.Slice(8, (int)length);
                return true;
            }
        }
        return false;
    }

    private static bool TryCheckDxbcReadsAnyConstantRegister(
        ReadOnlySpan<byte> program,
        List<(uint Slot, uint Register, bool IsPerFrameBoilerplate)> targets,
        out bool readsTarget)
    {
        readsTarget = false;
        int wordCount = program.Length / 4;
        if (wordCount < 2 || BinaryPrimitives.ReadUInt32LittleEndian(program[4..]) != (uint)wordCount)
        {
            return false;
        }

        int pos = 2;
        while (pos < wordCount)
        {
            uint token = ReadWord(program, pos);
            uint opcode = token & 0x7FFu;
            if (opcode == 53u) // D3D10_SB_OPCODE_CUSTOMDATA
            {
                if (pos + 1 >= wordCount)
                {
                    return false;
                }
                uint customLen = ReadWord(program, pos + 1);
                if (customLen < 2 || customLen > (uint)(wordCount - pos))
                {
                    return false;
                }
                pos += (int)customLen;
                continue;
            }

            uint instLen = (token >> 24) & 0x7Fu;
            if (instLen == 0 || instLen > (uint)(wordCount - pos))
            {
                return false;
            }

            int instEnd = pos + (int)instLen;
            // Skip declaration and no-operand control opcodes (dcl_*, hs_* phases, nop, ret).
            bool isDeclaration = opcode is (>= 88u and <= 116u) or (>= 147u and <= 168u) or 60u or 62u;
            if (!isDeclaration)
            {
                int idx = pos + 1;
                uint prev = token;
                while ((prev & 0x80000000u) != 0)
                {
                    if (idx >= instEnd)
                    {
                        return false;
                    }
                    prev = ReadWord(program, idx++);
                }

                while (idx < instEnd)
                {
                    if (!TryParseDxbcOperand(program, ref idx, instEnd, targets, ref readsTarget))
                    {
                        return false;
                    }
                    if (readsTarget)
                    {
                        return true;
                    }
                }
            }

            pos = instEnd;
        }

        return true;
    }

    private static bool TryParseDxbcOperand(
        ReadOnlySpan<byte> program,
        ref int idx,
        int instEnd,
        List<(uint Slot, uint Register, bool IsPerFrameBoilerplate)> targets,
        ref bool readsTarget)
    {
        if (idx >= instEnd)
        {
            return false;
        }

        uint op = ReadWord(program, idx++);
        uint numComps = op & 3u;
        uint opType = (op >> 12) & 0xFFu;
        uint indexDim = (op >> 20) & 3u;

        bool extended = (op & 0x80000000u) != 0;
        while (extended)
        {
            if (idx >= instEnd)
            {
                return false;
            }
            uint ext = ReadWord(program, idx++);
            extended = (ext & 0x80000000u) != 0;
        }

        if (opType == 4u) // IMMEDIATE32
        {
            int immWords = numComps == 2u ? 4 : numComps == 1u ? 1 : 0;
            if (idx + immWords > instEnd)
            {
                return false;
            }
            idx += immWords;
            return true;
        }
        if (opType == 5u) // IMMEDIATE64
        {
            int immWords = numComps == 2u ? 8 : numComps == 1u ? 2 : 0;
            if (idx + immWords > instEnd)
            {
                return false;
            }
            idx += immWords;
            return true;
        }

        bool hasDim0Imm = false, hasDim1Imm = false;
        uint dim0Val = 0, dim1Val = 0;

        for (int d = 0; d < (int)indexDim; d++)
        {
            uint repr = (op >> (22 + d * 3)) & 7u;
            switch (repr)
            {
                case 0u: // IMMEDIATE32
                {
                    if (idx >= instEnd)
                    {
                        return false;
                    }
                    uint v = ReadWord(program, idx++);
                    if (d == 0) { hasDim0Imm = true; dim0Val = v; }
                    else if (d == 1) { hasDim1Imm = true; dim1Val = v; }
                    break;
                }
                case 1u: // IMMEDIATE64
                {
                    if (idx + 2 > instEnd)
                    {
                        return false;
                    }
                    idx += 2;
                    break;
                }
                case 2u: // RELATIVE
                {
                    if (!TryParseDxbcOperand(program, ref idx, instEnd, targets, ref readsTarget))
                    {
                        return false;
                    }
                    break;
                }
                case 3u: // IMMEDIATE32_PLUS_RELATIVE
                {
                    if (idx >= instEnd)
                    {
                        return false;
                    }
                    uint v = ReadWord(program, idx++);
                    if (d == 0) { hasDim0Imm = true; dim0Val = v; }
                    else if (d == 1) { hasDim1Imm = true; dim1Val = v; }
                    if (!TryParseDxbcOperand(program, ref idx, instEnd, targets, ref readsTarget))
                    {
                        return false;
                    }
                    break;
                }
                case 4u: // IMMEDIATE64_PLUS_RELATIVE
                {
                    if (idx + 2 > instEnd)
                    {
                        return false;
                    }
                    idx += 2;
                    if (!TryParseDxbcOperand(program, ref idx, instEnd, targets, ref readsTarget))
                    {
                        return false;
                    }
                    break;
                }
                default:
                    return false;
            }
        }

        if (opType == 8u && indexDim == 2u && hasDim0Imm && hasDim1Imm) // CONSTANT_BUFFER
        {
            for (int i = 0; i < targets.Count; i++)
            {
                if (targets[i].Slot == dim0Val && targets[i].Register == dim1Val)
                {
                    readsTarget = true;
                    break;
                }
            }
        }

        return true;
    }

    private static uint ReadWord(ReadOnlySpan<byte> span, int wordIndex) =>
        BinaryPrimitives.ReadUInt32LittleEndian(span[(wordIndex * 4)..]);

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
        // The DXBC loads the x, y and z components of all four corner rays in separate registers.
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

    private static NotSupportedException MissingValue(string name) =>
        new($"The shader requires '{name}', which is unavailable in this preview scene.");
}
