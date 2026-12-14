using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace AssetStudio.SpecializedExport
{
    public sealed record SpriteSwapKeyframeData(
        float Time,
        int FileId,
        long PathId,
        string? SpriteName,
        Rect2DData? SpriteRect,
        string? AtlasName);

    public sealed class SpriteSwapCurveData
    {
        public string Path { get; set; } = string.Empty;
        public int ClassId { get; set; }
        public string Attribute { get; set; } = string.Empty;
        public IReadOnlyList<SpriteSwapKeyframeData> Keyframes { get; set; } = Array.Empty<SpriteSwapKeyframeData>();
    }

    public sealed record Transform2DKeyframeData(
        float Time,
        float X,
        float Y,
        float Z,
        float? W = null);

    public sealed class Transform2DCurveData
    {
        public string Path { get; set; } = string.Empty;
        public string Property { get; set; } = string.Empty;
        public IReadOnlyList<Transform2DKeyframeData> Keyframes { get; set; } = Array.Empty<Transform2DKeyframeData>();
    }

    public sealed record Float2DKeyframeData(
        float Time,
        float Value,
        float InSlope = 0f,
        float OutSlope = 0f);

    public sealed class Property2DCurveData
    {
        public string Path { get; set; } = string.Empty;
        public int ClassId { get; set; }
        public string Attribute { get; set; } = string.Empty;
        public IReadOnlyList<Float2DKeyframeData> Keyframes { get; set; } = Array.Empty<Float2DKeyframeData>();
    }

    public sealed record Animation2DEventData(
        float Time,
        string FunctionName,
        string StringParameter,
        float FloatParameter,
        int IntParameter);

    public sealed class Animation2DClipDocument
    {
        public int SchemaVersion { get; set; } = 1;
        public string Name { get; set; } = string.Empty;
        public long PathId { get; set; }
        public string SourceFile { get; set; } = string.Empty;
        public float SampleRate { get; set; }
        public float Duration { get; set; }
        public int WrapMode { get; set; }
        public bool IsLegacy { get; set; }
        public bool LoopTime { get; set; }
        public IReadOnlyList<SpriteSwapCurveData> SpriteSwapCurves { get; set; } = Array.Empty<SpriteSwapCurveData>();
        public IReadOnlyList<Transform2DCurveData> TransformCurves { get; set; } = Array.Empty<Transform2DCurveData>();
        public IReadOnlyList<Property2DCurveData> PropertyCurves { get; set; } = Array.Empty<Property2DCurveData>();
        public IReadOnlyList<Animation2DEventData> Events { get; set; } = Array.Empty<Animation2DEventData>();
        public IReadOnlyList<ExportLossEntry> LossEntries { get; set; } = Array.Empty<ExportLossEntry>();
    }

    public sealed record AnimatorState2DReference(
        string StateName,
        int LayerIndex,
        float Speed,
        float CycleOffset,
        IReadOnlyList<string> ClipNames);

    public sealed class AnimatorController2DDocument
    {
        public int SchemaVersion { get; set; } = 1;
        public string ControllerName { get; set; } = string.Empty;
        public long PathId { get; set; }
        public string SourceFile { get; set; } = string.Empty;
        public IReadOnlyList<AnimatorState2DReference> States { get; set; } = Array.Empty<AnimatorState2DReference>();
        public IReadOnlyList<Animation2DClipDocument> Clips { get; set; } = Array.Empty<Animation2DClipDocument>();
        public IReadOnlyList<ExportLossEntry> LossEntries { get; set; } = Array.Empty<ExportLossEntry>();
    }

    public static class Animation2DExporter
    {
        private const uint SpriteAttributeHash = 2015549526u; // CRC32("m_Sprite")

        private static readonly Dictionary<uint, string> Known2DAttributeHashes = new()
        {
            [SpriteAttributeHash] = "m_Sprite",
            [3305885265u] = "m_Enabled",
            [2526845255u] = "m_Color.r",
            [4215373228u] = "m_Color.g",
            [2334886179u] = "m_Color.b",
            [304273561u] = "m_Color.a",
            [555744692u] = "m_FlipX",
            [1444465954u] = "m_FlipY",
            [1460864421u] = "m_AnchoredPosition.x",
            [538195251u] = "m_AnchoredPosition.y",
            [1967290853u] = "m_SizeDelta.x",
            [38095219u] = "m_SizeDelta.y",
            [1574349066u] = "m_Alpha"
        };

        public static Animation2DClipDocument ExtractClip(
            AnimationClip clip,
            AnimatorController? controller = null,
            IReadOnlyDictionary<uint, string>? pathHashLookup = null)
        {
            ArgumentNullException.ThrowIfNull(clip);

            var hashMap = BuildHashLookup(controller, pathHashLookup);
            var losses = new List<ExportLossEntry>();

            clip.ReconstructPPtrCurves();

            var spriteSwapCurves = ExtractSpriteSwapCurves(clip, hashMap, losses);
            var transformCurves = new List<Transform2DCurveData>();
            var propertyCurves = new List<Property2DCurveData>();

            ExtractExplicitTransformAndFloatCurves(clip, hashMap, transformCurves, propertyCurves);
            if (transformCurves.Count == 0 && propertyCurves.Count == 0 && clip.m_MuscleClip?.m_Clip != null && clip.m_ClipBindingConstant != null)
            {
                ExtractGenericClipCurves(clip, hashMap, transformCurves, propertyCurves, losses);
            }

            spriteSwapCurves.Sort(static (a, b) =>
            {
                int cmp = string.CompareOrdinal(a.Path, b.Path);
                if (cmp != 0) return cmp;
                cmp = a.ClassId.CompareTo(b.ClassId);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.Attribute, b.Attribute);
            });

            transformCurves.Sort(static (a, b) =>
            {
                int cmp = string.CompareOrdinal(a.Path, b.Path);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.Property, b.Property);
            });

            propertyCurves.Sort(static (a, b) =>
            {
                int cmp = string.CompareOrdinal(a.Path, b.Path);
                if (cmp != 0) return cmp;
                cmp = a.ClassId.CompareTo(b.ClassId);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.Attribute, b.Attribute);
            });

            var events = ExtractEvents(clip);
            float duration = ComputeDuration(clip, spriteSwapCurves, transformCurves, propertyCurves, events);

            return new Animation2DClipDocument
            {
                SchemaVersion = 1,
                Name = clip.m_Name ?? string.Empty,
                PathId = clip.m_PathID,
                SourceFile = clip.assetsFile?.fileName ?? string.Empty,
                SampleRate = clip.m_SampleRate,
                Duration = duration,
                WrapMode = clip.m_WrapMode,
                IsLegacy = clip.m_Legacy,
                LoopTime = clip.m_MuscleClip?.m_LoopTime ?? false,
                SpriteSwapCurves = spriteSwapCurves,
                TransformCurves = transformCurves,
                PropertyCurves = propertyCurves,
                Events = events,
                LossEntries = losses
            };
        }

        public static AnimatorController2DDocument ExtractController(
            AnimatorController controller,
            IReadOnlyDictionary<uint, string>? extraPathHashLookup = null)
        {
            ArgumentNullException.ThrowIfNull(controller);

            var hashMap = BuildHashLookup(controller, extraPathHashLookup);
            var losses = new List<ExportLossEntry>();
            var resolvedClips = new List<AnimationClip>();
            var clipDocs = new List<Animation2DClipDocument>();

            if (controller.m_AnimationClips != null)
            {
                for (int i = 0; i < controller.m_AnimationClips.Length; i++)
                {
                    var pptr = controller.m_AnimationClips[i];
                    if (pptr != null && pptr.TryGet(out var clip) && clip != null)
                    {
                        resolvedClips.Add(clip);
                        clipDocs.Add(ExtractClip(clip, controller, hashMap));
                    }
                    else if (pptr != null && (pptr.m_FileID != 0 || pptr.m_PathID != 0))
                    {
                        losses.Add(new ExportLossEntry(
                            Code: "UNRESOLVED_CLIP_REFERENCE",
                            Category: "Animation2D",
                            Severity: ExportLossSeverity.Warning,
                            Message: $"AnimatorController '{controller.m_Name}' references AnimationClip (fileID={pptr.m_FileID}, pathID={pptr.m_PathID}) that could not be resolved.",
                            SourceDetail: $"{pptr.m_FileID}:{pptr.m_PathID}"));
                    }
                }
            }

            var states = new List<AnimatorState2DReference>();
            var ctrl = controller.m_Controller;
            if (ctrl?.m_LayerArray != null && ctrl.m_StateMachineArray != null)
            {
                for (int layerIdx = 0; layerIdx < ctrl.m_LayerArray.Length; layerIdx++)
                {
                    var layer = ctrl.m_LayerArray[layerIdx];
                    if (layer == null || layer.m_StateMachineIndex >= ctrl.m_StateMachineArray.Length)
                    {
                        continue;
                    }

                    var sm = ctrl.m_StateMachineArray[layer.m_StateMachineIndex];
                    if (sm?.m_StateConstantArray == null)
                    {
                        continue;
                    }

                    for (int s = 0; s < sm.m_StateConstantArray.Length; s++)
                    {
                        var st = sm.m_StateConstantArray[s];
                        if (st == null)
                        {
                            continue;
                        }

                        string stateName = hashMap.TryGetValue(st.m_NameID, out var resolvedName)
                            ? resolvedName
                            : $"state_{st.m_NameID}";

                        var stateClipNames = new List<string>();
                        if (st.m_BlendTreeConstantArray != null)
                        {
                            for (int btIdx = 0; btIdx < st.m_BlendTreeConstantArray.Length; btIdx++)
                            {
                                var bt = st.m_BlendTreeConstantArray[btIdx];
                                if (bt?.m_NodeArray == null)
                                {
                                    continue;
                                }

                                for (int n = 0; n < bt.m_NodeArray.Length; n++)
                                {
                                    var node = bt.m_NodeArray[n];
                                    if (node != null && node.m_ClipID < resolvedClips.Count)
                                    {
                                        string clipName = resolvedClips[(int)node.m_ClipID].m_Name ?? string.Empty;
                                        if (!stateClipNames.Contains(clipName))
                                        {
                                            stateClipNames.Add(clipName);
                                        }
                                    }
                                }
                            }
                        }

                        stateClipNames.Sort(StringComparer.Ordinal);
                        states.Add(new AnimatorState2DReference(
                            stateName,
                            layerIdx,
                            st.m_Speed,
                            st.m_CycleOffset,
                            stateClipNames));
                    }
                }
            }

            states.Sort(static (a, b) =>
            {
                int cmp = a.LayerIndex.CompareTo(b.LayerIndex);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.StateName, b.StateName);
            });

            clipDocs.Sort(static (a, b) =>
            {
                int cmp = string.CompareOrdinal(a.Name, b.Name);
                return cmp != 0 ? cmp : a.PathId.CompareTo(b.PathId);
            });

            return new AnimatorController2DDocument
            {
                SchemaVersion = 1,
                ControllerName = controller.m_Name ?? string.Empty,
                PathId = controller.m_PathID,
                SourceFile = controller.assetsFile?.fileName ?? string.Empty,
                States = states,
                Clips = clipDocs,
                LossEntries = losses
            };
        }

        public static string SerializeToJson(Animation2DClipDocument document, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(document);
            return SpecializedExportJson.NormalizeNewLines(
                JsonSerializer.Serialize(document, indented ? SpecializedExportJson.Indented : SpecializedExportJson.Compact));
        }

        public static string SerializeToJson(AnimatorController2DDocument document, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(document);
            return SpecializedExportJson.NormalizeNewLines(
                JsonSerializer.Serialize(document, indented ? SpecializedExportJson.Indented : SpecializedExportJson.Compact));
        }

        public static string ExportClipJson(
            AnimationClip clip,
            string outputPath,
            AnimatorController? controller = null,
            IReadOnlyDictionary<uint, string>? pathHashLookup = null,
            bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(clip);
            string fullPath = Path.GetFullPath(outputPath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var doc = ExtractClip(clip, controller, pathHashLookup);
            File.WriteAllText(fullPath, SerializeToJson(doc, indented), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return fullPath;
        }

        public static string ExportControllerJson(
            AnimatorController controller,
            string outputPath,
            IReadOnlyDictionary<uint, string>? extraPathHashLookup = null,
            bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(controller);
            string fullPath = Path.GetFullPath(outputPath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var doc = ExtractController(controller, extraPathHashLookup);
            File.WriteAllText(fullPath, SerializeToJson(doc, indented), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return fullPath;
        }

        private static Dictionary<uint, string> BuildHashLookup(
            AnimatorController? controller,
            IReadOnlyDictionary<uint, string>? extraLookup)
        {
            var map = new Dictionary<uint, string>();
            if (controller?.m_TOS != null)
            {
                for (int i = 0; i < controller.m_TOS.Length; i++)
                {
                    map[controller.m_TOS[i].Key] = controller.m_TOS[i].Value ?? string.Empty;
                }
            }

            if (extraLookup != null)
            {
                foreach (var kvp in extraLookup)
                {
                    map[kvp.Key] = kvp.Value;
                }
            }

            return map;
        }

        private static List<SpriteSwapCurveData> ExtractSpriteSwapCurves(
            AnimationClip clip,
            Dictionary<uint, string> hashMap,
            List<ExportLossEntry> losses)
        {
            var result = new List<SpriteSwapCurveData>();
            if (clip.m_PPtrCurves == null || clip.m_PPtrCurves.Length == 0)
            {
                return result;
            }

            for (int i = 0; i < clip.m_PPtrCurves.Length; i++)
            {
                var curve = clip.m_PPtrCurves[i];
                if (curve == null || curve.curve == null || curve.curve.Length == 0)
                {
                    continue;
                }

                string resolvedPath = ResolvePathString(curve.path, hashMap, losses);
                string attr = curve.attribute ?? string.Empty;

                var keyframes = new List<SpriteSwapKeyframeData>(curve.curve.Length);
                bool hasSpriteTarget = curve.classID == (int)ClassIDType.SpriteRenderer
                    || string.Equals(attr, "m_Sprite", StringComparison.OrdinalIgnoreCase);

                for (int k = 0; k < curve.curve.Length; k++)
                {
                    var kf = curve.curve[k];
                    if (kf == null)
                    {
                        continue;
                    }

                    int fileId = kf.value?.m_FileID ?? 0;
                    long pathId = kf.value?.m_PathID ?? 0;
                    string? spriteName = null;
                    Rect2DData? spriteRect = null;
                    string? atlasName = null;

                    if (kf.value != null && (fileId != 0 || pathId != 0))
                    {
                        if (kf.value.TryGet<Sprite>(out var sprite) && sprite != null)
                        {
                            hasSpriteTarget = true;
                            spriteName = sprite.m_Name;
                            if (sprite.m_Rect != null)
                            {
                                spriteRect = new Rect2DData(sprite.m_Rect.x, sprite.m_Rect.y, sprite.m_Rect.width, sprite.m_Rect.height);
                            }
                            if (sprite.m_SpriteAtlas != null && sprite.m_SpriteAtlas.TryGet(out var atlas) && atlas != null)
                            {
                                atlasName = atlas.m_Name;
                            }
                        }
                        else if (hasSpriteTarget)
                        {
                            losses.Add(new ExportLossEntry(
                                Code: "UNRESOLVED_SPRITE_REFERENCE",
                                Category: "Animation2D",
                                Severity: ExportLossSeverity.Warning,
                                Message: $"Sprite swap keyframe at t={kf.time.ToString(CultureInfo.InvariantCulture)}s references unresolved Sprite (fileID={fileId}, pathID={pathId}).",
                                SourceDetail: $"{fileId}:{pathId}"));
                        }
                    }

                    keyframes.Add(new SpriteSwapKeyframeData(
                        kf.time,
                        fileId,
                        pathId,
                        spriteName,
                        spriteRect,
                        atlasName));
                }

                if (hasSpriteTarget && keyframes.Count > 0)
                {
                    keyframes.Sort(static (a, b) => a.Time.CompareTo(b.Time));
                    result.Add(new SpriteSwapCurveData
                    {
                        Path = resolvedPath,
                        ClassId = curve.classID,
                        Attribute = attr,
                        Keyframes = keyframes
                    });
                }
            }

            return result;
        }

        private static void ExtractExplicitTransformAndFloatCurves(
            AnimationClip clip,
            Dictionary<uint, string> hashMap,
            List<Transform2DCurveData> transformCurves,
            List<Property2DCurveData> propertyCurves)
        {
            if (clip.m_PositionCurves != null)
            {
                for (int i = 0; i < clip.m_PositionCurves.Length; i++)
                {
                    AddVector3TransformCurve(clip.m_PositionCurves[i], "localPosition", hashMap, transformCurves);
                }
            }

            if (clip.m_EulerCurves != null)
            {
                for (int i = 0; i < clip.m_EulerCurves.Length; i++)
                {
                    AddVector3TransformCurve(clip.m_EulerCurves[i], "localEulerAngles", hashMap, transformCurves);
                }
            }

            if (clip.m_ScaleCurves != null)
            {
                for (int i = 0; i < clip.m_ScaleCurves.Length; i++)
                {
                    AddVector3TransformCurve(clip.m_ScaleCurves[i], "localScale", hashMap, transformCurves);
                }
            }

            if (clip.m_RotationCurves != null)
            {
                for (int i = 0; i < clip.m_RotationCurves.Length; i++)
                {
                    var rc = clip.m_RotationCurves[i];
                    if (rc?.curve?.m_Curve == null || rc.curve.m_Curve.Length == 0)
                    {
                        continue;
                    }

                    var kfs = new List<Transform2DKeyframeData>(rc.curve.m_Curve.Length);
                    for (int k = 0; k < rc.curve.m_Curve.Length; k++)
                    {
                        var kf = rc.curve.m_Curve[k];
                        kfs.Add(new Transform2DKeyframeData(kf.time, kf.value.X, kf.value.Y, kf.value.Z, kf.value.W));
                    }
                    kfs.Sort(static (a, b) => a.Time.CompareTo(b.Time));

                    transformCurves.Add(new Transform2DCurveData
                    {
                        Path = ResolvePathString(rc.path, hashMap, null),
                        Property = "localRotation",
                        Keyframes = kfs
                    });
                }
            }

            if (clip.m_FloatCurves != null)
            {
                for (int i = 0; i < clip.m_FloatCurves.Length; i++)
                {
                    var fc = clip.m_FloatCurves[i];
                    if (fc?.curve?.m_Curve == null || fc.curve.m_Curve.Length == 0)
                    {
                        continue;
                    }

                    var kfs = new List<Float2DKeyframeData>(fc.curve.m_Curve.Length);
                    for (int k = 0; k < fc.curve.m_Curve.Length; k++)
                    {
                        var kf = fc.curve.m_Curve[k];
                        kfs.Add(new Float2DKeyframeData(kf.time, kf.value, kf.inSlope, kf.outSlope));
                    }
                    kfs.Sort(static (a, b) => a.Time.CompareTo(b.Time));

                    propertyCurves.Add(new Property2DCurveData
                    {
                        Path = ResolvePathString(fc.path, hashMap, null),
                        ClassId = (int)fc.classID,
                        Attribute = fc.attribute ?? string.Empty,
                        Keyframes = kfs
                    });
                }
            }
        }

        private static void AddVector3TransformCurve(
            Vector3Curve? vc,
            string propertyName,
            Dictionary<uint, string> hashMap,
            List<Transform2DCurveData> transformCurves)
        {
            if (vc?.curve?.m_Curve == null || vc.curve.m_Curve.Length == 0)
            {
                return;
            }

            var kfs = new List<Transform2DKeyframeData>(vc.curve.m_Curve.Length);
            for (int k = 0; k < vc.curve.m_Curve.Length; k++)
            {
                var kf = vc.curve.m_Curve[k];
                kfs.Add(new Transform2DKeyframeData(kf.time, kf.value.X, kf.value.Y, kf.value.Z));
            }
            kfs.Sort(static (a, b) => a.Time.CompareTo(b.Time));

            transformCurves.Add(new Transform2DCurveData
            {
                Path = ResolvePathString(vc.path, hashMap, null),
                Property = propertyName,
                Keyframes = kfs
            });
        }

        private static void ExtractGenericClipCurves(
            AnimationClip clip,
            Dictionary<uint, string> hashMap,
            List<Transform2DCurveData> transformCurves,
            List<Property2DCurveData> propertyCurves,
            List<ExportLossEntry> losses)
        {
            var mClip = clip.m_MuscleClip?.m_Clip;
            var bindingConstant = clip.m_ClipBindingConstant;
            if (mClip == null || bindingConstant == null || bindingConstant.genericBindings == null)
            {
                return;
            }

            var bindingLookup = bindingConstant.BuildBindingLookup();
            var bindings = bindingConstant.genericBindings;
            var transformMap = new Dictionary<(uint PathHash, uint Attribute), List<Transform2DKeyframeData>>();
            var floatMap = new Dictionary<(uint PathHash, ClassIDType TypeId, uint Attribute), List<Float2DKeyframeData>>();

            void ConsumeCurveValues(int bindingIndex, float time, float[] values, int offset, ref int cursor)
            {
                int bIdx = bindingLookup.FindBindingIndex(bindingIndex);
                if (bIdx < 0)
                {
                    cursor++;
                    return;
                }

                var binding = bindings[bIdx];
                if (binding.isPPtrCurve == 1)
                {
                    cursor++;
                    return;
                }

                if (binding.typeID == ClassIDType.Transform)
                {
                    int width = bindingLookup.GetWidth(bIdx);

                    if (width >= 3 && offset + cursor + width <= values.Length)
                    {
                        var key = (binding.path, binding.attribute);
                        if (!transformMap.TryGetValue(key, out var list))
                        {
                            list = new List<Transform2DKeyframeData>();
                            transformMap[key] = list;
                        }

                        float t = time < 0f ? 0f : time;
                        float x = values[offset + cursor];
                        float y = values[offset + cursor + 1];
                        float z = values[offset + cursor + 2];
                        float? w = width == 4 ? values[offset + cursor + 3] : null;
                        list.Add(new Transform2DKeyframeData(t, x, y, z, w));
                    }

                    cursor += width;
                }
                else
                {
                    if (offset + cursor < values.Length)
                    {
                        var key = (binding.path, binding.typeID, binding.attribute);
                        if (!floatMap.TryGetValue(key, out var list))
                        {
                            list = new List<Float2DKeyframeData>();
                            floatMap[key] = list;
                        }

                        float t = time < 0f ? 0f : time;
                        list.Add(new Float2DKeyframeData(t, values[offset + cursor]));
                    }
                    cursor++;
                }
            }

            if (mClip.m_StreamedClip != null
                && mClip.m_StreamedClip.TryValidateFrameLayout(out int frameCount)
                && frameCount >= 2)
            {
                var raw = mClip.m_StreamedClip.data;
                int pos = 0;
                for (int f = 0; f < frameCount - 1; f++)
                {
                    mClip.m_StreamedClip.TryReadNextFrame(ref pos, out var header);
                    float t = header.Time < 0f ? 0f : header.Time;
                    int keyOffset = header.KeyOffset;
                    int numKeys = header.KeyCount;
                    for (int c = 0; c < numKeys;)
                    {
                        int slotIndex = unchecked((int)raw[keyOffset + c * 5]);
                        int bIdx = bindingLookup.FindBindingIndex(slotIndex);
                        if (bIdx < 0)
                        {
                            c++;
                            continue;
                        }

                        var binding = bindings[bIdx];
                        if (binding.isPPtrCurve == 1)
                        {
                            c++;
                            continue;
                        }

                        if (binding.typeID == ClassIDType.Transform)
                        {
                            int width = bindingLookup.GetWidth(bIdx);
                            if (width >= 3 && c + width <= numKeys)
                            {
                                var key = (binding.path, binding.attribute);
                                if (!transformMap.TryGetValue(key, out var list))
                                {
                                    list = new List<Transform2DKeyframeData>();
                                    transformMap[key] = list;
                                }

                                float x = BitConverter.UInt32BitsToSingle(raw[keyOffset + c * 5 + 4]);
                                float y = BitConverter.UInt32BitsToSingle(raw[keyOffset + (c + 1) * 5 + 4]);
                                float z = BitConverter.UInt32BitsToSingle(raw[keyOffset + (c + 2) * 5 + 4]);
                                float? w = width == 4 ? BitConverter.UInt32BitsToSingle(raw[keyOffset + (c + 3) * 5 + 4]) : null;
                                list.Add(new Transform2DKeyframeData(t, x, y, z, w));
                            }

                            c += width;
                        }
                        else
                        {
                            var key = (binding.path, binding.typeID, binding.attribute);
                            if (!floatMap.TryGetValue(key, out var list))
                            {
                                list = new List<Float2DKeyframeData>();
                                floatMap[key] = list;
                            }

                            float val = BitConverter.UInt32BitsToSingle(raw[keyOffset + c * 5 + 4]);
                            list.Add(new Float2DKeyframeData(t, val));
                            c++;
                        }
                    }
                }
            }

            if (mClip.m_DenseClip != null && mClip.m_DenseClip.m_SampleRate > 0f)
            {
                var dense = mClip.m_DenseClip;
                int streamCount = (int)(mClip.m_StreamedClip?.curveCount ?? 0);
                for (int f = 0; f < dense.m_FrameCount; f++)
                {
                    float time = dense.m_BeginTime + f / dense.m_SampleRate;
                    int frameOffset = (int)(f * dense.m_CurveCount);
                    for (int c = 0; c < dense.m_CurveCount;)
                    {
                        ConsumeCurveValues(streamCount + c, time, dense.m_SampleArray, frameOffset, ref c);
                    }
                }
            }

            if (mClip.m_ConstantClip != null && mClip.m_ConstantClip.data != null && mClip.m_ConstantClip.data.Length > 0)
            {
                int streamCount = (int)(mClip.m_StreamedClip?.curveCount ?? 0);
                int denseCount = (int)(mClip.m_DenseClip?.m_CurveCount ?? 0);
                float stopTime = clip.m_MuscleClip?.m_StopTime ?? 0f;
                for (int pass = 0; pass < 2; pass++)
                {
                    float t = pass == 0 ? 0f : stopTime;
                    for (int c = 0; c < mClip.m_ConstantClip.data.Length;)
                    {
                        ConsumeCurveValues(streamCount + denseCount + c, t, mClip.m_ConstantClip.data, 0, ref c);
                    }
                    if (stopTime <= 0f)
                    {
                        break;
                    }
                }
            }

            foreach (var kvp in transformMap)
            {
                string prop = kvp.Key.Attribute switch
                {
                    1 => "localPosition",
                    2 => "localRotation",
                    3 => "localScale",
                    4 => "localEulerAngles",
                    _ => $"transform_{kvp.Key.Attribute}"
                };
                kvp.Value.Sort(static (a, b) => a.Time.CompareTo(b.Time));
                transformCurves.Add(new Transform2DCurveData
                {
                    Path = ResolvePathHash(kvp.Key.PathHash, hashMap, losses),
                    Property = prop,
                    Keyframes = kvp.Value
                });
            }

            foreach (var kvp in floatMap)
            {
                kvp.Value.Sort(static (a, b) => a.Time.CompareTo(b.Time));
                string attrName = Known2DAttributeHashes.TryGetValue(kvp.Key.Attribute, out var known)
                    ? known
                    : $"attr_{kvp.Key.Attribute}";
                propertyCurves.Add(new Property2DCurveData
                {
                    Path = ResolvePathHash(kvp.Key.PathHash, hashMap, losses),
                    ClassId = (int)kvp.Key.TypeId,
                    Attribute = attrName,
                    Keyframes = kvp.Value
                });
            }
        }

        private static string ResolvePathHash(uint hash, Dictionary<uint, string> hashMap, List<ExportLossEntry>? losses)
        {
            if (hash == 0u)
            {
                return string.Empty;
            }

            if (hashMap.TryGetValue(hash, out var resolved))
            {
                return resolved;
            }

            losses?.Add(new ExportLossEntry(
                Code: "UNRESOLVED_PATH_HASH",
                Category: "Animation2D",
                Severity: ExportLossSeverity.Info,
                Message: $"Animation binding path hash {hash} could not be resolved to a hierarchy path.",
                SourceDetail: hash.ToString(CultureInfo.InvariantCulture)));
            return $"path_{hash}";
        }

        private static string ResolvePathString(string? rawPath, Dictionary<uint, string> hashMap, List<ExportLossEntry>? losses)
        {
            if (string.IsNullOrEmpty(rawPath))
            {
                return string.Empty;
            }

            if (rawPath.StartsWith("path_", StringComparison.Ordinal)
                && uint.TryParse(rawPath.AsSpan(5), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint hash))
            {
                return ResolvePathHash(hash, hashMap, losses);
            }

            return rawPath;
        }

        private static List<Animation2DEventData> ExtractEvents(AnimationClip clip)
        {
            var result = new List<Animation2DEventData>();
            if (clip.m_Events == null || clip.m_Events.Length == 0)
            {
                return result;
            }

            for (int i = 0; i < clip.m_Events.Length; i++)
            {
                var ev = clip.m_Events[i];
                if (ev == null)
                {
                    continue;
                }

                result.Add(new Animation2DEventData(
                    ev.time,
                    ev.functionName ?? string.Empty,
                    ev.data ?? string.Empty,
                    ev.floatParameter,
                    ev.intParameter));
            }

            result.Sort(static (a, b) =>
            {
                int cmp = a.Time.CompareTo(b.Time);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.FunctionName, b.FunctionName);
            });
            return result;
        }

        private static float ComputeDuration(
            AnimationClip clip,
            List<SpriteSwapCurveData> spriteCurves,
            List<Transform2DCurveData> transformCurves,
            List<Property2DCurveData> propertyCurves,
            List<Animation2DEventData> events)
        {
            if (clip.m_MuscleClip != null && clip.m_MuscleClip.m_StopTime > clip.m_MuscleClip.m_StartTime)
            {
                return clip.m_MuscleClip.m_StopTime - clip.m_MuscleClip.m_StartTime;
            }

            float maxTime = 0f;
            for (int i = 0; i < spriteCurves.Count; i++)
            {
                var kfs = spriteCurves[i].Keyframes;
                if (kfs.Count > 0 && kfs[kfs.Count - 1].Time > maxTime)
                {
                    maxTime = kfs[kfs.Count - 1].Time;
                }
            }

            for (int i = 0; i < transformCurves.Count; i++)
            {
                var kfs = transformCurves[i].Keyframes;
                if (kfs.Count > 0 && kfs[kfs.Count - 1].Time > maxTime)
                {
                    maxTime = kfs[kfs.Count - 1].Time;
                }
            }

            for (int i = 0; i < propertyCurves.Count; i++)
            {
                var kfs = propertyCurves[i].Keyframes;
                if (kfs.Count > 0 && kfs[kfs.Count - 1].Time > maxTime)
                {
                    maxTime = kfs[kfs.Count - 1].Time;
                }
            }

            for (int i = 0; i < events.Count; i++)
            {
                if (events[i].Time > maxTime)
                {
                    maxTime = events[i].Time;
                }
            }

            return maxTime;
        }
    }
}
