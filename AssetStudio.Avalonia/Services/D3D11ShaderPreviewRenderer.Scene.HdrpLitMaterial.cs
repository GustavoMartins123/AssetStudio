#nullable enable
using System;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private sealed class HdrpLitResources(HdrpLitMaterial material)
        {
            public readonly HdrpLitMaterial Material = material;
            public readonly GpuTextureHandle[] Textures = new GpuTextureHandle[UsesLayerMapping(material) ? 15 : 10];
            public bool UsesLayeredPass => Textures.Length == 15;
            public GpuBufferHandle Constants;
            public Vec4[]? ProfileConstants;
            public int ProfileVersion;
        }

        internal bool StrictDiffusionProfiles { get; set; }
        private int _hdrpLitProfileVersion;
        private readonly System.Collections.Generic.HashSet<uint> _warnedMissingDiffusionProfiles = new();

        private static bool UsesLayerMapping(HdrpLitMaterial material)
        {
            if (material.Feature != HdrpLitFeature.Layered) return false;
            if (material.HeightBlend || material.MainLayerInfluence || material.LayerMaskMapping is 4 or 5)
                return true;
            foreach (var layer in material.Layers)
                if (layer.Mapping is 4 or 5) return true;
            return false;
        }

        internal static float PackHdrpEmissiveFlags(bool applyEmissiveIntensity, bool applyLiveInverseExposure)
        {
            uint flags = 0u;
            if (applyEmissiveIntensity) flags |= 1u;
            if (applyLiveInverseExposure) flags |= 2u;
            return flags;
        }

        private HdrpLitResources CreateHdrpLitResources(HdrpLitMaterial material, HdrpLitTexture[] maps, bool emissionPreScaledOnCpu = true)
        {
            if (maps.Length != material.Maps.Length)
                throw new InvalidOperationException("The HDRP material is missing assigned textures.");
            var resources = new HdrpLitResources(material);
            int activeMaps = 0;
            for (int i = 0; i < maps.Length; i++)
            {
                var map = maps[i];
                var expected = material.Maps[i];
                if (map.Slot != expected.Slot || map.Srgb != expected.Srgb || (uint)map.Slot >= resources.Textures.Length ||
                    (activeMaps & (1 << map.Slot)) != 0 || (map.Texture == null && map.TextureIndex < 0))
                    throw new InvalidOperationException($"Invalid HDRP texture binding for {expected.Property}.");
                var texture = ResolveFallbackMaterialTexture(map.Texture, map.TextureIndex, map.Srgb, expected.Property);
                if (!texture.Image.IsValid)
                    throw new InvalidOperationException($"HDRP texture {expected.Property} is not available on the GPU.");
                resources.Textures[map.Slot] = texture.Image;
                activeMaps |= 1 << map.Slot;
            }

            // This layout matches HdrpLitMaterialCb. Only diffusion profiles change after upload.
            Span<Vec4> parameters = stackalloc Vec4[resources.UsesLayeredPass ? 28 : 32];
            parameters.Clear();
            parameters[0] = new((float)material.Feature, activeMaps, material.Layers.Length, material.VertexColorMode);
            parameters[1] = new(material.CoatMask, material.Anisotropy, material.IridescenceMask, material.IridescenceThickness);
            parameters[2] = new(material.SubsurfaceMask, material.TransmissionMask, material.Thickness, 0);
            parameters[3] = material.ThicknessRemap;
            parameters[4] = material.LayerMaskScaleOffset;
            if (resources.UsesLayeredPass)
                parameters[5] = new(material.LayerMaskMapping, material.LayerMaskWorldScale,
                    material.HeightBlend && (activeMaps & 0x3c00) != 0 ? Math.Max(1e-5f, material.HeightTransition) : 0,
                    material.MainLayerInfluence ? 1 : 0);
            if (material.Feature == HdrpLitFeature.Layered)
            {
                for (int i = 0; i < material.Layers.Length; i++)
                {
                    var layer = material.Layers[i];
                    int start = 8 + i * 4;
                    parameters[start] = new(SrgbToLinearChannel(layer.Color.X), SrgbToLinearChannel(layer.Color.Y),
                        SrgbToLinearChannel(layer.Color.Z), layer.Color.W);
                    parameters[start + 1] = layer.ScaleOffset;
                    parameters[start + 2] = new(layer.Metallic, layer.Smoothness, layer.NormalScale, layer.OcclusionMin);
                    parameters[start + 3] = layer.MetallicSmoothnessRemap;
                    parameters[3][i] = layer.OcclusionMax;
                    if (resources.UsesLayeredPass)
                    {
                        parameters[1][i] = layer.ColorMipLevel;
                        parameters[6][i] = layer.HeightAmplitude;
                        parameters[7][i] = layer.HeightCenter;
                        parameters[24][i] = layer.Mapping;
                        parameters[25][i] = layer.WorldScale;
                        parameters[26][i] = layer.InheritColor;
                        parameters[27][i] = layer.InheritNormal;
                    }
                }
            }
            else
            {
                parameters[24] = material.CoatMaskScaleOffset;
                parameters[25] = material.MetallicSmoothnessRemap;
                parameters[26] = new(material.AoRemapMin, material.AoRemapMax, material.DetailAlbedoScale, material.DetailNormalScale);
                parameters[27] = new(
                    SrgbToLinearChannel(material.SpecularColor.X),
                    SrgbToLinearChannel(material.SpecularColor.Y),
                    SrgbToLinearChannel(material.SpecularColor.Z),
                    material.DetailSmoothnessScale);
                parameters[28] = new(
                    material.EmissiveExposureWeight,
                    material.UseEmissiveIntensity ? 1f : 0f,
                    material.EmissiveIntensity,
                    (float)material.SpecializedKind);
                parameters[29] = new(
                    material.SpecializedFlags,
                    PackHdrpEmissiveFlags(
                        applyEmissiveIntensity: !emissionPreScaledOnCpu && material.UseEmissiveIntensity,
                        applyLiveInverseExposure: !emissionPreScaledOnCpu),
                    0f,
                    0f);
                parameters[30] = material.SpecializedParams0;
                parameters[31] = material.SpecializedParams1;
            }
            if (material.Feature is HdrpLitFeature.Subsurface or HdrpLitFeature.Translucent
                || (material.SpecializedKind == HdrpSpecializedSurfaceKind.Fabric && material.DiffusionProfileHash != 0))
                resources.ProfileConstants = parameters.ToArray();
            else
                resources.Constants = _device.CreateBuffer<Vec4>(parameters, PreviewBufferKind.Constant, mutable: false);
            return resources;
        }

        private void BindHdrpLitMaterial(SceneFrameContext frame, HdrpLitResources resources)
        {
            if (resources.ProfileConstants is { } values)
            {
                UpdateHdrpDiffusionProfiles(frame.SceneLighting?.Environment?.HdrpVolumes?.DiffusionProfiles, frame);
                if (!resources.Constants.IsValid || resources.ProfileVersion != _hdrpLitProfileVersion)
                {
                    // HDRP reserves index 0 for the neutral diffusion profile.
                    uint hash = resources.Material.DiffusionProfileHash;
                    int profile = hash == 0 ? 0 : Array.IndexOf(_hdrpDpHashTable, hash, 1, _hdrpDpCount - 1);
                    if (profile < 0)
                    {
                        if (StrictDiffusionProfiles)
                        {
                            throw new InvalidOperationException($"The HDRP material references missing diffusion profile {hash:X8}.");
                        }
                        if (_warnedMissingDiffusionProfiles.Add(hash))
                        {
                            Logger.Warning($"HDRP diffusion profile {hash:X8} is not present in the scene; falling back to neutral profile slot 0.");
                        }
                        profile = 0;
                    }
                    values[2].W = profile;
                    values[3].W = (_hdrpDpTexturingModeFlags >> profile) & 1u;
                    values[5] = _hdrpDpShapeParams[profile];
                    values[6] = _hdrpDpTransmissionTints[profile];
                    values[7] = _hdrpDpWorldScales[profile];
                    if (resources.Constants.IsValid)
                        _device.UpdateBuffer<Vec4>(resources.Constants, values);
                    else
                        resources.Constants = _device.CreateBuffer<Vec4>(values, PreviewBufferKind.Constant, mutable: true);
                    resources.ProfileVersion = _hdrpLitProfileVersion;
                }
            }
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 6, resources.Constants);
            for (int i = 0; i < resources.Textures.Length; i++)
            {
                var texture = resources.Textures[i];
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 22 + i, texture.IsValid ? texture : _fallbackWhiteTex.Image);
            }
        }

        private void ReleaseHdrpLit(FallbackSceneMaterial? material)
        {
            if (material?.HdrpLit is { Constants.IsValid: true } resources)
                ReleaseBuffer(resources.Constants);
        }
    }
}
