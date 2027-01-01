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

internal sealed partial class ShaderPreviewRenderer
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
            var (_, _, vpW, vpH, _) = ResolveCameraViewport(sceneLighting, width, height);
            var screen = new NumericsVector4(vpW, vpH, 1f + 1f / vpW, 1f + 1f / vpH);
            values["_ScreenParams"] = screen;
            values["_ScaledScreenParams"] = screen;
            values["_ScreenSize"] = new NumericsVector4(vpW, vpH, 1f / vpW, 1f / vpH);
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
            var (_, _, vpW, vpH, _) = ResolveCameraViewport(sceneLighting, width, height);
            var screen = new NumericsVector4(vpW, vpH, 1f + 1f / vpW, 1f + 1f / vpH);
            values["_ScreenParams"] = screen;
            values["_ScaledScreenParams"] = screen;
            values["_ScreenSize"] = new NumericsVector4(vpW, vpH, 1f / vpW, 1f / vpH);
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
            var (_, _, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, width, height);
            var screen = new NumericsVector4(vpW, vpH, 1f + 1f / vpW, 1f + 1f / vpH);
            values["_ScreenParams"] = screen;
            values["_ScaledScreenParams"] = screen;
            values["_ScreenSize"] = new NumericsVector4(vpW, vpH, 1f / vpW, 1f / vpH);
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
            values["_LightColor0"] = new NumericsVector4(mainColor, mainInfo?.IsSubtractive == true ? 0f : 1f);

            // Real L2/Trilight/Flat/Studio SH (always linear in Unity; UNITY_COLORSPACE_GAMMA shaders convert after evaluation).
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
            values["_GlossyEnvironmentColor"] = new NumericsVector4(eqUniform, 1f);
            values["glossyEnvironmentColor"] = new NumericsVector4(eqUniform, 1f);
            values["unity_IndirectSpecColor"] = new NumericsVector4(eqUniform, 1f);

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

            // Built-in shadow data: _LightShadowData.x = 1 - shadowStrength, zw = fade scale/bias
            float biShadowUnshadowed = frameCtx.ShadowActive ? Math.Clamp(1f - frameCtx.MainLightShadowStrength, 0f, 1f) : 1f;
            if (frameCtx.HasMainShadowCascades && frameCtx.ShadowActive)
            {
                var cascades = frameCtx.MainShadowCascades;
                values["_LightShadowData"] = new NumericsVector4(biShadowUnshadowed, 0f, cascades.ShadowFadeScale, cascades.ShadowFadeBias);
                values["unity_ShadowSplitSpheres0"] = cascades.SplitSphere0;
                values["unity_ShadowSplitSpheres1"] = cascades.SplitSphere1;
                values["unity_ShadowSplitSpheres2"] = cascades.SplitSphere2;
                values["unity_ShadowSplitSpheres3"] = cascades.SplitSphere3;
                values["unity_ShadowSplitSqRadii"] = cascades.SplitSqRadii;
                values["_LightSplitsNear"] = cascades.LightSplitsNear;
                values["_LightSplitsFar"] = cascades.LightSplitsFar;
                values["_MainLightShadowFadeParams"] = cascades.ShadowFadeParams;
                values["unity_ShadowFadeCenterAndType"] = new NumericsVector4(frameCtx.Eye, 1f);
            }
            else
            {
                values["_LightShadowData"] = new NumericsVector4(biShadowUnshadowed, 0f, 0f, 0f);
                values["unity_ShadowFadeCenterAndType"] = NumericsVector4.Zero;
                values["unity_ShadowSplitSpheres0"] = NumericsVector4.Zero;
                values["unity_ShadowSplitSpheres1"] = NumericsVector4.Zero;
                values["unity_ShadowSplitSpheres2"] = NumericsVector4.Zero;
                values["unity_ShadowSplitSpheres3"] = NumericsVector4.Zero;
                values["unity_ShadowSplitSqRadii"] = NumericsVector4.Zero;
                values["_LightSplitsNear"] = new NumericsVector4(frameCtx.Near, frameCtx.Far, frameCtx.Far, frameCtx.Far);
                values["_LightSplitsFar"] = new NumericsVector4(frameCtx.Far, 0f, 0f, 0f);
                values.Remove("_MainLightShadowFadeParams");
            }
            if (frameCtx.SceneLighting?.Environment is { HasRenderSettings: true } env)
            {
                var sub = isLinear ? SrgbVectorToLinear(env.SubtractiveShadowColor) : env.SubtractiveShadowColor;
                var subVec = new NumericsVector4(sub, 1f);
                values["_SubtractiveShadowColor"] = subVec;
                values["unity_ShadowColor"] = subVec;
            }
            else
            {
                values.Remove("_SubtractiveShadowColor");
                values.Remove("unity_ShadowColor");
            }

            // Additional lights count + Forward+ params (full light count when Forward+/Clustered is active)
            int visibleAdditionalLightCount = frameCtx.UrpForwardPlusActive
                ? frameCtx.PackedAdditionalLinear.Count
                : Math.Min(frameCtx.PackedAdditionalLinear.Count, UrpRenderPipelineProvider.MaxPerObjectAdditionalLights);
            values["_AdditionalLightsCount"] = new NumericsVector4(visibleAdditionalLightCount, 0f, 0f, 0f);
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
            var mainLightColor = SanitizeColor(lighting.KeyLightColor * keyScale);
            var fillColor = SanitizeColor(lighting.FillLightColor * 0.55f);
            var ambient = SanitizeColor(lighting.AmbientColor);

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
            values["_GlossyEnvironmentColor"] = new NumericsVector4(equatorUniform, 1f);
            values["glossyEnvironmentColor"] = new NumericsVector4(equatorUniform, 1f);
            values["unity_IndirectSpecColor"] = new NumericsVector4(equatorUniform, 1f);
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

        private static NumericsVector3 SanitizeColor(NumericsVector3 color, float maxChannel = float.MaxValue) => new(
            float.IsFinite(color.X) ? Math.Clamp(color.X, 0f, maxChannel) : 0f,
            float.IsFinite(color.Y) ? Math.Clamp(color.Y, 0f, maxChannel) : 0f,
            float.IsFinite(color.Z) ? Math.Clamp(color.Z, 0f, maxChannel) : 0f);

        private static NumericsVector3 ToSrgbVector(NumericsVector3 linear) => new(
            LinearToSrgbExtendedChannel(linear.X),
            LinearToSrgbExtendedChannel(linear.Y),
            LinearToSrgbExtendedChannel(linear.Z));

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
            if (trackBindState && CanTrackConstantBufferSlots)
            {
                var binding = new BoundCbSlot(handle.Id, -1, -1);
                if (kind == ShaderPreviewProgramKind.Vertex && (uint)slot < 16u)
                {
                    if (!forceRebind && bindState.LastVsCbIds[slot] == binding)
                    {
                        return;
                    }
                    bindState.LastVsCbIds[slot] = binding;
                }
                else if (kind == ShaderPreviewProgramKind.Pixel && (uint)slot < 16u)
                {
                    if (!forceRebind && bindState.LastPsCbIds[slot] == binding)
                    {
                        return;
                    }
                    bindState.LastPsCbIds[slot] = binding;
                }
            }
            _device.SetConstantBuffer(kind, slot, handle);
        }

        private void SetConstantBufferRangeTracked(
            ref PassBindState bindState,
            bool trackBindState,
            ShaderPreviewProgramKind kind,
            int slot,
            GpuBufferHandle handle,
            int byteOffset,
            int byteSize,
            bool forceRebind = false)
        {
            if (trackBindState && CanTrackConstantBufferSlots)
            {
                var binding = new BoundCbSlot(handle.Id, byteOffset, byteSize);
                if (kind == ShaderPreviewProgramKind.Vertex && (uint)slot < 16u)
                {
                    if (!forceRebind && bindState.LastVsCbIds[slot] == binding)
                    {
                        return;
                    }
                    bindState.LastVsCbIds[slot] = binding;
                }
                else if (kind == ShaderPreviewProgramKind.Pixel && (uint)slot < 16u)
                {
                    if (!forceRebind && bindState.LastPsCbIds[slot] == binding)
                    {
                        return;
                    }
                    bindState.LastPsCbIds[slot] = binding;
                }
            }
            _device.SetConstantBufferRange(kind, slot, handle, byteOffset, byteSize);
        }

        // In translated D3D11 passes the same Unity slot can refer to a different
        // hardware register in each program. The device shadows the effective slot.
        private bool CanTrackConstantBufferSlots => _device.BackendKind is ShaderPreviewBackendKind.Vulkan or ShaderPreviewBackendKind.Direct3D12 ||
            _device.BackendKind == ShaderPreviewBackendKind.Direct3D11 && !_device.TranslatesSpirvGraphics;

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
                ApplyFramePatches(dest, framePatches, frameCtx, scene.LinearColorSpace);
            }

            ApplyTemporalAndEffectsFramePatches(dest, targetBuffer, frameCtx);
        }
    }
}
