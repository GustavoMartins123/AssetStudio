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
            public readonly GpuTextureHandle[] Textures = new GpuTextureHandle[10];
            public GpuBufferHandle Constants;
            public Vec4[]? ProfileConstants;
            public int ProfileVersion;
        }

        private int _hdrpLitProfileVersion;

        private HdrpLitResources CreateHdrpLitResources(HdrpLitMaterial material, HdrpLitTexture[] maps)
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
            Span<Vec4> parameters = stackalloc Vec4[24];
            parameters.Clear();
            parameters[0] = new((float)material.Feature, activeMaps, material.Layers.Length, material.VertexColorMode);
            parameters[1] = new(material.CoatMask, material.Anisotropy, material.IridescenceMask, material.IridescenceThickness);
            parameters[2] = new(material.SubsurfaceMask, material.TransmissionMask, material.Thickness, 0);
            parameters[3] = material.ThicknessRemap;
            parameters[4] = material.LayerMaskScaleOffset;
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
            }
            if (material.Feature == HdrpLitFeature.Subsurface)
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
                        throw new InvalidOperationException($"HDRP diffusion profile {hash:X8} is not present in the scene.");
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
