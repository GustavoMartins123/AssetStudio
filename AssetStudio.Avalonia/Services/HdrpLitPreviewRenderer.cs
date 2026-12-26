#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using Mat4 = System.Numerics.Matrix4x4;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed record HdrpLitPreview(MaterialPbrPreviewPayload Payload, MaterialLivePreviewOverride? LiveOverride = null)
{
    internal static ShaderPreviewScene CreateScene(MaterialPbrPreviewPayload payload) =>
        new(payload.Surface.ShaderName, ShaderPreviewGeometry.Sphere, false, [], Vec3.Zero, [],
            new Dictionary<string, Vec4>(), new Dictionary<string, ShaderPreviewTexture>(), [],
            BuiltInLightingPass.None, null, new HashSet<string>())
        {
            HdrpLitPreview = new(payload),
            PipelineKind = RenderPipelineKind.Hdrp,
            FallbackKind = ShaderPreviewFallbackKind.ApproximatedPbr,
            LinearColorSpace = true
        };
}

internal sealed class HdrpLitPreviewRenderer : IShaderPreviewRenderer
{
    private readonly D3D11ShaderPreviewRenderer.SceneRenderer _renderer;
    private readonly Scene3DEffectiveLighting _lighting;
    private readonly Scene3DShaderDraw[] _draws =
    [
        new(0, 1, 1, Mat4.Identity, 0, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0,
            ReflectionProbeIndex: -1, WorldCenterUnity: Vec3.Zero, WorldBoundsExtentUnity: Vec3.One)
    ];
    private static readonly Scene3DShaderRenderOptions Options = Scene3DShaderRenderOptions.UnifiedDefault with
    {
        EnableShadows = false, EnableSkybox = false, EnableFog = false,
        UseSharedPresent = false, RequireCpuReadback = true, ReuseReadbackBuffer = false
    };

    public string BackendName => _renderer.BackendName;
    public ShaderPreviewBackendKind BackendKind => _renderer.BackendKind;

    internal HdrpLitPreviewRenderer(HdrpLitPreview preview, IShaderPreviewDevice device)
    {
        _renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device)
        {
            StrictDiffusionProfiles = true
        };
        try
        {
            var payload = preview.Payload;
            var mask = payload.MaskOrMetallicRoughness ?? payload.Occlusion;
            var snapshot = UnifiedSingleAssetSceneBuilder.BuildMaterialSphereSnapshot(payload.Surface,
                payload.MaterialSourceFileName, payload.MaterialPathId, payload.BaseColor != null, payload.Normal != null,
                mask != null, payload.Emission != null, materialAssetId: payload.MaterialAssetId,
                diffusionProfile: payload.DiffusionProfile);
            var item = snapshot.Items[0];
            _lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(null, false, snapshot.Environment);
            var metadata = new Dictionary<int, FallbackPbrTextureMetadata>();
            void Upload(int index, MaterialPbrTexturePayload? map, bool srgb)
            {
                if (map == null) return;
                var texture = FallbackPbrMaterialPreviewBuilder.CreateBottomUpShaderPreviewTexture(map.RgbaBytes, map.Width, map.Height,
                    srgb, snapshot.UniqueTextures[index].AssetUniqueId);
                _renderer.UploadFallbackSceneTexture(index, texture, srgb);
                metadata.Add(index, new(map.Width, map.Height, false, true, srgb, !srgb, 1));
            }
            Upload(item.TextureIndex, payload.BaseColor, true);
            Upload(item.NormalTextureIndex, payload.Normal, false);
            Upload(item.MaskTextureIndex, mask, false);
            Upload(item.EmissionTextureIndex, payload.Emission, true);
            var lit = item.HdrpLit ?? throw new InvalidOperationException("The HDRP material has no advanced properties.");
            if (payload.HdrpMaps.Length != lit.Maps.Length)
                throw new InvalidOperationException("The HDRP material is missing assigned textures.");
            for (int i = 0; i < lit.Maps.Length; i++)
                Upload(lit.Maps[i].TextureIndex, payload.HdrpMaps[i], lit.Maps[i].Srgb);
            _renderer.SetFallbackMaterial(1, FallbackPbrMaterialPreviewBuilder.BuildFallbackPbrMaterialData(item, preview.LiveOverride, metadata, null));
            var (positions, uvs, triangles) = MaterialPreviewGeometry.CreateSphere(48, 48);
            var vertices = new ShaderPreviewRenderer.Vertex[positions.Length];
            for (int i = 0; i < vertices.Length; i++)
            {
                float angle = uvs[i].X * MathF.Tau;
                vertices[i] = new(new Vec4(positions[i], 1), new Vec4(positions[i], 0),
                    new Vec4(-MathF.Sin(angle), 0, MathF.Cos(angle), 1), Vec4.One,
                    new Vec4(uvs[i], 0, 0), BlendWeights: Vec4.UnitX);
            }
            _renderer.AddMesh(1, vertices, Array.ConvertAll(triangles, static index => (uint)index));
        }
        catch
        {
            _renderer.Dispose();
            throw;
        }
    }

    public ShaderPreviewFrame Render(ShaderPreviewCamera camera, CancellationToken token, float time = 0,
        float deltaTime = 0, bool resetMotionHistory = false)
    {
        const int size = ShaderPreviewService.RenderSize;
        var (view, eye) = ShaderPreviewRenderer.CameraView(camera, skybox: false);
        var projection = Mat4.CreatePerspectiveFieldOfView(ShaderPreviewCamera.FieldOfView, 1, ShaderPreviewCamera.Near, ShaderPreviewCamera.Far);
        var (sceneView, sceneProjection, sceneEye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(view, projection, eye);
        var result = _renderer.Render(_draws, sceneView, sceneProjection, sceneEye, size, size, time, token, Options, _lighting);
        if (!result.RenderedItemIndices.Contains(0) || result.RgbaPixels.Length != size * size * 4)
            throw new InvalidOperationException("The HDRP material sphere was not drawn.");
        return new(size, size, result.RgbaPixels);
    }

    public void Dispose() => _renderer.Dispose();
}
