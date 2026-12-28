using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Mono.Cecil;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class SceneCameraReader
{
    private Scene3DRendererFeatureDescriptor ReadHighlightFeature(
        MonoBehaviour feature, MonoScript script, int order, string name, string className, string assembly)
    {
        var fields = Fields(feature, script);
        bool enabled = Flag(fields, "m_Active");
        if (fields["renderPassEvent"] is not int passEvent)
            throw new InvalidDataException($"Missing renderPassEvent on '{name}'.");
        return new Scene3DRendererFeatureDescriptor(
            name, className, assembly, Scene3DUrpFeatureKind.HighlightPlus, enabled, passEvent, order,
            enabled ? Scene3DRendererFeatureSupportKind.PartiallySupported : Scene3DRendererFeatureSupportKind.Disabled,
            enabled
                ? "The preview reconstructs highlights from the scene's HighlightEffect components. Gameplay triggers are not simulated."
                : "Highlight Plus is disabled in the renderer.");
    }

    private void CollectHighlightEffect(MonoBehaviour component, MonoScript script, SerializedFile[] sceneFiles,
        List<Scene3DHighlightEffectInfo> effects)
    {
        try
        {
            var file = component.assetsFile;
            var owner = Resolve(file, component.m_GameObject);
            var fields = Fields(component, script);
            var settings = fields;
            if (Flag(fields, "profileSync"))
            {
                var profileRef = Pointer<MonoBehaviour>(fields["profile"], file);
                if (!profileRef.IsNull)
                {
                    var profile = Resolve(file, profileRef);
                    settings = Fields(profile, Script(profile));
                }
            }
            var targets = ResolveHighlightTargets(owner, fields, sceneFiles);
            effects.Add(ReadHighlightSettings(fields, settings) with
            {
                Source = new(file.fileName, component.m_PathID),
                Owner = new(owner.assetsFile.fileName, owner.m_PathID),
                Name = owner.m_Name,
                Enabled = component.m_Enabled != 0,
                ActiveInHierarchy = IsActive(owner),
                Targets = targets
            });
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException or AssemblyResolutionException)
        {
            Logger.Warning($"Cannot read HighlightEffect '{component.assetsFile.fileName}#{component.m_PathID}': {ex.Message}");
        }
    }

    internal static Scene3DHighlightEffectInfo ReadHighlightSettings(IDictionary fields, IDictionary settings)
    {
        if (settings["glowPasses"] is not IList passes)
            throw new InvalidDataException("Missing HighlightEffect glow passes.");
        var glowPasses = new Scene3DHighlightGlowPass[passes.Count];
        for (int i = 0; i < passes.Count; i++)
        {
            if (passes[i] is not IDictionary pass)
                throw new InvalidDataException($"Invalid HighlightEffect glow pass {i}.");
            glowPasses[i] = new(Number(pass, "offset"), Number(pass, "alpha"), Color(pass, "color"));
        }

        return new Scene3DHighlightEffectInfo
        {
            Highlighted = Flag(fields, "_highlighted"),
            Ignore = Flag(fields, "ignore"),
            CamerasLayerMask = HighlightLayerMask(fields, "camerasLayerMask"),
            SubMeshMask = HighlightInteger(settings, "subMeshMask"),
            ConstantWidth = Flag(settings, "constantWidth"),
            CullBackFaces = Flag(settings, "cullBackFaces"),
            AlphaCutOff = Number(settings, "alphaCutOff"),
            Outline = Number(settings, "outline"),
            OutlineWidth = Number(settings, "outlineWidth"),
            OutlineColor = Color(settings, "outlineColor"),
            OutlineQuality = HighlightInteger(settings, "outlineQuality"),
            OutlineVisibility = HighlightInteger(settings, "outlineVisibility"),
            Glow = Number(settings, "glow"),
            GlowWidth = Number(settings, "glowWidth"),
            GlowColor = Color(settings, "glowHQColor"),
            GlowQuality = HighlightInteger(settings, "glowQuality"),
            GlowVisibility = HighlightInteger(settings, "glowVisibility"),
            GlowBlendMode = HighlightInteger(settings, "glowBlendMode"),
            GlowMagicNumber1 = Number(settings, "glowMagicNumber1"),
            GlowMagicNumber2 = Number(settings, "glowMagicNumber2"),
            GlowPasses = glowPasses,
            InnerGlow = Number(settings, "innerGlow"),
            InnerGlowWidth = Number(settings, "innerGlowWidth"),
            InnerGlowColor = Color(settings, "innerGlowColor"),
            Overlay = Number(settings, "overlay"),
            OverlayColor = Color(settings, "overlayColor")
        };

        static float Number(IDictionary data, string name) =>
            data[name] is float f && float.IsFinite(f) ? f :
                throw new InvalidDataException($"Invalid HighlightEffect value '{name}'.");

        static Vec4 Color(IDictionary data, string name) =>
            data[name] is IDictionary rgba
                ? new(Number(rgba, "r"), Number(rgba, "g"), Number(rgba, "b"), Number(rgba, "a"))
                : throw new InvalidDataException($"Invalid HighlightEffect color '{name}'.");
    }

    private static int HighlightInteger(IDictionary fields, string name) =>
        fields[name] is int value ? value : throw new InvalidDataException($"Invalid HighlightEffect field '{name}'.");

    private static uint HighlightLayerMask(IDictionary fields, string name) =>
        fields[name] is IDictionary mask ? mask["m_Mask"] switch
        {
            int value => unchecked((uint)value),
            uint value => value,
            _ => throw new InvalidDataException($"Invalid HighlightEffect layer mask '{name}'.")
        } : throw new InvalidDataException($"Missing HighlightEffect layer mask '{name}'.");

    private enum HighlightGroup { Children, Self, Root, SceneLayer, ChildLayer, Scripting }

    private IReadOnlyList<Scene3DAssetRef> ResolveHighlightTargets(GameObject owner, IDictionary fields, SerializedFile[] sceneFiles)
    {
        var group = (HighlightGroup)HighlightInteger(fields, "effectGroup");
        if (group == HighlightGroup.Scripting) return [];
        if (!Enum.IsDefined(group)) throw new InvalidDataException($"Unknown HighlightEffect group '{group}'.");
        if (fields["effectNameFilter"] is not string filter)
            throw new InvalidDataException("Missing HighlightEffect name filter.");
        uint layers = group is HighlightGroup.ChildLayer or HighlightGroup.SceneLayer
            ? HighlightLayerMask(fields, "effectGroupLayer") : uint.MaxValue;
        var result = new List<Scene3DAssetRef>();
        if (group == HighlightGroup.Self)
        {
            Add(owner);
        }
        else if (group == HighlightGroup.SceneLayer)
        {
            foreach (var file in sceneFiles)
            foreach (var info in file.m_Objects)
            {
                if (info.classID != (int)ClassIDType.GameObject) continue;
                token.ThrowIfCancellationRequested();
                Add(ObjectAt<GameObject>(file, info.m_PathID));
            }
        }
        else
        {
            var root = TransformOf(owner);
            var visited = new HashSet<(SerializedFile, long)>();
            if (group == HighlightGroup.Root)
            {
                while (!root.m_Father.IsNull)
                {
                    token.ThrowIfCancellationRequested();
                    if (!visited.Add((root.assetsFile, root.m_PathID)))
                        throw new InvalidDataException("Cyclic HighlightEffect hierarchy.");
                    root = Resolve(root.assetsFile, root.m_Father);
                }
                visited.Clear();
            }
            var stack = new Stack<Transform>();
            stack.Push(root);
            while (stack.TryPop(out var node))
            {
                token.ThrowIfCancellationRequested();
                if (!visited.Add((node.assetsFile, node.m_PathID)))
                    throw new InvalidDataException("Repeated transform in HighlightEffect hierarchy.");
                Add(Resolve(node.assetsFile, node.m_GameObject));
                foreach (var child in node.m_Children)
                    if (!child.IsNull) stack.Push(Resolve(node.assetsFile, child));
            }
        }
        return result;

        void Add(GameObject target)
        {
            if ((layers & (1u << target.m_Layer)) == 0 ||
                (group != HighlightGroup.Self && !target.m_Name.Contains(filter, StringComparison.Ordinal))) return;
            foreach (var ptr in target.m_Components)
            {
                if (ptr.IsNull || ptr.m_FileID != 0 || !target.assetsFile.ObjectInfoDic.TryGetValue(ptr.m_PathID, out var info))
                    continue;
                if ((ClassIDType)info.classID is ClassIDType.MeshRenderer or ClassIDType.SkinnedMeshRenderer or ClassIDType.SpriteRenderer)
                {
                    result.Add(new Scene3DAssetRef(target.assetsFile.fileName, target.m_PathID));
                    break;
                }
            }
        }
    }
}
