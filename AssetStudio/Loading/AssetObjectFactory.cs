using System;

namespace AssetStudio;

internal static class AssetObjectFactory
{
    internal static Object CreateObjectFromReader(ObjectReader objectReader)
    {
        switch (objectReader.type)
        {
            case ClassIDType.Animation:
                return new Animation(objectReader);
            case ClassIDType.AnimationClip:
                return new AnimationClip(objectReader);
            case ClassIDType.Animator:
                return new Animator(objectReader);
            case ClassIDType.AnimatorController:
                return new AnimatorController(objectReader);
            case ClassIDType.AnimatorOverrideController:
                return new AnimatorOverrideController(objectReader);
            case ClassIDType.AssetBundle:
                return new AssetBundle(objectReader);
            case ClassIDType.AudioClip:
                return new AudioClip(objectReader);
            case ClassIDType.Avatar:
                return new Avatar(objectReader);
            case ClassIDType.BuildSettings:
                return new BuildSettings(objectReader);
            case ClassIDType.Camera:
                return new Camera(objectReader);
            case ClassIDType.ComputeShader:
                return new ComputeShader(objectReader);
            case ClassIDType.Font:
                return new Font(objectReader);
            case ClassIDType.GameObject:
                return new GameObject(objectReader);
            case ClassIDType.Light:
                return new Light(objectReader);
            case ClassIDType.LightmapSettings:
                return new LightmapSettings(objectReader);
            case ClassIDType.LightProbes:
                return new LightProbes(objectReader);
            case ClassIDType.LightProbeProxyVolume:
                return new LightProbeProxyVolume(objectReader);
            case ClassIDType.LODGroup:
                return new LODGroup(objectReader);
            case ClassIDType.Material:
                return new Material(objectReader);
            case ClassIDType.Mesh:
                return new Mesh(objectReader);
            case ClassIDType.MeshFilter:
                return new MeshFilter(objectReader);
            case ClassIDType.MeshRenderer:
                return new MeshRenderer(objectReader);
            case ClassIDType.MonoBehaviour:
                return new MonoBehaviour(objectReader);
            case ClassIDType.MonoScript:
                return new MonoScript(objectReader);
            case ClassIDType.MovieTexture:
                return new MovieTexture(objectReader);
            case ClassIDType.PlayerSettings:
                return new PlayerSettings(objectReader);
            case ClassIDType.QualitySettings:
                return new QualitySettings(objectReader);
            case ClassIDType.RectTransform:
                return new RectTransform(objectReader);
            case ClassIDType.ReflectionProbe:
                return new ReflectionProbe(objectReader);
            case ClassIDType.RenderSettings:
                return new RenderSettings(objectReader);
            case ClassIDType.Shader:
                return new Shader(objectReader);
            case ClassIDType.SkinnedMeshRenderer:
                return new SkinnedMeshRenderer(objectReader);
            case ClassIDType.SpriteRenderer:
                return new SpriteRenderer(objectReader);
            case ClassIDType.Sprite:
                return new Sprite(objectReader);
            case ClassIDType.SpriteAtlas:
                return new SpriteAtlas(objectReader);
            case ClassIDType.Terrain:
                return new Terrain(objectReader);
            case ClassIDType.TerrainData:
                return new TerrainData(objectReader);
            case ClassIDType.TerrainLayer:
                return new TerrainLayer(objectReader);
            case ClassIDType.TextAsset:
                return new TextAsset(objectReader);
            case ClassIDType.Texture2D:
                return new Texture2D(objectReader);
            case ClassIDType.Texture2DArray:
                return new Texture2DArray(objectReader);
            case ClassIDType.Texture3D:
                return new Texture3D(objectReader);
            case ClassIDType.Cubemap:
                return new Cubemap(objectReader);
            case ClassIDType.Transform:
                return new Transform(objectReader);
            case ClassIDType.VideoClip:
                return new VideoClip(objectReader);
            case ClassIDType.VideoPlayer:
                return new VideoPlayer(objectReader);
            case ClassIDType.ResourceManager:
                return new ResourceManager(objectReader);
            default:
                return new Object(objectReader);
        }
    }

    internal static Type GetObjectRuntimeType(ClassIDType classId) => classId switch
    {
        ClassIDType.Animation => typeof(Animation),
        ClassIDType.AnimationClip => typeof(AnimationClip),
        ClassIDType.Animator => typeof(Animator),
        ClassIDType.AnimatorController => typeof(AnimatorController),
        ClassIDType.AnimatorOverrideController => typeof(AnimatorOverrideController),
        ClassIDType.AssetBundle => typeof(AssetBundle),
        ClassIDType.AudioClip => typeof(AudioClip),
        ClassIDType.Avatar => typeof(Avatar),
        ClassIDType.BuildSettings => typeof(BuildSettings),
        ClassIDType.Camera => typeof(Camera),
        ClassIDType.ComputeShader => typeof(ComputeShader),
        ClassIDType.Font => typeof(Font),
        ClassIDType.GameObject => typeof(GameObject),
        ClassIDType.Light => typeof(Light),
        ClassIDType.LightmapSettings => typeof(LightmapSettings),
        ClassIDType.LightProbes => typeof(LightProbes),
        ClassIDType.LightProbeProxyVolume => typeof(LightProbeProxyVolume),
        ClassIDType.LODGroup => typeof(LODGroup),
        ClassIDType.Material => typeof(Material),
        ClassIDType.Mesh => typeof(Mesh),
        ClassIDType.MeshFilter => typeof(MeshFilter),
        ClassIDType.MeshRenderer => typeof(MeshRenderer),
        ClassIDType.MonoBehaviour => typeof(MonoBehaviour),
        ClassIDType.MonoScript => typeof(MonoScript),
        ClassIDType.MovieTexture => typeof(MovieTexture),
        ClassIDType.PlayerSettings => typeof(PlayerSettings),
        ClassIDType.QualitySettings => typeof(QualitySettings),
        ClassIDType.RectTransform => typeof(RectTransform),
        ClassIDType.ReflectionProbe => typeof(ReflectionProbe),
        ClassIDType.RenderSettings => typeof(RenderSettings),
        ClassIDType.Shader => typeof(Shader),
        ClassIDType.SkinnedMeshRenderer => typeof(SkinnedMeshRenderer),
        ClassIDType.SpriteRenderer => typeof(SpriteRenderer),
        ClassIDType.Sprite => typeof(Sprite),
        ClassIDType.SpriteAtlas => typeof(SpriteAtlas),
        ClassIDType.Terrain => typeof(Terrain),
        ClassIDType.TerrainData => typeof(TerrainData),
        ClassIDType.TerrainLayer => typeof(TerrainLayer),
        ClassIDType.TextAsset => typeof(TextAsset),
        ClassIDType.Texture2D => typeof(Texture2D),
        ClassIDType.Texture2DArray => typeof(Texture2DArray),
        ClassIDType.Texture3D => typeof(Texture3D),
        ClassIDType.Cubemap => typeof(Cubemap),
        ClassIDType.Transform => typeof(Transform),
        ClassIDType.VideoClip => typeof(VideoClip),
        ClassIDType.VideoPlayer => typeof(VideoPlayer),
        ClassIDType.ResourceManager => typeof(ResourceManager),
        _ => typeof(Object)
    };

    internal static bool IsClassIdCompatibleWith<TObject>(ClassIDType classId) where TObject : Object
    {
        if (typeof(TObject) == typeof(Object))
        {
            return true;
        }

        return typeof(TObject).IsAssignableFrom(GetObjectRuntimeType(classId));
    }
}
