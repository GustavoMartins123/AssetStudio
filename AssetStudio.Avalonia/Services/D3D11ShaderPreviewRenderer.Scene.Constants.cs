#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private SharedFrameValuesEntry GetOrCreateSharedFrameValues(
            bool isLinear,
            IReadOnlySet<string> cameraTextures,
            IReadOnlySet<string>? grabTextures)
        {
            string key;
            string[] names;
            if (cameraTextures.Count == 0 && (grabTextures == null || grabTextures.Count == 0))
            {
                key = isLinear ? "L" : "G";
                names = Array.Empty<string>();
            }
            else
            {
                var set = new HashSet<string>(cameraTextures, StringComparer.Ordinal);
                if (grabTextures != null)
                {
                    set.UnionWith(grabTextures);
                }
                names = set.ToArray();
                Array.Sort(names, StringComparer.Ordinal);
                key = (isLinear ? "L\0" : "G\0") + string.Join('\0', names);
            }

            if (!_sharedFrameValues.TryGetValue(key, out var entry))
            {
                var values = new Dictionary<string, NumericsVector4>(64 + names.Length * 2, StringComparer.Ordinal);
                PopulateLegacyFrameValuesFromNames(values, names, isLinear, ProbeTargetSize, ProbeTargetSize,
                    ShaderPreviewCamera.Near, ShaderPreviewCamera.Far, sceneLighting: null);
                entry = new SharedFrameValuesEntry(isLinear, names, values);
                _sharedFrameValues.Add(key, entry);
            }

            return entry;
        }

        private static void PopulateLegacyFrameValues(
            Dictionary<string, NumericsVector4> values,
            ShaderPreviewScene scene,
            bool isLinear,
            int width,
            int height,
            float near,
            float far,
            Scene3DEffectiveLighting? sceneLighting,
            IReadOnlySet<string>? grabTextures = null)
        {
            var screen = new NumericsVector4(width, height, 1f + 1f / width, 1f + 1f / height);
            values["_ScreenParams"] = screen;
            values["_ScaledScreenParams"] = screen;
            values["_ScreenSize"] = new NumericsVector4(width, height, 1f / width, 1f / height);
            values["_ProjectionParams"] = new NumericsVector4(-1f, near, far, 1f / far);
            values["_ZBufferParams"] = ReversedDepthParameters(near, far);
            foreach (string name in scene.CameraTextures)
            {
                values[name + "_TexelSize"] = new NumericsVector4(1f / width, 1f / height, width, height);
                values[name + "_ST"] = new NumericsVector4(1f, 1f, 0f, 0f);
            }
            if (grabTextures != null)
            {
                foreach (string name in grabTextures)
                {
                    values[name + "_TexelSize"] = new NumericsVector4(1f / width, 1f / height, width, height);
                    values[name + "_ST"] = new NumericsVector4(1f, 1f, 0f, 0f);
                }
            }

            if (sceneLighting != null)
            {
                ApplyLegacyDynamicLightingValues(values, sceneLighting, isLinear);
            }
            else
            {
                for (int i = 0; i < DynamicLightingKeys.Length; i++)
                {
                    values.Remove(DynamicLightingKeys[i]);
                }
            }
        }

        private static void PopulateLegacyFrameValuesFromNames(
            Dictionary<string, NumericsVector4> values,
            string[] cameraAndGrabTextures,
            bool isLinear,
            int width,
            int height,
            float near,
            float far,
            Scene3DEffectiveLighting? sceneLighting)
        {
            var screen = new NumericsVector4(width, height, 1f + 1f / width, 1f + 1f / height);
            values["_ScreenParams"] = screen;
            values["_ScaledScreenParams"] = screen;
            values["_ScreenSize"] = new NumericsVector4(width, height, 1f / width, 1f / height);
            values["_ProjectionParams"] = new NumericsVector4(-1f, near, far, 1f / far);
            values["_ZBufferParams"] = ReversedDepthParameters(near, far);
            for (int i = 0; i < cameraAndGrabTextures.Length; i++)
            {
                string name = cameraAndGrabTextures[i];
                values[name + "_TexelSize"] = new NumericsVector4(1f / width, 1f / height, width, height);
                values[name + "_ST"] = new NumericsVector4(1f, 1f, 0f, 0f);
            }

            if (sceneLighting != null)
            {
                ApplyLegacyDynamicLightingValues(values, sceneLighting, isLinear);
            }
            else
            {
                for (int i = 0; i < DynamicLightingKeys.Length; i++)
                {
                    values.Remove(DynamicLightingKeys[i]);
                }
            }
        }

        private static void PopulateUnifiedFrameValuesFromNames(
            Dictionary<string, NumericsVector4> values,
            string[] cameraAndGrabTextures,
            bool isLinear,
            SceneFrameContext frameCtx)
        {
            int width = frameCtx.Width;
            int height = frameCtx.Height;
            var screen = new NumericsVector4(width, height, 1f + 1f / width, 1f + 1f / height);
            values["_ScreenParams"] = screen;
            values["_ScaledScreenParams"] = screen;
            values["_ScreenSize"] = new NumericsVector4(width, height, 1f / width, 1f / height);
            values["_ProjectionParams"] = new NumericsVector4(-1f, frameCtx.Near, frameCtx.Far, 1f / frameCtx.Far);
            values["_ZBufferParams"] = ReversedDepthParameters(frameCtx.Near, frameCtx.Far);
            for (int i = 0; i < cameraAndGrabTextures.Length; i++)
            {
                string name = cameraAndGrabTextures[i];
                values[name + "_TexelSize"] = new NumericsVector4(1f / width, 1f / height, width, height);
                values[name + "_ST"] = new NumericsVector4(1f, 1f, 0f, 0f);
            }

            var mainColor = isLinear ? frameCtx.MainLightColorLinear : frameCtx.MainLightColorGamma;
            var mainInfo = frameCtx.SceneLighting?.MainLightInfo;
            values["_MainLightPosition"] = new NumericsVector4(frameCtx.MainLightDirLH, 0f);
            values["_MainLightColor"] = new NumericsVector4(mainColor, mainInfo?.IsSubtractive == true ? 0f : 1f);
            var mainOcc = mainInfo != null && mainInfo.OcclusionMaskChannel >= 0 && mainInfo.OcclusionProbeChannels != NumericsVector4.Zero
                ? mainInfo.OcclusionProbeChannels
                : UrpRenderPipelineProvider.DefaultOcclusionProbeChannel;
            values["_MainLightOcclusionProbes"] = mainOcc;
            values["_MainLightOcclusionProbesChannel"] = mainOcc;
            values["_WorldSpaceLightPos0"] = new NumericsVector4(frameCtx.MainLightDirLH, 0f);
            values["_LightColor0"] = new NumericsVector4(mainColor, 1f);

            // Real L2/Trilight/Flat/Studio SH
            var sh = frameCtx.AmbientSh;
            values["unity_SHAr"] = sh.ShAr;
            values["unity_SHAg"] = sh.ShAg;
            values["unity_SHAb"] = sh.ShAb;
            values["unity_SHBr"] = sh.ShBr;
            values["unity_SHBg"] = sh.ShBg;
            values["unity_SHBb"] = sh.ShBb;
            values["unity_SHC"] = sh.ShC;

            var skyUniform = isLinear ? frameCtx.AmbientSkyLinear : ToSrgbVector(frameCtx.AmbientSkyLinear);
            var eqUniform = isLinear ? frameCtx.AmbientEquatorLinear : ToSrgbVector(frameCtx.AmbientEquatorLinear);
            var gndUniform = isLinear ? frameCtx.AmbientGroundLinear : ToSrgbVector(frameCtx.AmbientGroundLinear);
            values["unity_AmbientSky"] = new NumericsVector4(skyUniform, 1f);
            values["unity_AmbientEquator"] = new NumericsVector4(eqUniform, 1f);
            values["unity_AmbientGround"] = new NumericsVector4(gndUniform, 1f);
            values["glstate_lightmodel_ambient"] = new NumericsVector4(eqUniform, 1f);
            values["UNITY_LIGHTMODEL_AMBIENT"] = new NumericsVector4(eqUniform, 1f);
            values["_GlossyEnvironmentColor"] = new NumericsVector4(frameCtx.AmbientEquatorLinear, 1f);
            values["glossyEnvironmentColor"] = new NumericsVector4(frameCtx.AmbientEquatorLinear, 1f);
            values["unity_IndirectSpecColor"] = new NumericsVector4(frameCtx.AmbientEquatorLinear, 1f);

            // Fog
            values["unity_FogParams"] = isLinear ? frameCtx.FogParamsLinear : frameCtx.FogParamsGamma;
            values["unity_FogColor"] = isLinear ? frameCtx.FogColorLinear : frameCtx.FogColorGamma;

            // Main light shadows & single-cascade split sphere
            var ps = frameCtx.PackedShadows;
            values["_MainLightShadowParams"] = frameCtx.ShadowActive ? ps.ShadowParams : NumericsVector4.Zero;
            values["_MainLightShadowmapSize"] = ps.ShadowmapSize;
            values["_MainLightShadowOffset0"] = ps.ShadowOffset0;
            values["_MainLightShadowOffset1"] = ps.ShadowOffset1;
            values["_MainLightShadowOffset2"] = ps.ShadowOffset2;
            values["_MainLightShadowOffset3"] = ps.ShadowOffset3;
            values["_CascadeShadowSplitSpheres0"] = ps.CascadeSplitSphere0;
            values["_CascadeShadowSplitSpheres1"] = ps.CascadeSplitSphere1;
            values["_CascadeShadowSplitSpheres2"] = ps.CascadeSplitSphere2;
            values["_CascadeShadowSplitSpheres3"] = ps.CascadeSplitSphere3;
            values["_CascadeShadowSplitSphereRadii"] = ps.CascadeSplitSphereRadii;

            // Built-in shadow data: _LightShadowData.x = 1 - shadowStrength
            float biShadowUnshadowed = frameCtx.ShadowActive ? Math.Clamp(1f - frameCtx.MainLightShadowStrength, 0f, 1f) : 1f;
            values["_LightShadowData"] = new NumericsVector4(biShadowUnshadowed, 0f, 0f, 0f);
            values["unity_ShadowFadeCenterAndType"] = NumericsVector4.Zero;
            values["_LightSplitsNear"] = new NumericsVector4(frameCtx.Near, frameCtx.Far, frameCtx.Far, frameCtx.Far);
            values["_LightSplitsFar"] = new NumericsVector4(frameCtx.Far, 0f, 0f, 0f);
            if (frameCtx.SceneLighting?.Environment is { HasRenderSettings: true } env)
            {
                var sub = isLinear ? SrgbVectorToLinear(env.SubtractiveShadowColor) : env.SubtractiveShadowColor;
                values["_SubtractiveShadowColor"] = new NumericsVector4(sub, 1f);
            }
            else
            {
                values.Remove("_SubtractiveShadowColor");
            }

            // Additional lights count + Forward+ params
            values["_AdditionalLightsCount"] = new NumericsVector4(
                Math.Min(frameCtx.PackedAdditionalLinear.Count, UrpRenderPipelineProvider.MaxPerObjectAdditionalLights), 0f, 0f, 0f);
            values["_FPParams0"] = frameCtx.PackedAdditionalLinear.FpParams0;
            values["_FPParams1"] = frameCtx.PackedAdditionalLinear.FpParams1;
            values["_FPParams2"] = frameCtx.PackedAdditionalLinear.FpParams2;

            // Default environment SpecCube HDR (per-draw probe overrides via PerDrawVectorKind.SpecCube0Hdr/SpecCube1Hdr when declared per-draw)
            var defaultSpecHdr = isLinear ? frameCtx.DefaultSpecCubeHdrLinear : frameCtx.DefaultSpecCubeHdrGamma;
            values["unity_SpecCube0_HDR"] = defaultSpecHdr;
            values["unity_SpecCube1_HDR"] = defaultSpecHdr;
            values["_GlossyEnvironmentCubeMap_HDR"] = isLinear ? frameCtx.DefaultSpecCubeHdrLinear : frameCtx.DefaultSpecCubeHdrGamma;

            if (frameCtx.PlanarReflectionReady && frameCtx.ActivePlanarProbe is { } planarProbe)
            {
                var n = planarProbe.PlaneNormalUnity;
                float d = -NumericsVector3.Dot(n, planarProbe.PlaneOriginUnity);
                values["_PlanarReflectionPlane"] = new NumericsVector4(n, d);
                values["_PlanarReflectionParams"] = new NumericsVector4(
                    planarProbe.Intensity,
                    planarProbe.Weight,
                    planarProbe.HalfExtents.X,
                    planarProbe.HalfExtents.Y);
            }
            if (frameCtx.ApvActive)
            {
                values["_EnableProbeVolumes"] = new NumericsVector4(1f, 0f, 0f, 0f);
                values["_ApvBaseShAr"] = frameCtx.ApvBaseSh.ShAr;
                values["_ApvBaseShAg"] = frameCtx.ApvBaseSh.ShAg;
                values["_ApvBaseShAb"] = frameCtx.ApvBaseSh.ShAb;
            }
            else
            {
                values["_EnableProbeVolumes"] = NumericsVector4.Zero;
            }
        }

        private static void ApplyLegacyDynamicLightingValues(
            Dictionary<string, NumericsVector4> values,
            Scene3DEffectiveLighting lighting,
            bool isLinear)
        {
            var keyDirUnity = NormalizeDirectionOrDefault(
                new NumericsVector3(-lighting.KeyLightDirection.X, lighting.KeyLightDirection.Y, lighting.KeyLightDirection.Z),
                NumericsVector3.Normalize(new NumericsVector3(-0.50f, 0.78f, 0.38f)));
            var fillDirUnity = NormalizeDirectionOrDefault(
                new NumericsVector3(-lighting.FillLightDirection.X, lighting.FillLightDirection.Y, lighting.FillLightDirection.Z),
                NumericsVector3.Normalize(new NumericsVector3(0.62f, 0.45f, -0.58f)));

            float keyScale = lighting.UsingSceneLights ? 1f : 0.55f;
            var mainLightColor = SanitizeColor(lighting.KeyLightColor * keyScale, maxChannel: 4f);
            var fillColor = SanitizeColor(lighting.FillLightColor * 0.55f, maxChannel: 2f);
            var ambient = SanitizeColor(lighting.AmbientColor, maxChannel: 2f);

            var skyLinear = ambient * new NumericsVector3(1.05f, 1.15f, 1.32f);
            var groundLinear = ambient * new NumericsVector3(0.55f, 0.52f, 0.48f);
            var equatorLinear = (skyLinear + groundLinear) * 0.5f;
            var shL0 = equatorLinear;
            var shL1Y = (skyLinear - groundLinear) * 0.5f;
            var fillSh = fillColor * 0.18f;

            values["_MainLightPosition"] = new NumericsVector4(keyDirUnity, 0f);
            values["_MainLightColor"] = new NumericsVector4(mainLightColor, 1f);
            values["_WorldSpaceLightPos0"] = new NumericsVector4(keyDirUnity, 0f);
            values["_LightColor0"] = new NumericsVector4(mainLightColor, 1f);

            values["unity_SHAr"] = new NumericsVector4(fillDirUnity.X * fillSh.X, shL1Y.X + fillDirUnity.Y * fillSh.X, fillDirUnity.Z * fillSh.X, shL0.X + fillSh.X);
            values["unity_SHAg"] = new NumericsVector4(fillDirUnity.X * fillSh.Y, shL1Y.Y + fillDirUnity.Y * fillSh.Y, fillDirUnity.Z * fillSh.Y, shL0.Y + fillSh.Y);
            values["unity_SHAb"] = new NumericsVector4(fillDirUnity.X * fillSh.Z, shL1Y.Z + fillDirUnity.Y * fillSh.Z, fillDirUnity.Z * fillSh.Z, shL0.Z + fillSh.Z);
            values["unity_SHBr"] = NumericsVector4.Zero;
            values["unity_SHBg"] = NumericsVector4.Zero;
            values["unity_SHBb"] = NumericsVector4.Zero;
            values["unity_SHC"] = NumericsVector4.Zero;

            var skyUniform = isLinear ? skyLinear : ToSrgbVector(skyLinear);
            var equatorUniform = isLinear ? equatorLinear : ToSrgbVector(equatorLinear);
            var groundUniform = isLinear ? groundLinear : ToSrgbVector(groundLinear);

            values["unity_AmbientSky"] = new NumericsVector4(skyUniform, 1f);
            values["unity_AmbientEquator"] = new NumericsVector4(equatorUniform, 1f);
            values["unity_AmbientGround"] = new NumericsVector4(groundUniform, 1f);
            values["glstate_lightmodel_ambient"] = new NumericsVector4(equatorUniform, 1f);
            values["UNITY_LIGHTMODEL_AMBIENT"] = new NumericsVector4(equatorUniform, 1f);
            values["_GlossyEnvironmentColor"] = new NumericsVector4(equatorLinear, 1f);
            values["glossyEnvironmentColor"] = new NumericsVector4(equatorLinear, 1f);
            values["unity_IndirectSpecColor"] = new NumericsVector4(equatorLinear, 1f);
        }

        private static NumericsVector3 NormalizeDirectionOrDefault(NumericsVector3 dir, NumericsVector3 fallback)
        {
            float lenSq = dir.LengthSquared();
            if (!float.IsFinite(lenSq) || lenSq <= 1e-8f)
            {
                return fallback;
            }
            return dir / MathF.Sqrt(lenSq);
        }

        private static NumericsVector3 SanitizeColor(NumericsVector3 color, float maxChannel) => new(
            float.IsFinite(color.X) ? Math.Clamp(color.X, 0f, maxChannel) : 0f,
            float.IsFinite(color.Y) ? Math.Clamp(color.Y, 0f, maxChannel) : 0f,
            float.IsFinite(color.Z) ? Math.Clamp(color.Z, 0f, maxChannel) : 0f);

        private static NumericsVector3 ToSrgbVector(NumericsVector3 linear) => new(
            LinearToSrgbChannel(linear.X),
            LinearToSrgbChannel(linear.Y),
            LinearToSrgbChannel(linear.Z));

        private static void EnsureMaterialFrameValues(SceneMaterial material, SceneFrameContext frameCtx)
        {
            var shared = material.SharedFrameValues;
            bool unified = frameCtx.Options.UnifiedMode;
            if (shared.LastUpdatedFrameId != frameCtx.FrameId || shared.LastUnifiedMode != unified)
            {
                shared.LastUpdatedFrameId = frameCtx.FrameId;
                shared.LastUnifiedMode = unified;
                if (unified)
                {
                    PopulateUnifiedFrameValuesFromNames(shared.Values, shared.CameraAndGrabTextures, shared.IsLinear, frameCtx);
                }
                else
                {
                    PopulateLegacyFrameValuesFromNames(shared.Values, shared.CameraAndGrabTextures, shared.IsLinear,
                        frameCtx.Width, frameCtx.Height, frameCtx.Near, frameCtx.Far, frameCtx.SceneLighting);
                }
            }

            if (!material.HasOwnPassValues || material.LastFrameValuesId == frameCtx.FrameId)
            {
                return;
            }

            material.LastFrameValuesId = frameCtx.FrameId;
            for (int i = 0; i < material.Passes.Length; i++)
            {
                var compiledPass = material.Passes[i];
                if (compiledPass.OwnValuesTarget is { } ownTarget)
                {
                    ownTarget.Clear();
                    foreach (var (k, v) in shared.Values)
                    {
                        ownTarget[k] = v;
                    }
                    if (compiledPass.Operation.Values is { Count: > 0 } ownValues)
                    {
                        foreach (var (vName, vVal) in ownValues)
                        {
                            ownTarget[vName] = vVal;
                        }
                    }
                }
            }
        }

        private void SetConstantBufferTracked(
            ref PassBindState bindState,
            bool trackBindState,
            ShaderPreviewProgramKind kind,
            int slot,
            GpuBufferHandle handle,
            bool forceRebind = false)
        {
            if (trackBindState && _device.BackendKind is ShaderPreviewBackendKind.Direct3D11 or ShaderPreviewBackendKind.Vulkan)
            {
                int id = handle.Id;
                if (kind == ShaderPreviewProgramKind.Vertex && (uint)slot < 16u)
                {
                    if (!forceRebind && bindState.LastVsCbIds[slot] == id)
                    {
                        return;
                    }
                    bindState.LastVsCbIds[slot] = id;
                }
                else if (kind == ShaderPreviewProgramKind.Pixel && (uint)slot < 16u)
                {
                    if (!forceRebind && bindState.LastPsCbIds[slot] == id)
                    {
                        return;
                    }
                    bindState.LastPsCbIds[slot] = id;
                }
            }
            _device.SetConstantBuffer(kind, slot, handle);
        }

        private void PackConstantBufferForFrame(
            Span<byte> dest,
            CompiledConstantBuffer cb,
            ShaderPreviewScene scene,
            ShaderPreviewDraw frameDraw,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            IReadOnlySet<string> activeCaptures,
            float time,
            float deltaTime,
            SceneFrameContext frameCtx,
            ShaderPreviewParameter? unusedVertexParameter)
        {
            PackConstantBufferForFrameCore(dest, cb.Buffer, cb.UnifiedBindBuffer, cb.FramePatches, scene, frameDraw,
                view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter);
        }

        private void PackConstantBufferForFrameCore(
            Span<byte> dest,
            ShaderPreviewBuffer buffer,
            ShaderPreviewBuffer? unifiedBindBuffer,
            FramePatchSlot[]? framePatches,
            ShaderPreviewScene scene,
            ShaderPreviewDraw frameDraw,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            IReadOnlySet<string> activeCaptures,
            float time,
            float deltaTime,
            SceneFrameContext frameCtx,
            ShaderPreviewParameter? unusedVertexParameter)
        {
            bool unified = frameCtx.Options.UnifiedMode;
            var targetBuffer = unified && unifiedBindBuffer != null ? unifiedBindBuffer : buffer;
            if (targetBuffer.Parameters.Length > 0)
            {
                ShaderPreviewService.BindConstantsInto(
                    dest,
                    scene,
                    frameDraw,
                    targetBuffer,
                    view,
                    projection,
                    eye,
                    width,
                    height,
                    activeCaptures,
                    time,
                    deltaTime,
                    null,
                    null,
                    null,
                    null,
                    unusedVertexParameter);
            }
            else
            {
                dest.Clear();
            }

            if (unified && framePatches is { Length: > 0 })
            {
                ApplyFramePatches(dest, framePatches, frameCtx);
            }

            ApplyTemporalAndEffectsFramePatches(dest, targetBuffer, frameCtx);
        }

        private void BindCompiledStageResources(
            SceneMaterial material,
            CompiledPass compiledPass,
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ShaderPreviewParameter? unusedVertexParameter,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            float deltaTime,
            long frameId,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            bool skipRingPerDrawBind = false)
        {
            var unusedBindState = default(PassBindState);
            BindCompiledStageResourcesCore(material.Scene, compiledPass, stage, kind, unusedVertexParameter,
                view, projection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, material.GrabTextures,
                ref unusedBindState, trackBindState: false, skipRingPerDrawBind: skipRingPerDrawBind);
        }

        private void BindCompiledStageResources(
            SceneMaterial material,
            CompiledPass compiledPass,
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ShaderPreviewParameter? unusedVertexParameter,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            float deltaTime,
            long frameId,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            ref PassBindState bindState,
            bool skipRingPerDrawBind = false) =>
            BindCompiledStageResourcesCore(material.Scene, compiledPass, stage, kind, unusedVertexParameter,
                view, projection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, material.GrabTextures,
                ref bindState, trackBindState: true, skipRingPerDrawBind: skipRingPerDrawBind);

        private void BindCompiledStageResourcesRaw(
            ShaderPreviewScene scene,
            CompiledPass compiledPass,
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ShaderPreviewParameter? unusedVertexParameter,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            float deltaTime,
            long frameId,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            IReadOnlySet<string>? captures = null)
        {
            var unusedBindState = default(PassBindState);
            BindCompiledStageResourcesCore(scene, compiledPass, stage, kind, unusedVertexParameter,
                view, projection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, captures,
                ref unusedBindState, trackBindState: false);
        }

        private void BindCompiledStageResourcesCore(
            ShaderPreviewScene scene,
            CompiledPass compiledPass,
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ShaderPreviewParameter? unusedVertexParameter,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            float deltaTime,
            long frameId,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            IReadOnlySet<string>? captures,
            ref PassBindState bindState,
            bool trackBindState,
            bool skipRingPerDrawBind = false)
        {
            var activeCaptures = captures ?? NoCapturedTextures;
            var buffers = stage.Buffers;
            for (int i = 0; i < buffers.Length; i++)
            {
                var cb = buffers[i];
                if (cb.Frequency == BufferUpdateFrequency.PerFrame)
                {
                    if (cb.SharedPerFrame is { } shared)
                    {
                        if (shared.LastUpdatedFrameId != frameId)
                        {
                            PackConstantBufferForFrame(shared.ScratchData, cb, scene, compiledPass.FrameDraw,
                                view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter);
                            _device.UpdateBuffer<byte>(shared.GpuBuffer, shared.ScratchData);
                            shared.LastUpdatedFrameId = frameId;
                        }
                        SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, shared.GpuBuffer);
                        continue;
                    }

                    if (cb.LastUpdatedFrameId != frameId)
                    {
                        PackConstantBufferForFrame(cb.ScratchData!, cb, scene, compiledPass.FrameDraw,
                            view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter);
                        if (cb.HasUniformInstancedArrays)
                        {
                            ReplicateUniformInstancedArrays(cb.ScratchData!, cb.UniformInstancedArrays!);
                        }
                        _device.UpdateBuffer<byte>(cb.GpuBuffer, cb.ScratchData!);
                        cb.LastUpdatedFrameId = frameId;
                    }
                }
                else if (cb.Frequency == BufferUpdateFrequency.PerDraw)
                {
                    if (cb.HasInstancedDynamicArrays)
                    {
                        if (cb.NeedsFrameRefresh && cb.LastUpdatedFrameId != frameId)
                        {
                            RefreshInstancedDynamicBufferBaseData(cb, scene, compiledPass, unusedVertexParameter,
                                view, projection, eye, width, height, activeCaptures, time, deltaTime, frameId, frameCtx);
                        }
                        if (skipRingPerDrawBind)
                        {
                            continue;
                        }
                        SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, cb.GpuBuffer);
                        continue;
                    }

                    if (cb.SharedShadowLayer is { } slGroup)
                    {
                        if (cb.NeedsFrameRefresh && slGroup.BaseLastUpdatedFrameId != frameId)
                        {
                            PackConstantBufferForFrame(slGroup.BaseData, cb, scene, compiledPass.FrameDraw,
                                view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter);
                            slGroup.BaseLastUpdatedFrameId = frameId;
                        }
                        // Bound in UpdateStagePerDrawBuffers once the draw's (shadowState, renderingLayerMask) variant is selected.
                        continue;
                    }

                    if (cb.SharedPerDraw is { } sharedPerDraw)
                    {
                        if (sharedPerDraw.NeedsFrameRefresh && sharedPerDraw.BaseLastUpdatedFrameId != frameId)
                        {
                            PackConstantBufferForFrameCore(sharedPerDraw.BaseData,
                                sharedPerDraw.MergedBuffer, sharedPerDraw.MergedUnifiedBindBuffer, sharedPerDraw.MergedFramePatches,
                                scene, compiledPass.FrameDraw,
                                view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter: null);
                            sharedPerDraw.BaseLastUpdatedFrameId = frameId;
                        }
                    }
                    else if (cb.NeedsFrameRefresh && cb.LastUpdatedFrameId != frameId)
                    {
                        PackConstantBufferForFrame(cb.BaseData!, cb, scene, compiledPass.FrameDraw,
                            view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter);
                        if (cb.HasUniformInstancedArrays)
                        {
                            ReplicateUniformInstancedArrays(cb.BaseData!, cb.UniformInstancedArrays!);
                        }
                        cb.LastUpdatedFrameId = frameId;
                    }

                    if (skipRingPerDrawBind && CanUseCbRingForInstancedBuffer(cb))
                    {
                        // Will be bound directly from the dynamic ring buffer via SetConstantBufferRange.
                        continue;
                    }
                }

                SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, cb.GpuBuffer);
            }

            var structured = stage.StructuredBuffers;
            for (int i = 0; i < structured.Length; i++)
            {
                var sb = structured[i];
                var handle = ResolveStructuredBuffer(sb, frameCtx);
                _device.SetStructuredBuffer(kind, sb.Slot, handle);
            }

            var textures = stage.Textures;
            for (int i = 0; i < textures.Length; i++)
            {
                var tex = textures[i];
                var gpu = ResolveCompiledTexture(in tex, frameCtx, in drawCtx);
                _device.SetTexture(kind, tex.Slot, gpu.Image);
                if (tex.SamplerSlot >= 0)
                {
                    _device.SetSampler(kind, tex.SamplerSlot, gpu.Sampler);
                }
            }

            var samplers = stage.InlineSamplers;
            for (int i = 0; i < samplers.Length; i++)
            {
                var sampler = samplers[i];
                _device.SetSampler(kind, sampler.Slot, sampler.Sampler);
            }
        }

        private void RebindDynamicPerDrawTextures(
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx)
        {
            if (!stage.UsesDynamicPerDrawTextures)
            {
                return;
            }

            var textures = stage.Textures;
            for (int i = 0; i < textures.Length; i++)
            {
                var tex = textures[i];
                if (tex.DynamicKind is DynamicTextureKind.SpecCube0 or DynamicTextureKind.SpecCube1
                    or DynamicTextureKind.Lightmap or DynamicTextureKind.LightmapDir or DynamicTextureKind.ShadowMask)
                {
                    var gpu = ResolveCompiledTexture(in tex, frameCtx, in drawCtx);
                    _device.SetTexture(kind, tex.Slot, gpu.Image);
                    if (tex.SamplerSlot >= 0)
                    {
                        _device.SetSampler(kind, tex.SamplerSlot, gpu.Sampler);
                    }
                }
            }
        }

        private GpuBufferHandle ResolveStructuredBuffer(in CompiledStructuredBinding sb, SceneFrameContext frameCtx)
        {
            if (sb.DynamicKind == DynamicStructuredKind.HdrpDirectionalLights
                && _hdrpDirectionalLightsBuffer.IsValid
                && sb.DeclaredStride is 0 or HdrpRenderPipelineProvider.DirectionalLightDataStride or HdrpRenderPipelineProvider.DirectionalLightDataStrideHdrp17)
            {
                return GetOrUpdateHdrpDirectionalLightsBuffer(sb.DeclaredStride);
            }
            if (sb.DynamicKind == DynamicStructuredKind.HdrpDirectionalShadowData
                && _hdrpDirectionalShadowDataBuffer.IsValid
                && sb.DeclaredStride is 0 or HdrpRenderPipelineProvider.DirectionalShadowDataStride or HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14)
            {
                return GetOrUpdateHdrpDirectionalShadowDataBuffer(sb.DeclaredStride);
            }
            if (sb.DynamicKind == DynamicStructuredKind.HdrpShadowDatas
                && _hdrpShadowDatasBuffer.IsValid
                && sb.DeclaredStride is 0 or HdrpRenderPipelineProvider.HdShadowDataStride or HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17)
            {
                return GetOrUpdateHdrpShadowDatasBuffer(sb.DeclaredStride);
            }
            if (sb.DynamicKind == DynamicStructuredKind.HdrpPunctualLights
                && frameCtx.IsHdrpScene
                && sb.DeclaredStride is 0 or HdrpRenderPipelineProvider.PunctualLightDataStride)
            {
                return GetOrUpdateHdrpForwardLightDatasBuffer(frameCtx);
            }

            if (frameCtx.Options.UnifiedMode || frameCtx.HasDynamicAdditionalLights)
            {
                switch (sb.DynamicKind)
                {
                    case DynamicStructuredKind.AdditionalLights
                        when sb.DeclaredStride == 0 || sb.DeclaredStride >= UrpRenderPipelineProvider.AdditionalLightBufferStride:
                        return GetOrUpdateDynamicAdditionalLightsBuffer(frameCtx, sb.DeclaredStride);
                    case DynamicStructuredKind.ForwardPlusZBins
                        when _dynamicForwardPlusZBinSb.IsValid
                             && (sb.DeclaredStride == 0 || sb.DeclaredStride == 16):
                        return _dynamicForwardPlusZBinSb;
                    case DynamicStructuredKind.ForwardPlusTiles
                        when _dynamicForwardPlusTileSb.IsValid
                             && (sb.DeclaredStride == 0 || sb.DeclaredStride == 16):
                        return _dynamicForwardPlusTileSb;
                }
            }

            return sb.StaticBuffer;
        }

        private ShaderPreviewRenderer.GpuTexture ResolveCompiledTexture(
            in CompiledTextureBinding tex,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx)
        {
            switch (tex.DynamicKind)
            {
                case DynamicTextureKind.CameraOpaque:
                    return _opaqueCopy;
                case DynamicTextureKind.CameraDepth:
                    return _depthCopy;
                case DynamicTextureKind.CameraDepthArray:
                    return new(_depthArrayCopy, _depthCopy.Sampler);
                case >= DynamicTextureKind.HdrpDBuffer0 and <= DynamicTextureKind.HdrpDBuffer3:
                    return new(_hdrpDBuffer[(int)tex.DynamicKind - (int)DynamicTextureKind.HdrpDBuffer0], _depthCopy.Sampler);
                case DynamicTextureKind.DecalColor:
                case DynamicTextureKind.DecalNormal:
                    return new(_decalTargets[tex.DynamicKind], _depthCopy.Sampler);
                case DynamicTextureKind.MainLightShadowMap:
                    return frameCtx.ShadowActive && _shadowMap.IsValid
                        ? ShadowMapTextureWithComparisonSampler
                        : tex.StaticTexture;
                case DynamicTextureKind.ScreenSpaceShadowMap:
                    return frameCtx.ScreenSpaceShadowReady && _screenSpaceShadowTarget.IsValid
                        ? ScreenSpaceShadowTexture
                        : tex.StaticTexture;
                case DynamicTextureKind.ReflectionProbeAtlas:
                    return frameCtx.ReflectionAtlas?.Texture ?? tex.StaticTexture;
                case DynamicTextureKind.GlossyEnvironmentCube:
                    return frameCtx.DefaultSpecCube.Image.IsValid ? frameCtx.DefaultSpecCube : tex.StaticTexture;
                case DynamicTextureKind.SpecCube0:
                    if (drawCtx.SpecCube.Image.IsValid) return drawCtx.SpecCube;
                    if (frameCtx.DefaultSpecCube.Image.IsValid) return frameCtx.DefaultSpecCube;
                    return tex.StaticTexture;
                case DynamicTextureKind.SpecCube1:
                    if (drawCtx.SpecCube1.Image.IsValid) return drawCtx.SpecCube1;
                    if (drawCtx.SpecCube.Image.IsValid) return drawCtx.SpecCube;
                    if (frameCtx.DefaultSpecCube.Image.IsValid) return frameCtx.DefaultSpecCube;
                    return tex.StaticTexture;
                case >= DynamicTextureKind.UrpDBuffer0 and <= DynamicTextureKind.UrpDBuffer2:
                {
                    int idx = (int)tex.DynamicKind - (int)DynamicTextureKind.UrpDBuffer0;
                    if (idx < _urpDBufferCount && _urpDBuffer[idx].IsValid)
                        return new(_urpDBuffer[idx], _depthCopy.Sampler);
                    if (_decalTargets.TryGetValue(tex.DynamicKind, out var fallbackDb) && fallbackDb.IsValid)
                        return new(fallbackDb, _depthCopy.Sampler);
                    return tex.StaticTexture;
                }
                case DynamicTextureKind.UrpCameraNormals:
                    return frameCtx.UrpDepthNormalsReady && _urpCameraNormalsTexture.IsValid
                        ? new(_urpCameraNormalsTexture, _depthCopy.Sampler)
                        : tex.StaticTexture.Image.IsValid
                            ? tex.StaticTexture
                            : _urpCameraNormalsTexture.IsValid
                                ? new(_urpCameraNormalsTexture, _depthCopy.Sampler)
                                : new(EnsureHdrpWhite2D(), _depthCopy.Sampler);
                case DynamicTextureKind.UrpRenderingLayers:
                    return frameCtx.UrpRenderingLayersReady && _urpRenderingLayersTexture.IsValid
                        ? new(_urpRenderingLayersTexture, _depthCopy.Sampler)
                        : tex.StaticTexture.Image.IsValid
                            ? tex.StaticTexture
                            : new(EnsureHdrpWhite2D(), _depthCopy.Sampler);
                case DynamicTextureKind.UrpScreenSpaceOcclusion:
                    return frameCtx.UrpSsaoReady && _urpAoTexture.IsValid
                        ? new(_urpAoTexture, EnsureLinearClampSampler())
                        : tex.StaticTexture.Image.IsValid
                            ? tex.StaticTexture
                            : new(EnsureHdrpWhite2D(), EnsureLinearClampSampler());
                case DynamicTextureKind.Lightmap:
                    return drawCtx.Lightmap is { Color.Image.IsValid: true } lmColor
                        ? lmColor.Color
                        : tex.StaticTexture;
                case DynamicTextureKind.LightmapDir:
                    return drawCtx.Lightmap is { Dir.Image.IsValid: true } lmDir
                        ? lmDir.Dir
                        : tex.StaticTexture;
                case DynamicTextureKind.ShadowMask:
                    return drawCtx.Lightmap is { ShadowMask.Image.IsValid: true } lmMask
                        ? lmMask.ShadowMask
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpExposure:
                    return _hdrpExposureTexture.IsValid
                        ? new(_hdrpExposureTexture, _hdrpPointClampSampler)
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpSkyCubeArray:
                    return frameCtx.HdrpSkyCubeArray.IsValid
                        ? new(frameCtx.HdrpSkyCubeArray, EnsureLinearClampSampler())
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpSkyCube:
                    return frameCtx.HdrpSkyCube.IsValid
                        ? new(frameCtx.HdrpSkyCube, EnsureLinearClampSampler())
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpCascadeShadowAtlas:
                    return frameCtx.HdrpDirectionalShadowActive && _hdrpCascadeShadowAtlas.IsValid
                        ? new(_hdrpCascadeShadowAtlas, _hdrpShadowComparisonSampler)
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpPunctualShadowAtlas:
                    return frameCtx.HdrpPunctualShadowActive && _hdrpPunctualShadowAtlas.IsValid
                        ? new(_hdrpPunctualShadowAtlas, _hdrpShadowComparisonSampler)
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpDecalPrepass:
                    return frameCtx.HdrpDecalPrepassActive && _hdrpDecalPrepassTexture.IsValid
                        ? new(_hdrpDecalPrepassTexture, _depthCopy.Sampler)
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpCookieAtlas:
                    return _hdrpCookieAtlas.IsValid && _hdrpCookieTiles.Count > 0
                        ? new(_hdrpCookieAtlas, EnsureLinearClampSampler())
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpAmbientOcclusion:
                    return frameCtx.HdrpSsaoReady && _hdrpAoTexture.IsValid
                        ? new(_hdrpAoTexture, EnsureLinearClampSampler())
                        : tex.StaticTexture;
                default:
                    return tex.StaticTexture;
            }
        }

        private static void ApplyFramePatches(Span<byte> dest, FramePatchSlot[] patches, SceneFrameContext frameCtx)
        {
            var packedAdd = frameCtx.PackedAdditionalLinear;
            var defaultPos = new NumericsVector4(0f, 1f, 0f, 0f);
            var defaultColor = NumericsVector4.Zero;
            var defaultAtten = new NumericsVector4(0f, 1f, 0f, 1f);
            var defaultSpot = new NumericsVector4(0f, 0f, 1f, 0f);
            var defaultOcc = new NumericsVector4(-1f, 0f, 0f, 0f);
            var defaultLayerMask = new NumericsVector4(BitConverter.UInt32BitsToSingle(uint.MaxValue), 0f, 0f, 0f);

            for (int i = 0; i < patches.Length; i++)
            {
                var p = patches[i];
                switch (p.Kind)
                {
                    case FramePatchKind.HeightFog:
                    {
                        string name = p.Name!;
                        if (!frameCtx.Options.EnableFog && name == "AHF_FogIntensity")
                        {
                            WriteVectorRaw(dest, p.Offset, p.Columns, NumericsVector4.Zero);
                            break;
                        }
                        var value = frameCtx.SceneLighting!.Environment!.ShaderVectors[name];
                        if (frameCtx.HeightFog.Volume?.Values.TryGetValue(name, out var local) == true)
                            value = NumericsVector4.Lerp(value, local, frameCtx.HeightFog.Weight);
                        WriteVectorRaw(dest, p.Offset, p.Columns, value);
                        break;
                    }
                    case FramePatchKind.MainLightWorldToShadow:
                    case FramePatchKind.BuiltInWorldToShadow:
                    {
                        var m0 = frameCtx.ShadowActive ? frameCtx.WorldToShadow0 : default;
                        int stride = p.Rows * 16;
                        for (int elem = 0; elem < p.ArraySize; elem++)
                        {
                            var mat = elem == 0 ? m0 : default;
                            WriteMatrixInto(dest, p.Offset + elem * stride, p.Rows, p.Columns, in mat);
                        }
                        break;
                    }
                    case FramePatchKind.BuiltInWorld2Shadow0:
                    {
                        var m0 = frameCtx.ShadowActive ? frameCtx.WorldToShadow0 : default;
                        WriteMatrixInto(dest, p.Offset, p.Rows, p.Columns, in m0);
                        break;
                    }
                    case FramePatchKind.MainLightLayerMask:
                    {
                        uint mask = frameCtx.SceneLighting?.MainLightInfo?.RenderingLayerMask ?? uint.MaxValue;
                        WriteUInt32VectorRaw(dest, p.Offset, p.Columns, mask);
                        break;
                    }
                    case FramePatchKind.AdditionalLightsPosition:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, packedAdd.Positions, defaultPos);
                        break;
                    case FramePatchKind.AdditionalLightsColor:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, packedAdd.Colors, defaultColor);
                        break;
                    case FramePatchKind.AdditionalLightsAttenuation:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, packedAdd.Attenuations, defaultAtten);
                        break;
                    case FramePatchKind.AdditionalLightsSpotDir:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, packedAdd.SpotDirections, defaultSpot);
                        break;
                    case FramePatchKind.AdditionalLightsOcclusionProbes:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, packedAdd.OcclusionProbes, defaultOcc);
                        break;
                    case FramePatchKind.AdditionalLightsLayerMasks:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, packedAdd.LayerMasks, defaultLayerMask);
                        break;
                    case FramePatchKind.ForwardPlusZBins:
                    {
                        int maxBytes = Math.Min(p.ArraySize * 16, dest.Length - p.Offset);
                        if (maxBytes > 0)
                        {
                            dest.Slice(p.Offset, maxBytes).Clear();
                            int copyLen = Math.Min(maxBytes, packedAdd.ZBinBufferBytes.Length);
                            packedAdd.ZBinBufferBytes.AsSpan(0, copyLen).CopyTo(dest.Slice(p.Offset, copyLen));
                        }
                        break;
                    }
                    case FramePatchKind.ForwardPlusTiles:
                    {
                        int maxBytes = Math.Min(p.ArraySize * 16, dest.Length - p.Offset);
                        if (maxBytes > 0)
                        {
                            dest.Slice(p.Offset, maxBytes).Clear();
                            int copyLen = Math.Min(maxBytes, packedAdd.TileBufferBytes.Length);
                            packedAdd.TileBufferBytes.AsSpan(0, copyLen).CopyTo(dest.Slice(p.Offset, copyLen));
                        }
                        break;
                    }
                    case FramePatchKind.ProbeBoxMin:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.ReflectionAtlas?.BoxMin ?? [], default);
                        break;
                    case FramePatchKind.ProbeBoxMax:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.ReflectionAtlas?.BoxMax ?? [], default);
                        break;
                    case FramePatchKind.ProbePosition:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.ReflectionAtlas?.Position ?? [], default);
                        break;
                    case FramePatchKind.ProbeMipScaleOffset:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.ReflectionAtlas?.ScaleOffsets ?? [], default);
                        break;
                    case FramePatchKind.ProbeRotation:
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.ReflectionAtlas?.Rotation ?? [], NumericsVector4.UnitW);
                        break;
                    case FramePatchKind.ProbeCount:
                    {
                        int probeCount = frameCtx.ReflectionAtlas?.Position.Length ?? 0;
                        if (p.ParamType is 0 or 3)
                        {
                            WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(probeCount, 0f, 0f, 0f));
                        }
                        else
                        {
                            WriteUInt32VectorRaw(dest, p.Offset, p.Columns, (uint)probeCount);
                        }
                        break;
                    }
                    case FramePatchKind.FpParams0:
                        WriteVectorRaw(dest, p.Offset, p.Columns, packedAdd.FpParams0);
                        break;
                    case FramePatchKind.FpParams1:
                        WriteVectorRaw(dest, p.Offset, p.Columns, packedAdd.FpParams1);
                        break;
                    case FramePatchKind.FpParams2:
                        WriteVectorRaw(dest, p.Offset, p.Columns, packedAdd.FpParams2);
                        break;
                    case FramePatchKind.HdrpDirectionalLightCount:
                    case FramePatchKind.HdrpWorldDirectionalLightCount:
                        if (p.ParamType is 0 or 3)
                        {
                            WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(frameCtx.HdrpDirectionalLightCount, 0f, 0f, 0f));
                        }
                        else
                        {
                            WriteUInt32VectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpDirectionalLightCount);
                        }
                        break;
                    case FramePatchKind.HdrpIndirectDiffuseMultiplier:
                    {
                        float mult = frameCtx.HasHdrpVolumeState
                            ? frameCtx.HdrpVolumeState.IndirectLighting.IndirectDiffuseMultiplier
                            : 1f;
                        WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(mult, 0f, 0f, 0f));
                        break;
                    }
                    case FramePatchKind.HdrpIndirectDiffuseLayers:
                    {
                        uint layers = frameCtx.HasHdrpVolumeState
                            ? frameCtx.HdrpVolumeState.IndirectLighting.IndirectDiffuseLayers
                            : 255u;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(layers, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, layers);
                        break;
                    }
                    case FramePatchKind.HdrpReflectionMultiplier:
                    {
                        float mult = frameCtx.HasHdrpVolumeState
                            ? frameCtx.HdrpVolumeState.IndirectLighting.ReflectionLightingMultiplier
                            : 1f;
                        WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(mult, 0f, 0f, 0f));
                        break;
                    }
                    case FramePatchKind.HdrpReflectionLayers:
                    {
                        uint layers = frameCtx.HasHdrpVolumeState
                            ? frameCtx.HdrpVolumeState.IndirectLighting.ReflectionLayers
                            : 255u;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(layers, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, layers);
                        break;
                    }
                    case FramePatchKind.HdrpEnvLightSkyEnabled:
                    {
                        uint enabled = frameCtx.HasHdrpLightingIbl ? 1u : 0u;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(enabled, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, enabled);
                        break;
                    }
                    case FramePatchKind.HdrpEnableSkyReflection:
                    {
                        uint enabled = frameCtx.HasHdrpLightingIbl ? 1u : 0u;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(enabled, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, enabled);
                        break;
                    }
                    case FramePatchKind.HdrpCascadeShadowAtlasSize:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpCascadeShadowAtlasSize);
                        break;
                    case FramePatchKind.HdrpShadowAtlasSize:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpShadowAtlasSize);
                        break;
                    case FramePatchKind.HdrpCascadeShadowCount:
                    {
                        uint count = frameCtx.HdrpDirectionalShadowActive ? frameCtx.HdrpCascadeShadowCount : 0u;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(count, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, count);
                        break;
                    }
                    case FramePatchKind.HdrpDirectionalShadowIndex:
                    {
                        int idx = frameCtx.HdrpDirectionalShadowActive ? frameCtx.HdrpDirectionalShadowIndex : -1;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(idx, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, unchecked((uint)idx));
                        break;
                    }
                    case FramePatchKind.HdrpEnableDecalLayers:
                    {
                        uint enabled = frameCtx.HdrpDecalPrepassActive ? 1u : 0u;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(enabled, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, enabled);
                        break;
                    }
                    case FramePatchKind.HdrpFogEnabled:
                    {
                        uint enabled = frameCtx.HdrpFog.Enabled ? 1u : 0u;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(enabled, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, enabled);
                        break;
                    }
                    case FramePatchKind.HdrpFogColorMode:
                    {
                        int mode = frameCtx.HdrpFog.ColorMode;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(mode, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, unchecked((uint)mode));
                        break;
                    }
                    case FramePatchKind.HdrpFogColor:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpFog.FogColor);
                        break;
                    case FramePatchKind.HdrpHeightFogBaseHeight:
                        WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(frameCtx.HdrpFog.HeightFogBaseHeightRWS, 0f, 0f, 0f));
                        break;
                    case FramePatchKind.HdrpHeightFogExponents:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpFog.HeightFogExponents);
                        break;
                    case FramePatchKind.HdrpHeightFogBaseExtinction:
                        WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(frameCtx.HdrpFog.HeightFogBaseExtinction, 0f, 0f, 0f));
                        break;
                    case FramePatchKind.HdrpHeightFogBaseScattering:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpFog.HeightFogBaseScattering);
                        break;
                    case FramePatchKind.HdrpMaxFogDistance:
                        WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(frameCtx.HdrpFog.MaxFogDistance, 0f, 0f, 0f));
                        break;
                    case FramePatchKind.HdrpMipFogParameters:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpFog.MipFogParameters);
                        break;
                    case FramePatchKind.HdrpShapeParamsAndMaxScatterDists:
                        if (frameCtx.HdrpDpShapeParams != null)
                            WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.HdrpDpShapeParams, new NumericsVector4(16777216f, 16777216f, 16777216f, 0f));
                        break;
                    case FramePatchKind.HdrpTransmissionTintsAndFresnel0:
                        if (frameCtx.HdrpDpTransmissionTints != null)
                            WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.HdrpDpTransmissionTints, new NumericsVector4(0f, 0f, 0f, 0.04f));
                        break;
                    case FramePatchKind.HdrpWorldScalesAndThicknessRemaps:
                        if (frameCtx.HdrpDpWorldScales != null)
                            WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.HdrpDpWorldScales, new NumericsVector4(1f, 0f, 0f, 1f));
                        break;
                    case FramePatchKind.HdrpDualLobeAndDiffusePower:
                        if (frameCtx.HdrpDpDualLobe != null)
                            WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.HdrpDpDualLobe, new NumericsVector4(1f, 1f, 0f, 0f));
                        break;
                    case FramePatchKind.HdrpDiffusionProfileHashTable:
                        if (frameCtx.HdrpDpHashTable != null)
                            WriteUInt32Array(dest, p.Offset, p.Columns, p.ArraySize, frameCtx.HdrpDpHashTable);
                        break;
                    case FramePatchKind.HdrpDiffusionProfileCount:
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(frameCtx.HdrpDpCount, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpDpCount);
                        break;
                    case FramePatchKind.HdrpTexturingModeFlags:
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(BitConverter.UInt32BitsToSingle(frameCtx.HdrpDpTexturingModeFlags), 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpDpTexturingModeFlags);
                        break;
                    case FramePatchKind.HdrpTransmissionFlags:
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(BitConverter.UInt32BitsToSingle(frameCtx.HdrpDpTransmissionFlags), 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpDpTransmissionFlags);
                        break;
                    case FramePatchKind.HdrpCookieAtlasSize:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpCookieAtlasSize);
                        break;
                    case FramePatchKind.HdrpCookieAtlasData:
                        WriteVectorRaw(dest, p.Offset, p.Columns, frameCtx.HdrpCookieAtlasData);
                        break;
                    case FramePatchKind.HdrpAmbientOcclusionParam:
                    {
                        float directStrength = frameCtx.IsHdrpScene
                            ? (frameCtx.HdrpSsaoReady && frameCtx.HasHdrpVolumeState
                                ? Math.Clamp(frameCtx.HdrpVolumeState.AmbientOcclusion.DirectLightingStrength, 0f, 1f)
                                : 0f)
                            : (frameCtx.UrpSsaoReady
                                ? Math.Clamp(frameCtx.UrpSsaoDirectLightingStrength, 0f, 1f)
                                : 0f);
                        WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(0f, 0f, 0f, directStrength));
                        break;
                    }
                }
            }
        }

        private static void WriteUInt32Array(Span<byte> dest, int offset, byte columns, int arraySize, uint[] source)
        {
            if (offset < 0 || offset >= dest.Length || arraySize <= 0 || columns == 0)
            {
                return;
            }
            int elemBytes = columns * sizeof(uint);
            for (int elem = 0; elem < arraySize; elem++)
            {
                int pos = offset + elem * 16;
                if (pos + elemBytes > dest.Length) break;
                dest.Slice(pos, elemBytes).Clear();
                uint val = (uint)elem < (uint)source.Length ? source[elem] : 0u;
                BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(pos, sizeof(uint)), val);
            }
        }

        private static void WriteUInt32VectorRaw(Span<byte> dest, int offset, byte columns, uint x)
        {
            int byteLength = columns * sizeof(uint);
            if (offset >= 0 && offset + byteLength <= dest.Length && columns >= 1)
            {
                dest.Slice(offset, byteLength).Clear();
                BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(offset, sizeof(uint)), x);
            }
        }

        internal static void WriteVectorArray(
            Span<byte> dest,
            int offset,
            byte columns,
            int arraySize,
            NumericsVector4[] source,
            NumericsVector4 fallback)
        {
            if (offset < 0 || offset >= dest.Length || arraySize <= 0 || columns == 0)
            {
                return;
            }

            if (columns == 4)
            {
                int maxElems = Math.Min(arraySize, (dest.Length - offset) >> 4);
                if (maxElems <= 0)
                {
                    return;
                }

                int copyElems = Math.Min(maxElems, source.Length);
                if (copyElems > 0)
                {
                    MemoryMarshal.AsBytes(source.AsSpan(0, copyElems)).CopyTo(dest.Slice(offset, copyElems << 4));
                }

                int tailElems = maxElems - copyElems;
                if (tailElems > 0)
                {
                    var tailBytes = dest.Slice(offset + (copyElems << 4), tailElems << 4);
                    if (fallback == NumericsVector4.Zero)
                    {
                        tailBytes.Clear();
                    }
                    else
                    {
                        MemoryMarshal.Cast<byte, NumericsVector4>(tailBytes).Fill(fallback);
                    }
                }
                return;
            }

            int byteLength = columns * sizeof(float);
            for (int elem = 0; elem < arraySize; elem++)
            {
                int pos = offset + (elem << 4);
                if (pos + byteLength > dest.Length) break;
                var v = elem < source.Length ? source[elem] : fallback;
                MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in v, 1))[..byteLength].CopyTo(dest.Slice(pos, byteLength));
            }
        }

        private static void WriteVectorRaw(Span<byte> dest, int offset, byte columns, NumericsVector4 value)
        {
            int byteLength = columns * sizeof(float);
            if (offset >= 0 && offset + byteLength <= dest.Length)
            {
                MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in value, 1))[..byteLength].CopyTo(dest.Slice(offset, byteLength));
            }
        }

        private static void WriteMatrixInto(Span<byte> dest, int offset, byte rows, byte columns, in NumericsMatrix4x4 matrix)
        {
            if (offset < 0 || offset + rows * 16 > dest.Length)
            {
                return;
            }
            if (rows == 4 && columns == 4)
            {
                MemoryMarshal.Write(dest[offset..], in matrix);
            }
            else
            {
                var matrixBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in matrix, 1));
                int rowBytes = columns * sizeof(float);
                for (int r = 0; r < rows; r++)
                {
                    matrixBytes.Slice(r * 16, rowBytes).CopyTo(dest.Slice(offset + r * 16, rowBytes));
                }
            }
        }

        private void UpdateStagePerDrawBuffers(
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            bool rebindSlot,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear)
        {
            var unusedBindState = default(PassBindState);
            UpdateStagePerDrawBuffersCore(stage, kind, ref cache, view, projection, rebindSlot, frameCtx, ref drawCtx, isLinear,
                ref unusedBindState, trackBindState: false, drawSeq: 0);
        }

        private void UpdateStagePerDrawBuffers(
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            bool rebindSlot,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear,
            ref PassBindState bindState,
            long drawSeq = 0) =>
            UpdateStagePerDrawBuffersCore(stage, kind, ref cache, view, projection, rebindSlot, frameCtx, ref drawCtx, isLinear,
                ref bindState, trackBindState: true, drawSeq: drawSeq);

        private void UpdateStagePerDrawBuffersCore(
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            bool rebindSlot,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear,
            ref PassBindState bindState,
            bool trackBindState,
            long drawSeq)
        {
            var perDraw = stage.PerDrawBuffers;
            for (int i = 0; i < perDraw.Length; i++)
            {
                UpdateSinglePerDrawBufferCore(perDraw[i], kind, ref cache, view, projection, rebindSlot, frameCtx, ref drawCtx, isLinear, ref bindState, trackBindState, drawSeq);
            }
        }

        private void UpdateSinglePerDrawBufferCore(
            CompiledConstantBuffer cb,
            ShaderPreviewProgramKind kind,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            bool rebindSlot,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear,
            ref PassBindState bindState,
            bool trackBindState,
            long drawSeq)
        {
            if (cb.SharedShadowLayer is { } slGroup)
            {
                byte shadowState = cb.HasMainLightShadowParams
                    ? (!frameCtx.Options.UnifiedMode
                        ? (byte)0
                        : (frameCtx.ShadowActive && drawCtx.Draw.ReceiveShadows != 0 ? (byte)2 : (byte)1))
                    : (byte)0;
                uint layerMask = cb.HasRenderingLayer ? drawCtx.Draw.RenderingLayerMask : 0u;
                bool requiresPerFrame = cb.NeedsFrameRefresh || cb.HasMainLightShadowParams;
                var variantKey = (shadowState, layerMask);
                GpuBufferHandle boundHandle;
                bool uploaded = false;

                if (slGroup.Variants.TryGetValue(variantKey, out var variant))
                {
                    bool valid = requiresPerFrame
                        ? variant.LastUploadedFrameId == frameCtx.FrameId
                        : variant.HasUploadedStaticState;
                    if (!valid)
                    {
                        var slDest = slGroup.ScratchData.AsSpan();
                        slGroup.BaseData.AsSpan().CopyTo(slDest);
                        if (cb.PerDrawVectors is { Length: > 0 } slVectors)
                        {
                            for (int s = 0; s < slVectors.Length; s++)
                            {
                                PatchPerDrawVector(slDest, in slVectors[s], in cache, frameCtx, ref drawCtx, isLinear);
                            }
                        }
                        _device.UpdateBuffer<byte>(variant.GpuBuffer, slDest);
                        variant.LastUploadedFrameId = frameCtx.FrameId;
                        variant.HasUploadedStaticState = true;
                        uploaded = true;
                    }
                    boundHandle = variant.GpuBuffer;
                }
                else if (slGroup.Variants.Count < SharedShadowLayerBufferGroup.MaxCachedVariants)
                {
                    var slDest = slGroup.ScratchData.AsSpan();
                    slGroup.BaseData.AsSpan().CopyTo(slDest);
                    if (cb.PerDrawVectors is { Length: > 0 } slVectors)
                    {
                        for (int s = 0; s < slVectors.Length; s++)
                        {
                            PatchPerDrawVector(slDest, in slVectors[s], in cache, frameCtx, ref drawCtx, isLinear);
                        }
                    }
                    var gpuBuf = _device.CreateBuffer<byte>(slDest, PreviewBufferKind.Constant, mutable: true);
                    var created = new SharedShadowLayerVariant(gpuBuf)
                    {
                        LastUploadedFrameId = frameCtx.FrameId,
                        HasUploadedStaticState = true
                    };
                    slGroup.Variants.Add(variantKey, created);
                    boundHandle = gpuBuf;
                    uploaded = true;
                }
                else
                {
                    var slDest = slGroup.ScratchData.AsSpan();
                    slGroup.BaseData.AsSpan().CopyTo(slDest);
                    if (cb.PerDrawVectors is { Length: > 0 } slVectors)
                    {
                        for (int s = 0; s < slVectors.Length; s++)
                        {
                            PatchPerDrawVector(slDest, in slVectors[s], in cache, frameCtx, ref drawCtx, isLinear);
                        }
                    }
                    if (!slGroup.FallbackGpuBuffer.IsValid)
                    {
                        slGroup.FallbackGpuBuffer = _device.CreateBuffer<byte>(slDest, PreviewBufferKind.Constant, mutable: true);
                    }
                    else
                    {
                        _device.UpdateBuffer<byte>(slGroup.FallbackGpuBuffer, slDest);
                    }
                    boundHandle = slGroup.FallbackGpuBuffer;
                    uploaded = true;
                }

                SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, boundHandle, forceRebind: rebindSlot && uploaded);
                return;
            }

            if (cb.SharedPerDraw is { } sharedPerDraw)
            {
                if (drawSeq != 0 && sharedPerDraw.LastUploadedDrawSeq == drawSeq)
                {
                    if (rebindSlot)
                    {
                        SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, sharedPerDraw.GpuBuffer, forceRebind: true);
                    }
                    return;
                }

                var spDest = sharedPerDraw.ScratchData.AsSpan();
                sharedPerDraw.BaseData.AsSpan().CopyTo(spDest);

                if (sharedPerDraw.MergedPerDrawMatrices is { Length: > 0 } spMatrixSlots)
                {
                    for (int s = 0; s < spMatrixSlots.Length; s++)
                    {
                        var slot = spMatrixSlots[s];
                        NumericsMatrix4x4 matrix = slot.Kind switch
                        {
                            PerDrawMatrixKind.WorldToLight => drawCtx.ForwardAddWorldToLight,
                            PerDrawMatrixKind.HdrpDecalNormalToWorld => drawCtx.HdrpDecalNormalToWorld,
                            _ => ResolvePerDrawMatrix(slot.Kind, ref cache, view, projection)
                        };
                        WriteMatrixInto(spDest, slot.Offset, slot.Rows, slot.Columns, in matrix);
                    }
                }

                if (sharedPerDraw.MergedPerDrawVectors is { Length: > 0 } spVectorSlots)
                {
                    for (int s = 0; s < spVectorSlots.Length; s++)
                    {
                        PatchPerDrawVector(spDest, in spVectorSlots[s], in cache, frameCtx, ref drawCtx, isLinear);
                    }
                }

                PatchPerDrawPreviousMatrices(spDest, sharedPerDraw.MergedBuffer, ref cache, in drawCtx);

                _device.UpdateBuffer<byte>(sharedPerDraw.GpuBuffer, spDest);
                sharedPerDraw.LastUploadedDrawSeq = drawSeq;
                if (rebindSlot)
                {
                    SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, sharedPerDraw.GpuBuffer, forceRebind: true);
                }
                return;
            }

            if (cb.IsShadowOrLayerOnly)
            {
                byte shadowState = (cb.HasMainLightShadowParams && frameCtx.Options.UnifiedMode && frameCtx.ShadowActive && drawCtx.Draw.ReceiveShadows != 0)
                    ? (byte)2
                    : (byte)1;
                uint layerMask = cb.HasRenderingLayer ? drawCtx.Draw.RenderingLayerMask : 0u;
                bool frameValid = !(cb.NeedsFrameRefresh || cb.HasMainLightShadowParams)
                    ? cb.HasUploadedStaticState
                    : cb.LastUploadedStateFrameId == frameCtx.FrameId;
                if (frameValid
                    && (!cb.HasMainLightShadowParams || cb.LastUploadedShadowState == shadowState)
                    && (!cb.HasRenderingLayer || cb.LastUploadedRenderingLayerMask == layerMask))
                {
                    if (rebindSlot)
                    {
                        SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, cb.GpuBuffer, forceRebind: true);
                    }
                    return;
                }
                cb.HasUploadedStaticState = true;
                cb.LastUploadedStateFrameId = frameCtx.FrameId;
                cb.LastUploadedShadowState = shadowState;
                cb.LastUploadedRenderingLayerMask = layerMask;
            }

            var dest = cb.ScratchData!.AsSpan();
            cb.BaseData!.AsSpan().CopyTo(dest);

            if (cb.PerDrawMatrices is { Length: > 0 } matrixSlots)
            {
                for (int s = 0; s < matrixSlots.Length; s++)
                {
                    var slot = matrixSlots[s];
                    NumericsMatrix4x4 matrix = slot.Kind switch
                    {
                        PerDrawMatrixKind.WorldToLight => drawCtx.ForwardAddWorldToLight,
                        PerDrawMatrixKind.HdrpDecalNormalToWorld => drawCtx.HdrpDecalNormalToWorld,
                        _ => ResolvePerDrawMatrix(slot.Kind, ref cache, view, projection)
                    };
                    WriteMatrixInto(dest, slot.Offset, slot.Rows, slot.Columns, in matrix);
                }
            }

            if (cb.PerDrawVectors is { Length: > 0 } vectorSlots)
            {
                for (int s = 0; s < vectorSlots.Length; s++)
                {
                    var slot = vectorSlots[s];
                    PatchPerDrawVector(dest, in slot, in cache, frameCtx, ref drawCtx, isLinear);
                }
            }

            PatchPerDrawPreviousMatrices(dest, cb.Buffer, ref cache, in drawCtx);

            _device.UpdateBuffer<byte>(cb.GpuBuffer, dest);
            if (rebindSlot)
            {
                SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, cb.GpuBuffer, forceRebind: true);
            }
        }

        private void PatchPerDrawVector(
            Span<byte> dest,
            in PerDrawVectorSlot slot,
            in DrawMatrixCache cache,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear)
        {
            switch (slot.Kind)
            {
                case PerDrawVectorKind.MainLightShadowParams:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        var shadowParams = frameCtx.ShadowActive && drawCtx.Draw.ReceiveShadows != 0
                            ? frameCtx.PackedShadows.ShadowParams
                            : NumericsVector4.Zero;
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, shadowParams);
                    }
                    break;
                case PerDrawVectorKind.RenderingLayer:
                    WriteUInt32VectorRaw(dest, slot.Offset, slot.Columns, drawCtx.Draw.RenderingLayerMask);
                    break;
                case PerDrawVectorKind.WorldTransformParams:
                    WriteVectorRaw(dest, slot.Offset, slot.Columns, new NumericsVector4(0f, 0f, 0f, cache.IsMirrored ? -1f : 1f));
                    break;
                case PerDrawVectorKind.LightmapST:
                    WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.LightmapST);
                    break;
                case PerDrawVectorKind.LightmapHdr:
                    if (drawCtx.Lightmap != null)
                    {
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, isLinear ? drawCtx.Lightmap.HdrLinear : drawCtx.Lightmap.HdrGamma);
                    }
                    break;
                case PerDrawVectorKind.LightData:
                    EnsureUrpPerObjectLightIndices(frameCtx, ref drawCtx);
                    WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.UrpLightData);
                    break;
                case PerDrawVectorKind.LightIndices:
                    EnsureUrpPerObjectLightIndices(frameCtx, ref drawCtx);
                    if (slot.ArraySize >= 1) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.UrpLightIndices0);
                    if (slot.ArraySize >= 2) WriteVectorRaw(dest, slot.Offset + 16, slot.Columns, drawCtx.UrpLightIndices1);
                    break;
                case PerDrawVectorKind.SpecCube0Hdr:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, isLinear ? drawCtx.SpecCubeHdrLinear : drawCtx.SpecCubeHdrGamma);
                    }
                    break;
                case PerDrawVectorKind.SpecCube0BoxMin:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCubeBoxMin);
                    break;
                case PerDrawVectorKind.SpecCube0BoxMax:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCubeBoxMax);
                    break;
                case PerDrawVectorKind.SpecCube0ProbePosition:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCubeProbePos);
                    break;
                case PerDrawVectorKind.SpecCube0Rotation:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCubeRotation);
                    break;
                case PerDrawVectorKind.SpecCube1Hdr:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, isLinear ? drawCtx.SpecCube1HdrLinear : drawCtx.SpecCube1HdrGamma);
                    }
                    break;
                case PerDrawVectorKind.SpecCube1BoxMin:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCube1BoxMin);
                    break;
                case PerDrawVectorKind.SpecCube1BoxMax:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCube1BoxMax);
                    break;
                case PerDrawVectorKind.SpecCube1ProbePosition:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCube1ProbePos);
                    break;
                case PerDrawVectorKind.SpecCube1Rotation:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCube1Rotation);
                    break;
                case PerDrawVectorKind.BuiltIn4LightPosX0:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightPosX0);
                    }
                    break;
                case PerDrawVectorKind.BuiltIn4LightPosY0:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightPosY0);
                    }
                    break;
                case PerDrawVectorKind.BuiltIn4LightPosZ0:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightPosZ0);
                    }
                    break;
                case PerDrawVectorKind.BuiltIn4LightAtten0:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightAtten0);
                    }
                    break;
                case PerDrawVectorKind.BuiltInLightColorArray:
                    if (frameCtx.Options.UnifiedMode && frameCtx.HasDynamicAdditionalLights)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        var vl = drawCtx.BuiltInVertexLights;
                        if (slot.ArraySize >= 1) WriteVectorRaw(dest, slot.Offset, slot.Columns, vl.LightColor0);
                        if (slot.ArraySize >= 2) WriteVectorRaw(dest, slot.Offset + 16, slot.Columns, vl.LightColor1);
                        if (slot.ArraySize >= 3) WriteVectorRaw(dest, slot.Offset + 32, slot.Columns, vl.LightColor2);
                        if (slot.ArraySize >= 4) WriteVectorRaw(dest, slot.Offset + 48, slot.Columns, vl.LightColor3);
                    }
                    break;
                case PerDrawVectorKind.BuiltInLightColor0:
                    if (frameCtx.Options.UnifiedMode && frameCtx.HasDynamicAdditionalLights)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightColor0);
                    }
                    break;
                case PerDrawVectorKind.BuiltInLightColor1:
                    if (frameCtx.Options.UnifiedMode && frameCtx.HasDynamicAdditionalLights)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightColor1);
                    }
                    break;
                case PerDrawVectorKind.BuiltInLightColor2:
                    if (frameCtx.Options.UnifiedMode && frameCtx.HasDynamicAdditionalLights)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightColor2);
                    }
                    break;
                case PerDrawVectorKind.BuiltInLightColor3:
                    if (frameCtx.Options.UnifiedMode && frameCtx.HasDynamicAdditionalLights)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightColor3);
                    }
                    break;
                case PerDrawVectorKind.ForwardAddLightPos:
                    if (drawCtx.IsForwardAddPass) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.ForwardAddLightPos);
                    break;
                case PerDrawVectorKind.ForwardAddLightColor:
                    if (drawCtx.IsForwardAddPass) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.ForwardAddLightColor);
                    break;
                case PerDrawVectorKind.HdrpDecalLayerMask:
                    WriteUInt32VectorRaw(dest, slot.Offset, slot.Columns, drawCtx.HdrpDecalLayerMask);
                    break;
            }
        }

        private void EnsureUrpPerObjectLightIndices(SceneFrameContext frameCtx, ref DrawContext drawCtx)
        {
            if (drawCtx.HasUrpLightIndices) return;
            if (frameCtx.PackedAdditionalLinear.Count <= 0 || !drawCtx.SpecCube.Image.IsValid)
            {
                drawCtx.UrpLightData = new NumericsVector4(0f, 0f, 1f, 0f);
                drawCtx.UrpLightIndices0 = NumericsVector4.Zero;
                drawCtx.UrpLightIndices1 = NumericsVector4.Zero;
                drawCtx.HasUrpLightIndices = true;
                return;
            }

            int itemIndex = drawCtx.Draw.ItemIndex;
            if (_perObjectLightIndicesCache.TryGetValue(itemIndex, out var cached)
                && cached.WorldCenterLH == drawCtx.WorldCenterLH)
            {
                drawCtx.UrpLightData = cached.LightData;
                drawCtx.UrpLightIndices0 = cached.LightIndices0;
                drawCtx.UrpLightIndices1 = cached.LightIndices1;
                drawCtx.HasUrpLightIndices = true;
                return;
            }

            UrpRenderPipelineProvider.ComputePerObjectLightIndices(
                frameCtx.PackedAdditionalLinear,
                drawCtx.WorldCenterLH,
                out drawCtx.UrpLightData,
                out drawCtx.UrpLightIndices0,
                out drawCtx.UrpLightIndices1);
            _perObjectLightIndicesCache[itemIndex] = new CachedPerObjectLightIndices(
                drawCtx.WorldCenterLH,
                drawCtx.UrpLightData,
                drawCtx.UrpLightIndices0,
                drawCtx.UrpLightIndices1);
            drawCtx.HasUrpLightIndices = true;
        }

        private static void EnsureBuiltInVertexLights(SceneFrameContext frameCtx, ref DrawContext drawCtx, bool isLinear)
        {
            if (drawCtx.HasBuiltInVertexLights) return;
            drawCtx.BuiltInVertexLights = BuiltInRenderPipelineProvider.PackVertexLights(
                frameCtx.SceneLighting?.AdditionalLights,
                drawCtx.WorldCenterLH,
                linearColorSpace: isLinear);
            drawCtx.HasBuiltInVertexLights = true;
        }

        private static NumericsMatrix4x4 ResolvePerDrawMatrix(
            PerDrawMatrixKind kind,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection)
        {
            switch (kind)
            {
                case PerDrawMatrixKind.ObjectToWorld:
                    return cache.World;
                case PerDrawMatrixKind.WorldToObject:
                    if (!cache.HasInverseWorld)
                    {
                        cache.InverseWorld = NumericsMatrix4x4.Invert(cache.World, out var inv) ? inv : NumericsMatrix4x4.Identity;
                        cache.HasInverseWorld = true;
                    }
                    return cache.InverseWorld;
                case PerDrawMatrixKind.ModelView:
                    if (!cache.HasModelView)
                    {
                        cache.ModelView = cache.World * view;
                        cache.HasModelView = true;
                    }
                    return cache.ModelView;
                case PerDrawMatrixKind.ModelViewProjection:
                    if (!cache.HasModelViewProjection)
                    {
                        if (!cache.HasModelView)
                        {
                            cache.ModelView = cache.World * view;
                            cache.HasModelView = true;
                        }
                        cache.ModelViewProjection = cache.ModelView * projection;
                        cache.HasModelViewProjection = true;
                    }
                    return cache.ModelViewProjection;
                case PerDrawMatrixKind.InverseTransposeModelView:
                    if (!cache.HasInverseTransposeModelView)
                    {
                        if (!cache.HasModelView)
                        {
                            cache.ModelView = cache.World * view;
                            cache.HasModelView = true;
                        }
                        var invMv = NumericsMatrix4x4.Invert(cache.ModelView, out var inv) ? inv : NumericsMatrix4x4.Identity;
                        cache.InverseTransposeModelView = NumericsMatrix4x4.Transpose(invMv);
                        cache.HasInverseTransposeModelView = true;
                    }
                    return cache.InverseTransposeModelView;
                default:
                    return NumericsMatrix4x4.Identity;
            }
        }

        private GpuBufferHandle GetOrCreateSharedDynamicPerDrawBuffer(ShaderPreviewProgramKind stageKind, int slot, int alignedSize)
        {
            var key = (stageKind, slot, alignedSize);
            if (!_sharedDynamicPerDrawBuffers.TryGetValue(key, out var handle))
            {
                handle = _device.CreateBuffer<byte>(new byte[alignedSize], PreviewBufferKind.Constant, mutable: true);
                _sharedDynamicPerDrawBuffers.Add(key, handle);
            }
            return handle;
        }
    }
}
