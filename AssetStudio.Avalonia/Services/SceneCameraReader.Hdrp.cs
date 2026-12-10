using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using AssetStudio.Avalonia.Services.Pipelines;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;
using Matrix = System.Numerics.Matrix4x4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class SceneCameraReader
{
    private SceneCameraData ReadHdrpScene(SerializedFile[] files, List<CameraSource> sources,
        Scene3DCameraInfo[] cameras, List<Scene3DLightInfo> lights, SerializedFile player, MonoBehaviour pipeline, MonoScript pipelineScript)
    {
        var globalRef = PlayerRenderPipelineSettings.ReadGlobalSettings(player, typeTrees, HdrpFrameSettings.PipelineType);
        if (globalRef == null || globalRef.IsNull)
            throw new InvalidDataException("The player's HDRP global settings are unavailable.");
        var globals = Resolve(player, globalRef);
        var script = Script(globals);
        if (script is not { m_ClassName: "HDRenderPipelineGlobalSettings", m_Namespace: "UnityEngine.Rendering.HighDefinition" })
            throw new InvalidDataException("The player's HDRP global settings reference has the wrong type.");
        var defaults = HdrpFrameSettings.Read(pipeline, pipelineScript, globals, script, behaviourFields);
        Scene3DHdrpFrameSettings? active = null;
        foreach (var source in sources)
        {
            if (!source.Info.IsActive) continue;
            var settings = defaults.ForCamera(HdrpCameraFields(source.Owner));
            if (active.HasValue && active != settings)
                throw new NotSupportedException("The active HDRP cameras require different material variants in the same scene.");
            active = settings;
        }
        var frame = active ?? defaults.ForCamera(null);
        var vectors = new Dictionary<string, Vec4>(StringComparer.Ordinal)
        {
            ["_EnableLightLayers"] = new(frame.LightLayers ? 1 : 0, 0, 0, 0),
            ["_EnableDecals"] = new(frame.Decals ? 1 : 0, 0, 0, 0)
        };
        var lightIndices = new Dictionary<(string, long), int>();
        var fogComponents = new List<(MonoBehaviour Component, MonoScript Script)>();
        for (int i = 0; i < lights.Count; i++)
            if (lights[i].IsRealtimeContributor) lightIndices[(lights[i].SourceFileName, lights[i].LightPathId)] = i;
        foreach (var file in files)
        {
            var scriptsByType = new Dictionary<SerializedType, MonoScript?>();
            foreach (var info in file.m_Objects)
            {
                if (info.classID != (int)ClassIDType.MonoBehaviour) continue;
                token.ThrowIfCancellationRequested();
                var componentScript = ComponentScript(file, info, scriptsByType, out var component);
                if (componentScript is { m_Namespace: "UnityEngine.Rendering.HighDefinition", m_ClassName: "HDAdditionalLightData" })
                {
                    component ??= ObjectAt<MonoBehaviour>(file, info.m_PathID);
                    if (!component.m_GameObject.IsNull)
                    {
                        var owner = Resolve(file, component.m_GameObject);
                        foreach (var ptr in owner.m_Components)
                            if (ptr.m_FileID == 0 && lightIndices.TryGetValue((owner.assetsFile.fileName, ptr.m_PathID), out int index))
                                lights[index] = ReadHdrpLight(lights[index], Fields(component, componentScript));
                    }
                    continue;
                }
                if (componentScript is not { m_Namespace: "AtmosphericHeightFog", m_ClassName: "HeightFogGlobal" or "HeightFogOverride" }) continue;
                component ??= ObjectAt<MonoBehaviour>(file, info.m_PathID);
                if (component.m_Enabled == 0 || component.m_GameObject.IsNull || !IsActive(Resolve(file, component.m_GameObject))) continue;
                fogComponents.Add((component, componentScript));
            }
        }
        Scene3DHeightFog? fog = null;
        try { fog = ReadHeightFog(fogComponents, vectors); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
        {
            Logger.Warning($"Atmospheric height fog could not be prepared: {ex.Message}");
        }
        return new(cameras, null, [], vectors, ActiveRenderPipeline: PlayerRenderPipelineSettings.HighDefinition, HdrpSettings: frame, HeightFog: fog);
    }

    private Scene3DHeightFog? ReadHeightFog(List<(MonoBehaviour Component, MonoScript Script)> components, Dictionary<string, Vec4> globals)
    {
        if (!components.Exists(static c => c.Script.m_ClassName == "HeightFogGlobal")) return null;
        Scene3DHeightFog? global = null;
        Dictionary<string, Vec4>? globalValues = null;
        var volumes = new List<Scene3DHeightFogVolume>();
        foreach (var (component, script) in components)
        {
            var file = component.assetsFile;
            var owner = Resolve(file, component.m_GameObject);
            var fields = Fields(component, script);
            var light = Pointer<Light>(fields["mainDirectional"], file);
            Vec3 direction = Vec3.Zero;
            if (!light.IsNull)
            {
                var source = Resolve(file, light);
                direction = Vec3.Transform(-Vec3.UnitZ, CameraRotation(TransformOf(Resolve(source.assetsFile, source.m_GameObject))));
            }
            var values = new Dictionary<string, Vec4>(StringComparer.Ordinal);
            AtmosphericHeightFog.ReadGlobals(fields, direction, value => Resolve(file, Pointer<Material>(value, file)), values);
            if (script.m_ClassName == "HeightFogOverride")
            {
                var colliders = ReadLocalColliders(owner);
                if (colliders.Length == 0) continue;
                volumes.Add(new(colliders[0], EffectPreviewAssets.Float(fields, "volumeDistanceFade"), values));
                continue;
            }
            if (global != null) throw new InvalidDataException("Multiple active height fog controllers write the same shader globals.");
            Matrix? basis = null;
            if (!Flag(fields, "manualPositionAndScale"))
            {
                var transform = TransformOf(owner);
                var q = transform.m_LocalRotation;
                var rotation = Matrix.CreateFromQuaternion(System.Numerics.Quaternion.Normalize(new(q.X, q.Y, q.Z, q.W)));
                basis = transform.m_Father.IsNull ? rotation : rotation * World(Resolve(file, transform.m_Father));
            }
            if (fields["renderPriority"] is not int priority) throw Missing(component, "renderPriority");
            global = new(new(owner.assetsFile.fileName, owner.m_PathID), checked(3000 + priority), basis, []);
            globalValues = values;
        }
        foreach (var pair in globalValues!) globals.Add(pair.Key, pair.Value);
        return global! with { Volumes = volumes.ToArray() };
    }

    private static Scene3DLightInfo ReadHdrpLight(Scene3DLightInfo light, IDictionary fields)
    {
        uint layers = Flag(fields, "m_LinkShadowLayers") ? light.RenderingLayerMask :
            fields["m_LightlayersMask"] is int mask ? (uint)mask : throw new InvalidDataException("Invalid HDRP light layer mask.");
        return light with
        {
            RenderingLayerMask = layers & 255,
            InnerSpotAngle = light.SpotAngle * EffectPreviewAssets.Float(fields, "m_InnerSpotPercent") * 0.01f,
            Intensity = light.Intensity * EffectPreviewAssets.Float(fields, "m_LightDimmer"),
            Hdrp = new(EffectPreviewAssets.Float(fields, "m_ShapeRadius"), EffectPreviewAssets.Float(fields, "m_FadeDistance"),
                Flag(fields, "m_ApplyRangeAttenuation"), Flag(fields, "m_AffectDiffuse"), Flag(fields, "m_AffectSpecular"),
                fields["m_SpotLightShape"] is int shape ? shape : throw new InvalidDataException("Invalid HDRP spot shape."))
        };
    }

    private IDictionary? HdrpCameraFields(GameObject camera)
    {
        foreach (var ptr in camera.m_Components)
        {
            if (ptr.m_FileID != 0 || !camera.assetsFile.ObjectInfoDic.TryGetValue(ptr.m_PathID, out var info)
                || info.classID != (int)ClassIDType.MonoBehaviour) continue;
            var component = ObjectAt<MonoBehaviour>(camera.assetsFile, ptr.m_PathID);
            if (component.m_Enabled != 0 && !component.m_Script.IsNull && Script(component) is
                { m_ClassName: "HDAdditionalCameraData", m_Namespace: "UnityEngine.Rendering.HighDefinition" } script)
                return Fields(component, script);
        }
        return null;
    }
}
