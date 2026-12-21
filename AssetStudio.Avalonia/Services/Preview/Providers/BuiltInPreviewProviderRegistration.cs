#nullable enable
using System;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.ExternalMiddleware;

namespace AssetStudio.Avalonia.Services.Preview.Providers
{
    public static class BuiltInPreviewProviderRegistration
    {
        public static void RegisterAllBuiltIn(
            IPreviewProviderRegistry registry,
            ExternalMiddlewareRegistry? middlewareRegistry = null)
        {
            ArgumentNullException.ThrowIfNull(registry);

            // Texture, Sprite, SpriteAtlas
            registry.Register(new Texture2DPreviewProvider());
            registry.Register(new Texture2DArrayPreviewProvider());
            registry.Register(new CubemapPreviewProvider());
            registry.Register(new SpritePreviewProvider());
            registry.Register(new SpriteAtlasPreviewProvider());

            // Font, TextAsset, TextMeshPro
            registry.Register(new FontPreviewProvider());
            registry.Register(new TextAssetPreviewProvider());
            registry.Register(new TextMeshProPreviewProvider());

            // Audio & Video
            registry.Register(new AudioClipPreviewProvider());
            registry.Register(new VideoPreviewProvider());

            // Structured Assets, ScriptableObject, MonoScript, UI Toolkit, Default Dump
            registry.Register(new MonoBehaviourPreviewProvider());
            registry.Register(new ScriptableObjectPreviewProvider());
            registry.Register(new MonoScriptPreviewProvider());
            registry.Register(new UiToolkitPreviewProvider());
            registry.Register(new DefaultDumpPreviewProvider());

            // Terrain & SkinnedMesh
            registry.Register(new TerrainDataPreviewProvider());
            registry.Register(new SkinnedMeshPreviewProvider());

            // 3D Mesh, Hierarchy, Animation, Rig
            registry.Register(new MeshPreviewProvider());
            registry.Register(new GameObjectAndPrefabPreviewProvider());
            registry.Register(new AnimatorPreviewProvider());
            registry.Register(new AnimationClipPreviewProvider());
            registry.Register(new AvatarPreviewProvider());

            // Material, Shader, ComputeShader
            registry.Register(new MaterialPreviewProvider());
            registry.Register(new ShaderPreviewProvider());
            registry.Register(new ComputeShaderPreviewProvider());

            // Interactive Surfaces (UI Canvas, ParticleSystem, Live2D, Scene3D)
            registry.Register(new UiCanvasPreviewProvider());
            registry.Register(new ParticleSystemPreviewProvider());
            registry.Register(new Live2DPreviewProvider());
            registry.Register(new Scene3DPreviewProvider());

            // External Middleware Formats
            registry.Register(new ExternalMiddlewarePreviewProvider(middlewareRegistry));
        }

        public static PreviewProviderRegistry CreateDefaultRegistry(
            ExternalMiddlewareRegistry? middlewareRegistry = null)
        {
            var registry = new PreviewProviderRegistry();
            RegisterAllBuiltIn(registry, middlewareRegistry);
            return registry;
        }
    }
}
