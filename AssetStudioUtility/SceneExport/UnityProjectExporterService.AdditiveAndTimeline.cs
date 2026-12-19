#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace AssetStudio;

public enum UnityTimelineTrackKind
{
    Animation = 0,
    Activation = 1,
    Audio = 2,
    Group = 3,
    Marker = 4
}

public sealed class UnityTimelineClipDescriptor
{
    public string DisplayName { get; init; } = string.Empty;
    public double Start { get; init; }
    public double Duration { get; init; } = 1.0;
    public double TimeScale { get; init; } = 1.0;
    public double ClipIn { get; init; }
    public double EaseInDuration { get; init; }
    public double EaseOutDuration { get; init; }
    public double BlendInDuration { get; init; } = -1.0;
    public double BlendOutDuration { get; init; } = -1.0;
    public AnimationClip? AnimationClip { get; init; }
    public AudioClip? AudioClip { get; init; }
    public bool Loop { get; init; }
    public float Volume { get; init; } = 1f;
    public Vector3 PositionOffset { get; init; } = Vector3.Zero;
    public Vector3 EulerAnglesOffset { get; init; } = Vector3.Zero;
    public bool ApplyFootIk { get; init; } = true;
    public bool RemoveStartOffset { get; init; } = true;
}

public sealed class UnityTimelineTrackDescriptor
{
    public string Name { get; init; } = string.Empty;
    public UnityTimelineTrackKind Kind { get; init; }
    public bool Muted { get; init; }
    public bool Locked { get; init; }
    public int PostPlaybackState { get; init; } = 3;
    public float Volume { get; init; } = 1f;
    public float StereoPan { get; init; }
    public float SpatialBlend { get; init; }
    public AssetStudio.Object? SceneBindingTarget { get; init; }
    public List<UnityTimelineClipDescriptor> Clips { get; init; } = new();
}

public sealed class UnityTimelineDescriptor
{
    public required string Name { get; init; }
    public AssetStudio.Object? DirectorComponent { get; init; }
    public GameObject? DirectorOwnerGameObject { get; init; }
    public bool PlayOnAwake { get; init; } = true;
    public int WrapMode { get; init; }
    public int DirectorUpdateMode { get; init; } = 1;
    public double InitialTime { get; init; }
    public double FixedDuration { get; init; }
    public int DurationMode { get; init; }
    public double Framerate { get; init; } = 60.0;
    public List<UnityTimelineTrackDescriptor> Tracks { get; init; } = new();
}

public sealed class UnityProjectTimelineExportEntry
{
    public string TimelineName { get; init; } = string.Empty;
    public string AssetPath { get; init; } = string.Empty;
    public string Guid { get; init; } = string.Empty;
    public string SourceFile { get; init; } = string.Empty;
    public long PathId { get; init; }
    public int TrackCount { get; init; }
    public int AnimationTrackCount { get; init; }
    public int ActivationTrackCount { get; init; }
    public int AudioTrackCount { get; init; }
    public int ClipCount { get; init; }
    public int BoundSceneTracks { get; init; }
    public double Framerate { get; init; } = 60.0;
    public List<string> AnimationClipGuids { get; init; } = new();
    public List<string> AudioClipGuids { get; init; } = new();
}

public sealed partial class UnityProjectExporterService
{
    internal const long TimelineAssetMainObjectFileId = 11400000L;
    internal const long AnimationClipMainObjectFileId = 7400000L;
    internal const long AudioClipMainObjectFileId = 8300000L;

    internal const string TimelineAssetScriptGuid = "bfda56da833e2384a9677cd3c976a436";
    internal const string TimelineAnimationTrackScriptGuid = "d21dcc2386d650c4597f3633c75a1f98";
    internal const string TimelineActivationTrackScriptGuid = "21bf7f712d84d26478ebe6a299f21738";
    internal const string TimelineAudioTrackScriptGuid = "8b22792c3b570444eb18cb78c2af3a74";
    internal const string TimelineGroupTrackScriptGuid = "d0fc6f5187a81dc47999eefade6f0935";
    internal const string TimelineMarkerTrackScriptGuid = "2a16748d9461eae46a725db9776d5390";
    internal const string TimelineAnimationPlayableAssetScriptGuid = "030f85c3f73729f4f976f66ffb23b875";
    internal const string TimelineActivationPlayableAssetScriptGuid = "fde0d25a170598d46a0b9dc16b4527a5";
    internal const string TimelineAudioPlayableAssetScriptGuid = "4f10dd60657c6004587f237a7e90f8e4";

    private sealed class ExportedAnimationClipAsset
    {
        public required AnimationClip Clip { get; init; }
        public required string SafeName { get; init; }
        public required string Guid { get; init; }
        public bool Exported { get; set; }
    }

    private sealed class ExportedAudioClipAsset
    {
        public required AudioClip Clip { get; init; }
        public required string SafeName { get; init; }
        public required string Guid { get; init; }
        public bool Exported { get; set; }
    }

    private sealed class ExportedTimelineClipRecord
    {
        public required long PlayableAssetFileId { get; init; }
        public required string DisplayName { get; init; }
        public double Start { get; init; }
        public double Duration { get; init; } = 1.0;
        public double TimeScale { get; init; } = 1.0;
        public double ClipIn { get; init; }
        public double EaseInDuration { get; init; }
        public double EaseOutDuration { get; init; }
        public double BlendInDuration { get; init; } = -1.0;
        public double BlendOutDuration { get; init; } = -1.0;
        public ExportedAnimationClipAsset? AnimationClip { get; init; }
        public ExportedAudioClipAsset? AudioClip { get; init; }
        public bool Loop { get; init; }
        public float BufferingTime { get; init; } = 0.1f;
        public float Volume { get; init; } = 1f;
        public Vector3 PositionOffset { get; init; } = Vector3.Zero;
        public Vector3 EulerAnglesOffset { get; init; } = Vector3.Zero;
        public bool ApplyFootIk { get; init; } = true;
        public bool RemoveStartOffset { get; init; } = true;
    }

    private sealed class ExportedTimelineTrackRecord
    {
        public required long FileId { get; init; }
        public required UnityTimelineTrackKind Kind { get; init; }
        public required string Name { get; init; }
        public AssetStudio.Object? SourceTrackObject { get; init; }
        public bool Muted { get; init; }
        public bool Locked { get; init; }
        public int PostPlaybackState { get; init; } = 3;
        public float Volume { get; init; } = 1f;
        public float StereoPan { get; init; }
        public float SpatialBlend { get; init; }
        public List<ExportedTimelineClipRecord> Clips { get; } = new();
    }

    private sealed class ExportedTimelineAsset
    {
        public AssetStudio.Object? SourceObject { get; init; }
        public required string SafeName { get; init; }
        public required string Guid { get; init; }
        public string RelativeAssetPath { get; init; } = string.Empty;
        public double FixedDuration { get; init; }
        public int DurationMode { get; init; }
        public double Framerate { get; init; } = 60.0;
        public List<ExportedTimelineTrackRecord> Tracks { get; } = new();
        public Dictionary<AssetStudio.Object, long> TrackFileIdBySourceObject { get; } = new(ReferenceEqualityComparer.Instance);
        public Dictionary<(string FileName, long PathId), long> TrackFileIdByKey { get; } = new();
        public int BoundSceneTrackCount { get; set; }
        public bool Exported { get; set; }
    }

    private sealed class ExportedPlayableDirectorBinding
    {
        public required long TrackFileId { get; init; }
        public AssetStudio.Object? TargetObject { get; init; }
        public SerializedFile? SourceOwnerFile { get; init; }
        public int TargetPPtrFileId { get; init; }
        public long TargetPPtrPathId { get; init; }
    }

    private sealed class ExportedPlayableDirectorData
    {
        public bool Enabled { get; init; } = true;
        public ExportedTimelineAsset? Timeline { get; init; }
        public int InitialState { get; init; } = 1;
        public int WrapMode { get; init; }
        public int DirectorUpdateMode { get; init; } = 1;
        public double InitialTime { get; init; }
        public List<ExportedPlayableDirectorBinding> SceneBindings { get; } = new();
    }

    private static string ResolveTimelinePackageVersion(string? unityVersion)
    {
        if (!string.IsNullOrWhiteSpace(unityVersion))
        {
            var parts = unityVersion.Split('.');
            if (parts.Length >= 2
                && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int major)
                && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int minor))
            {
                if (major >= 7000 || (major == 6000 && minor >= 7))
                {
                    return "6.7.0";
                }
                if (major == 6000)
                {
                    return "1.8.12";
                }
                if (major >= 2022)
                {
                    return "1.7.6";
                }
                if (major == 2021)
                {
                    return "1.6.5";
                }
            }
        }
        return "1.8.12";
    }

    private static ExportedAnimationClipAsset RegisterAnimationClipAsset(AnimationClip clip, ExportState state)
    {
        if (state.AnimationClipsByRef.TryGetValue(clip, out var byRef))
        {
            return byRef;
        }

        var sfName = clip.assetsFile?.fileName ?? string.Empty;
        var key = (sfName, clip.m_PathID);
        if (clip.m_PathID != 0 && state.AnimationClipsByKey.TryGetValue(key, out var existing))
        {
            state.AnimationClipsByRef[clip] = existing;
            return existing;
        }

        var safeName = state.AllocateUniqueAssetName(state.UsedAnimationClipFileNames, clip.m_Name, "AnimationClip", clip.m_PathID);
        var guid = ComputeUnityAssetGuid("animation-clip", sfName, clip.m_PathID, safeName);
        var asset = new ExportedAnimationClipAsset
        {
            Clip = clip,
            SafeName = safeName,
            Guid = guid
        };

        state.AnimationClipsByRef[clip] = asset;
        if (clip.m_PathID != 0)
        {
            state.AnimationClipsByKey[key] = asset;
        }
        state.AnimationClipsToExport.Add(asset);
        return asset;
    }

    private static ExportedAudioClipAsset RegisterAudioClipAsset(AudioClip clip, ExportState state)
    {
        if (state.AudioClipsByRef.TryGetValue(clip, out var byRef))
        {
            return byRef;
        }

        var sfName = clip.assetsFile?.fileName ?? string.Empty;
        var key = (sfName, clip.m_PathID);
        if (clip.m_PathID != 0 && state.AudioClipsByKey.TryGetValue(key, out var existing))
        {
            state.AudioClipsByRef[clip] = existing;
            return existing;
        }

        var safeName = state.AllocateUniqueAssetName(state.UsedAudioClipFileNames, clip.m_Name, "AudioClip", clip.m_PathID);
        var guid = ComputeUnityAssetGuid("audio-clip", sfName, clip.m_PathID, safeName);
        var asset = new ExportedAudioClipAsset
        {
            Clip = clip,
            SafeName = safeName,
            Guid = guid
        };

        state.AudioClipsByRef[clip] = asset;
        if (clip.m_PathID != 0)
        {
            state.AudioClipsByKey[key] = asset;
        }
        state.AudioClipsToExport.Add(asset);
        return asset;
    }

    private static bool TryRegisterPlayableDirectorComponent(
        GameObject go,
        SceneNodeRecord node,
        AssetStudio.Object directorObj,
        ExportState state)
    {
        if (!state.Options.ExportPlayableDirectors)
        {
            return false;
        }

        var compId = state.AllocateFileId();
        state.RegisterLocalObject(directorObj, compId);
        state.PlayableDirectorCount++;
        state.RequiresTimelinePackage = true;

        var fields = ReadNativeObjectFields(directorObj, state, recordDiagnostics: false, ownerGameObjectName: go.m_Name);
        bool enabled = fields == null || ReadBoolField(fields, "m_Enabled", true);
        int initialState = fields != null
            ? (fields.Contains("m_InitialState")
                ? ReadIntField(fields, "m_InitialState", 1)
                : (ReadBoolField(fields, "m_PlayOnAwake", true) ? 1 : 0))
            : 1;
        int wrapMode = fields != null ? ReadIntField(fields, "m_WrapMode", 0) : 0;
        int updateMode = fields != null ? ReadIntField(fields, "m_DirectorUpdateMode", 1) : 1;
        double initialTime = fields != null ? ReadDoubleField(fields, "m_InitialTime", 0.0) : 0.0;

        ExportedTimelineAsset? timeline = null;
        if (fields != null && directorObj.assetsFile != null
            && fields["m_PlayableAsset"] is IDictionary paDict
            && TryReadPPtrPair(paDict, out int paFileId, out long paPathId) && paPathId != 0)
        {
            var resolved = ResolveExternalOrLocalObject(directorObj.assetsFile, paFileId, paPathId, state);
            if (resolved != null)
            {
                timeline = RegisterSerializedTimelineAsset(resolved, state);
            }
            else
            {
                state.RecordMissingAsset("TimelineAsset", paPathId, ResolvePPtrFileName(directorObj.assetsFile, paFileId), go.m_Name ?? string.Empty);
            }
        }

        var directorData = new ExportedPlayableDirectorData
        {
            Enabled = enabled,
            Timeline = timeline,
            InitialState = initialState,
            WrapMode = wrapMode,
            DirectorUpdateMode = updateMode,
            InitialTime = initialTime
        };

        if (fields != null && timeline != null && fields["m_SceneBindings"] is IEnumerable bindings)
        {
            foreach (var item in bindings)
            {
                if (item is not IDictionary bDict) continue;
                if (bDict["key"] is not IDictionary keyDict || !TryReadPPtrPair(keyDict, out int kfId, out long kpId) || kpId == 0)
                {
                    continue;
                }

                long trackFileId = 0;
                var keySfName = ResolvePPtrFileName(directorObj.assetsFile, kfId);
                if (!timeline.TrackFileIdByKey.TryGetValue((keySfName, kpId), out trackFileId))
                {
                    if (directorObj.assetsFile != null)
                    {
                        var keyObj = ResolveExternalOrLocalObject(directorObj.assetsFile, kfId, kpId, state);
                        if (keyObj != null)
                        {
                            timeline.TrackFileIdBySourceObject.TryGetValue(keyObj, out trackFileId);
                        }
                    }
                }

                if (trackFileId == 0)
                {
                    continue;
                }

                int vfId = 0;
                long vpId = 0;
                AssetStudio.Object? targetObj = null;
                if (bDict["value"] is IDictionary valDict && TryReadPPtrPair(valDict, out vfId, out vpId) && vpId != 0)
                {
                    if (directorObj.assetsFile != null)
                    {
                        targetObj = ResolveExternalOrLocalObject(directorObj.assetsFile, vfId, vpId, state);
                    }
                }

                directorData.SceneBindings.Add(new ExportedPlayableDirectorBinding
                {
                    TrackFileId = trackFileId,
                    TargetObject = targetObj,
                    SourceOwnerFile = directorObj.assetsFile,
                    TargetPPtrFileId = vfId,
                    TargetPPtrPathId = vpId
                });
            }
        }

        var rec = new ExportedComponentRecord
        {
            Kind = ExportedComponentKind.PlayableDirector,
            FileId = compId,
            OwnerGameObjectFileId = node.GameObjectFileId,
            OwnerGameObjectName = go.m_Name ?? string.Empty,
            OwnerNode = node,
            SourceObject = directorObj,
            PlayableDirectorData = directorData
        };
        node.Components.Add(rec);
        state.PlayableDirectorRecords.Add(rec);
        return true;
    }

    private static ExportedTimelineAsset RegisterSerializedTimelineAsset(AssetStudio.Object timelineObj, ExportState state)
    {
        if (state.TimelinesByRef.TryGetValue(timelineObj, out var byRef))
        {
            return byRef;
        }

        var sfName = timelineObj.assetsFile?.fileName ?? string.Empty;
        var key = (sfName, timelineObj.m_PathID);
        if (timelineObj.m_PathID != 0 && state.TimelinesByKey.TryGetValue(key, out var existing))
        {
            state.TimelinesByRef[timelineObj] = existing;
            return existing;
        }

        string rawName = timelineObj is NamedObject no && !string.IsNullOrWhiteSpace(no.m_Name)
            ? no.m_Name
            : (timelineObj is MonoBehaviour mb && !string.IsNullOrWhiteSpace(mb.m_Name) ? mb.m_Name : $"Timeline_{timelineObj.m_PathID}");
        var safeName = state.AllocateUniqueAssetName(state.UsedTimelineFileNames, rawName, "Timeline", timelineObj.m_PathID);
        var guid = ComputeUnityAssetGuid("timeline-asset", sfName, timelineObj.m_PathID, safeName);

        var fields = timelineObj is MonoBehaviour tlMb
            ? ReadMonoBehaviourFields(tlMb, state, recordDiagnostics: false, ownerGameObjectName: safeName)
            : ReadNativeObjectFields(timelineObj, state, recordDiagnostics: false, ownerGameObjectName: safeName);

        double fixedDuration = fields != null ? ReadDoubleField(fields, "m_FixedDuration", 0.0) : 0.0;
        int durationMode = fields != null ? ReadIntField(fields, "m_DurationMode", 0) : 0;
        double framerate = 60.0;
        if (fields?["m_EditorSettings"] is IDictionary edSettings)
        {
            double fps = ReadDoubleField(edSettings, "m_Framerate", 60.0);
            if (double.IsFinite(fps) && fps > 0.0)
            {
                framerate = fps;
            }
        }

        var timeline = new ExportedTimelineAsset
        {
            SourceObject = timelineObj,
            SafeName = safeName,
            Guid = guid,
            RelativeAssetPath = $"Assets/Timelines/{safeName}.playable",
            FixedDuration = double.IsFinite(fixedDuration) && fixedDuration >= 0.0 ? fixedDuration : 0.0,
            DurationMode = durationMode,
            Framerate = framerate
        };

        long nextTrackFileId = 11400100L;
        long nextClipAssetFileId = 11401000L;

        if (fields != null && timelineObj.assetsFile != null && fields["m_Tracks"] is IEnumerable rawTracks)
        {
            foreach (var trackItem in rawTracks)
            {
                if (trackItem is not IDictionary tDict || !TryReadPPtrPair(tDict, out int tfId, out long tpId) || tpId == 0)
                {
                    continue;
                }

                var trackObj = ResolveExternalOrLocalObject(timelineObj.assetsFile, tfId, tpId, state);
                if (trackObj == null)
                {
                    continue;
                }

                var trackFields = trackObj is MonoBehaviour tMb
                    ? ReadMonoBehaviourFields(tMb, state, recordDiagnostics: false, ownerGameObjectName: safeName)
                    : ReadNativeObjectFields(trackObj, state, recordDiagnostics: false, ownerGameObjectName: safeName);

                var trackKind = ClassifyTimelineTrackKind(trackObj, trackFields, state);
                string trackName = (trackObj is NamedObject tno && !string.IsNullOrWhiteSpace(tno.m_Name))
                    ? tno.m_Name
                    : (trackFields?["m_Name"]?.ToString() ?? $"{trackKind} Track");
                if (string.IsNullOrWhiteSpace(trackName))
                {
                    trackName = $"{trackKind} Track";
                }

                long trackFileId = nextTrackFileId++;
                var trackRec = new ExportedTimelineTrackRecord
                {
                    FileId = trackFileId,
                    Kind = trackKind,
                    Name = trackName,
                    SourceTrackObject = trackObj,
                    Muted = trackFields != null && ReadBoolField(trackFields, "m_Muted", false),
                    Locked = trackFields != null && ReadBoolField(trackFields, "m_Locked", false),
                    PostPlaybackState = trackFields != null ? ReadIntField(trackFields, "m_PostPlaybackState", 3) : 3,
                    Volume = ReadNestedFloatField(trackFields, "m_TrackProperties", "volume", 1f),
                    StereoPan = ReadNestedFloatField(trackFields, "m_TrackProperties", "stereoPan", 0f),
                    SpatialBlend = ReadNestedFloatField(trackFields, "m_TrackProperties", "spatialBlend", 0f)
                };

                if (trackFields != null && trackFields["m_Clips"] is IEnumerable rawClips)
                {
                    foreach (var clipItem in rawClips)
                    {
                        if (clipItem is not IDictionary cDict) continue;
                        var clipRec = BuildSerializedTimelineClip(trackObj.assetsFile ?? timelineObj.assetsFile, trackKind, cDict, ref nextClipAssetFileId, state);
                        if (clipRec != null)
                        {
                            trackRec.Clips.Add(clipRec);
                        }
                    }
                }

                timeline.Tracks.Add(trackRec);
                timeline.TrackFileIdBySourceObject[trackObj] = trackFileId;
                var trackSfName = trackObj.assetsFile?.fileName ?? ResolvePPtrFileName(timelineObj.assetsFile, tfId);
                if (tpId != 0)
                {
                    timeline.TrackFileIdByKey[(trackSfName, tpId)] = trackFileId;
                }
            }
        }

        state.TimelinesByRef[timelineObj] = timeline;
        if (timelineObj.m_PathID != 0)
        {
            state.TimelinesByKey[key] = timeline;
        }
        state.TimelinesToExport.Add(timeline);
        state.RequiresTimelinePackage = true;
        return timeline;
    }

    private static ExportedTimelineClipRecord? BuildSerializedTimelineClip(
        SerializedFile? ownerFile,
        UnityTimelineTrackKind trackKind,
        IDictionary clipDict,
        ref long nextClipAssetFileId,
        ExportState state)
    {
        double start = ReadDoubleField(clipDict, "m_Start", 0.0);
        double duration = ReadDoubleField(clipDict, "m_Duration", 1.0);
        double timeScale = ReadDoubleField(clipDict, "m_TimeScale", 1.0);
        double clipIn = ReadDoubleField(clipDict, "m_ClipIn", 0.0);
        double easeIn = ReadDoubleField(clipDict, "m_EaseInDuration", 0.0);
        double easeOut = ReadDoubleField(clipDict, "m_EaseOutDuration", 0.0);
        double blendIn = ReadDoubleField(clipDict, "m_BlendInDuration", -1.0);
        double blendOut = ReadDoubleField(clipDict, "m_BlendOutDuration", -1.0);
        string displayName = clipDict["m_DisplayName"]?.ToString() ?? string.Empty;

        if (!double.IsFinite(start) || start < 0.0) start = 0.0;
        if (!double.IsFinite(duration) || duration <= 0.0) duration = 1.0;
        if (!double.IsFinite(timeScale) || timeScale <= 0.0) timeScale = 1.0;
        if (!double.IsFinite(clipIn) || clipIn < 0.0) clipIn = 0.0;

        ExportedAnimationClipAsset? animAsset = null;
        ExportedAudioClipAsset? audioAsset = null;
        bool loop = false;
        float bufferingTime = 0.1f;
        float volume = 1f;
        Vector3 posOffset = Vector3.Zero;
        Vector3 eulerOffset = Vector3.Zero;
        bool applyFootIk = true;
        bool removeStartOffset = true;

        if (ownerFile != null && clipDict["m_Asset"] is IDictionary assetPtr && TryReadPPtrPair(assetPtr, out int afId, out long apId) && apId != 0)
        {
            var playableObj = ResolveExternalOrLocalObject(ownerFile, afId, apId, state);
            if (playableObj != null)
            {
                var pFields = playableObj is MonoBehaviour pMb
                    ? ReadMonoBehaviourFields(pMb, state, recordDiagnostics: false)
                    : ReadNativeObjectFields(playableObj, state, recordDiagnostics: false);

                if (pFields != null)
                {
                    loop = ReadBoolField(pFields, "m_Loop", false);
                    bufferingTime = ReadFloatField(pFields, "m_bufferingTime", 0.1f);
                    volume = ReadNestedFloatField(pFields, "m_ClipProperties", "volume", 1f);
                    posOffset = ReadVector3Field(pFields, "m_Position", Vector3.Zero);
                    eulerOffset = ReadVector3Field(pFields, "m_EulerAngles", Vector3.Zero);
                    applyFootIk = ReadBoolField(pFields, "m_ApplyFootIK", true);
                    removeStartOffset = ReadBoolField(pFields, "m_RemoveStartOffset", true);

                    if (pFields["m_Clip"] is IDictionary clipPtr && TryReadPPtrPair(clipPtr, out int cfId, out long cpId) && cpId != 0)
                    {
                        var mediaObj = ResolveExternalOrLocalObject(playableObj.assetsFile ?? ownerFile, cfId, cpId, state);
                        if (mediaObj is AnimationClip animClip)
                        {
                            animAsset = RegisterAnimationClipAsset(animClip, state);
                            if (string.IsNullOrWhiteSpace(displayName)) displayName = animClip.m_Name ?? animAsset.SafeName;
                        }
                        else if (mediaObj is AudioClip audioClip)
                        {
                            audioAsset = RegisterAudioClipAsset(audioClip, state);
                            if (string.IsNullOrWhiteSpace(displayName)) displayName = audioClip.m_Name ?? audioAsset.SafeName;
                        }
                    }
                }
            }
        }

        if (string.IsNullOrWhiteSpace(displayName))
        {
            displayName = trackKind switch
            {
                UnityTimelineTrackKind.Animation => "AnimationClip",
                UnityTimelineTrackKind.Activation => "Active",
                UnityTimelineTrackKind.Audio => "AudioClip",
                _ => "Clip"
            };
        }

        return new ExportedTimelineClipRecord
        {
            PlayableAssetFileId = nextClipAssetFileId++,
            DisplayName = displayName,
            Start = start,
            Duration = duration,
            TimeScale = timeScale,
            ClipIn = clipIn,
            EaseInDuration = double.IsFinite(easeIn) ? Math.Max(0.0, easeIn) : 0.0,
            EaseOutDuration = double.IsFinite(easeOut) ? Math.Max(0.0, easeOut) : 0.0,
            BlendInDuration = double.IsFinite(blendIn) ? blendIn : -1.0,
            BlendOutDuration = double.IsFinite(blendOut) ? blendOut : -1.0,
            AnimationClip = animAsset,
            AudioClip = audioAsset,
            Loop = loop,
            BufferingTime = float.IsFinite(bufferingTime) && bufferingTime > 0f ? bufferingTime : 0.1f,
            Volume = float.IsFinite(volume) ? Math.Clamp(volume, 0f, 1f) : 1f,
            PositionOffset = posOffset,
            EulerAnglesOffset = eulerOffset,
            ApplyFootIk = applyFootIk,
            RemoveStartOffset = removeStartOffset
        };
    }

    private static UnityTimelineTrackKind ClassifyTimelineTrackKind(
        AssetStudio.Object trackObj,
        IDictionary? trackFields,
        ExportState state)
    {
        if (trackObj is MonoBehaviour mb)
        {
            var ms = ResolveMonoScript(mb, state);
            var cls = ms?.m_ClassName?.Trim() ?? string.Empty;
            if (string.Equals(cls, "AnimationTrack", StringComparison.OrdinalIgnoreCase)) return UnityTimelineTrackKind.Animation;
            if (string.Equals(cls, "ActivationTrack", StringComparison.OrdinalIgnoreCase)) return UnityTimelineTrackKind.Activation;
            if (string.Equals(cls, "AudioTrack", StringComparison.OrdinalIgnoreCase)) return UnityTimelineTrackKind.Audio;
            if (string.Equals(cls, "GroupTrack", StringComparison.OrdinalIgnoreCase)) return UnityTimelineTrackKind.Group;
            if (string.Equals(cls, "MarkerTrack", StringComparison.OrdinalIgnoreCase)) return UnityTimelineTrackKind.Marker;
        }

        if (trackFields != null)
        {
            if (trackFields.Contains("m_PostPlaybackState")) return UnityTimelineTrackKind.Activation;
            if (trackFields.Contains("m_TrackProperties") || trackFields.Contains("m_BufferingTime")) return UnityTimelineTrackKind.Audio;
            if (trackFields.Contains("m_InfiniteClip") || trackFields.Contains("m_ApplyAvatarMask") || trackFields.Contains("m_TrackOffset")) return UnityTimelineTrackKind.Animation;
        }

        return UnityTimelineTrackKind.Animation;
    }

    private static void RegisterExplicitTimelineDescriptors(ExportState state)
    {
        RegisterTimelineDescriptorList(state.Options.Timelines, state);
    }

    private static void RegisterTimelineDescriptorList(
        IReadOnlyList<UnityTimelineDescriptor>? descriptors,
        ExportState state)
    {
        if (!state.Options.ExportPlayableDirectors || descriptors is not { Count: > 0 })
        {
            return;
        }

        for (int i = 0; i < descriptors.Count; i++)
        {
            var desc = descriptors[i];
            if (desc == null) continue;

            var bindings = new List<ExportedPlayableDirectorBinding>();
            if (!state.TimelinesByDescriptor.TryGetValue(desc, out var timeline))
            {
                var safeName = state.AllocateUniqueAssetName(state.UsedTimelineFileNames, desc.Name, "Timeline", state.TimelinesToExport.Count + 1);
                var guid = ComputeUnityAssetGuid("timeline-asset", "descriptor", state.TimelinesToExport.Count + 1, safeName);

                timeline = new ExportedTimelineAsset
                {
                    SafeName = safeName,
                    Guid = guid,
                    RelativeAssetPath = $"Assets/Timelines/{safeName}.playable",
                    FixedDuration = desc.FixedDuration >= 0.0 && double.IsFinite(desc.FixedDuration) ? desc.FixedDuration : 0.0,
                    DurationMode = desc.DurationMode,
                    Framerate = desc.Framerate > 0.0 && double.IsFinite(desc.Framerate) ? desc.Framerate : 60.0
                };

                long nextTrackId = 11400100L;
                long nextClipId = 11401000L;

                for (int t = 0; t < desc.Tracks.Count; t++)
                {
                    var td = desc.Tracks[t];
                    if (td == null) continue;
                    long trackFileId = nextTrackId++;
                    var trackRec = new ExportedTimelineTrackRecord
                    {
                        FileId = trackFileId,
                        Kind = td.Kind,
                        Name = string.IsNullOrWhiteSpace(td.Name) ? $"{td.Kind} Track" : td.Name,
                        Muted = td.Muted,
                        Locked = td.Locked,
                        PostPlaybackState = td.PostPlaybackState,
                        Volume = td.Volume,
                        StereoPan = td.StereoPan,
                        SpatialBlend = td.SpatialBlend
                    };

                    for (int c = 0; c < td.Clips.Count; c++)
                    {
                        var cd = td.Clips[c];
                        if (cd == null) continue;
                        var anim = cd.AnimationClip != null ? RegisterAnimationClipAsset(cd.AnimationClip, state) : null;
                        var audio = cd.AudioClip != null ? RegisterAudioClipAsset(cd.AudioClip, state) : null;
                        trackRec.Clips.Add(new ExportedTimelineClipRecord
                        {
                            PlayableAssetFileId = nextClipId++,
                            DisplayName = string.IsNullOrWhiteSpace(cd.DisplayName) ? $"{td.Kind}Clip_{c}" : cd.DisplayName,
                            Start = Math.Max(0.0, cd.Start),
                            Duration = cd.Duration > 0.0 ? cd.Duration : 1.0,
                            TimeScale = cd.TimeScale > 0.0 ? cd.TimeScale : 1.0,
                            ClipIn = Math.Max(0.0, cd.ClipIn),
                            EaseInDuration = Math.Max(0.0, cd.EaseInDuration),
                            EaseOutDuration = Math.Max(0.0, cd.EaseOutDuration),
                            BlendInDuration = cd.BlendInDuration,
                            BlendOutDuration = cd.BlendOutDuration,
                            AnimationClip = anim,
                            AudioClip = audio,
                            Loop = cd.Loop,
                            Volume = Math.Clamp(cd.Volume, 0f, 1f),
                            PositionOffset = cd.PositionOffset,
                            EulerAnglesOffset = cd.EulerAnglesOffset,
                            ApplyFootIk = cd.ApplyFootIk,
                            RemoveStartOffset = cd.RemoveStartOffset
                        });
                    }

                    timeline.Tracks.Add(trackRec);
                }

                state.TimelinesByDescriptor[desc] = timeline;
                state.TimelinesToExport.Add(timeline);
                state.RequiresTimelinePackage = true;
            }

            int trackIdx = 0;
            for (int t = 0; t < desc.Tracks.Count; t++)
            {
                var td = desc.Tracks[t];
                if (td == null) continue;
                if (trackIdx < timeline.Tracks.Count && td.SceneBindingTarget != null)
                {
                    bindings.Add(new ExportedPlayableDirectorBinding
                    {
                        TrackFileId = timeline.Tracks[trackIdx].FileId,
                        TargetObject = td.SceneBindingTarget,
                        SourceOwnerFile = td.SceneBindingTarget.assetsFile,
                        TargetPPtrFileId = 0,
                        TargetPPtrPathId = td.SceneBindingTarget.m_PathID
                    });
                }
                trackIdx++;
            }

            SceneNodeRecord? ownerNode = null;
            if (desc.DirectorOwnerGameObject != null)
            {
                for (int n = 0; n < state.SceneNodes.Count; n++)
                {
                    if (ReferenceEquals(state.SceneNodes[n].GameObject, desc.DirectorOwnerGameObject))
                    {
                        ownerNode = state.SceneNodes[n];
                        break;
                    }
                }
            }

            if (ownerNode != null)
            {
                var compId = state.AllocateFileId();
                if (desc.DirectorComponent != null)
                {
                    state.RegisterLocalObject(desc.DirectorComponent, compId);
                }
                state.PlayableDirectorCount++;

                var data = new ExportedPlayableDirectorData
                {
                    Enabled = true,
                    Timeline = timeline,
                    InitialState = desc.PlayOnAwake ? 1 : 0,
                    WrapMode = desc.WrapMode,
                    DirectorUpdateMode = desc.DirectorUpdateMode,
                    InitialTime = desc.InitialTime
                };
                data.SceneBindings.AddRange(bindings);

                var rec = new ExportedComponentRecord
                {
                    Kind = ExportedComponentKind.PlayableDirector,
                    FileId = compId,
                    OwnerGameObjectFileId = ownerNode.GameObjectFileId,
                    OwnerGameObjectName = ownerNode.GameObject.m_Name ?? string.Empty,
                    OwnerNode = ownerNode,
                    SourceObject = desc.DirectorComponent,
                    PlayableDirectorData = data
                };
                ownerNode.Components.Add(rec);
                state.PlayableDirectorRecords.Add(rec);
            }
        }
    }

    private static void AttachOnDemandTimelineBindingComponents(ExportState state)
    {
        if (state.PlayableDirectorRecords.Count == 0)
        {
            return;
        }

        var nodeByGo = new Dictionary<GameObject, SceneNodeRecord>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < state.SceneNodes.Count; i++)
        {
            nodeByGo.TryAdd(state.SceneNodes[i].GameObject, state.SceneNodes[i]);
        }

        for (int d = 0; d < state.PlayableDirectorRecords.Count; d++)
        {
            var data = state.PlayableDirectorRecords[d].PlayableDirectorData;
            if (data == null) continue;

            for (int b = 0; b < data.SceneBindings.Count; b++)
            {
                var binding = data.SceneBindings[b];
                var target = binding.TargetObject;
                if (target == null && binding.SourceOwnerFile != null && binding.TargetPPtrPathId != 0)
                {
                    target = ResolveExternalOrLocalObject(binding.SourceOwnerFile, binding.TargetPPtrFileId, binding.TargetPPtrPathId, state);
                }
                if (target == null) continue;

                if (state.LocalFileIdByObject.ContainsKey(target))
                {
                    continue;
                }

                if (target.type == ClassIDType.Animator || target.type == ClassIDType.AudioSource)
                {
                    SceneNodeRecord? ownerNode = null;
                    GameObject? ownerGo = null;
                    if (target is Component comp && comp.m_GameObject != null && !comp.m_GameObject.IsNull)
                    {
                        comp.m_GameObject.TryGet(out ownerGo);
                        if (ownerGo == null && comp.assetsFile != null)
                        {
                            ownerGo = ResolveExternalOrLocalObject(comp.assetsFile, comp.m_GameObject.m_FileID, comp.m_GameObject.m_PathID, state) as GameObject;
                        }
                    }

                    if (ownerGo == null && target.assetsFile != null)
                    {
                        var targetFields = ReadNativeObjectFields(target, state, recordDiagnostics: false);
                        if (targetFields != null && targetFields["m_GameObject"] is IDictionary goDict
                            && TryReadPPtrPair(goDict, out int gfId, out long gpId) && gpId != 0)
                        {
                            ownerGo = ResolveExternalOrLocalObject(target.assetsFile, gfId, gpId, state) as GameObject;
                        }
                    }

                    if (ownerGo != null)
                    {
                        nodeByGo.TryGetValue(ownerGo, out ownerNode);
                    }

                    // Fallback: scan SceneNodes' m_Components PPtrs (covers AssetStudio.Object AudioSource without TypeTree)
                    if (ownerNode == null && target.m_PathID != 0)
                    {
                        var targetSfName = target.assetsFile?.fileName ?? string.Empty;
                        for (int n = 0; n < state.SceneNodes.Count && ownerNode == null; n++)
                        {
                            var candGo = state.SceneNodes[n].GameObject;
                            if (candGo.m_Components == null) continue;
                            for (int c = 0; c < candGo.m_Components.Length; c++)
                            {
                                var cp = candGo.m_Components[c];
                                if (cp != null && cp.m_PathID == target.m_PathID
                                    && string.Equals(ResolvePPtrFileName(candGo.assetsFile, cp.m_FileID), targetSfName, StringComparison.OrdinalIgnoreCase))
                                {
                                    ownerNode = state.SceneNodes[n];
                                    ownerGo = candGo;
                                    break;
                                }
                            }
                        }
                    }

                    if (ownerNode != null)
                    {
                        long compFileId = state.AllocateFileId();
                        state.RegisterLocalObject(target, compFileId);
                        ownerNode.Components.Add(new ExportedComponentRecord
                        {
                            Kind = target.type == ClassIDType.Animator ? ExportedComponentKind.Animator : ExportedComponentKind.AudioSource,
                            FileId = compFileId,
                            OwnerGameObjectFileId = ownerNode.GameObjectFileId,
                            OwnerGameObjectName = ownerGo?.m_Name ?? ownerNode.GameObject.m_Name ?? string.Empty,
                            OwnerNode = ownerNode,
                            SourceObject = target
                        });
                    }
                }
            }
        }
    }

    private static void ExportTimelineAndMediaAssets(
        ExportState state,
        string assetsDir,
        CancellationToken cancellationToken)
    {
        if (state.AnimationClipsToExport.Count > 0)
        {
            var animDir = EnsureConfinedDirectory(state.RootDirWithSep, Path.Combine(assetsDir, "Animations"));
            var animDirMeta = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(assetsDir, "Animations.meta"));
            if (!File.Exists(animDirMeta))
            {
                WriteFolderMeta(state.RootDirWithSep, animDirMeta, "Animations");
            }

            var emptyBones = new Dictionary<uint, string>();
            var emptyMorphs = new Dictionary<uint, string>();

            for (int i = 0; i < state.AnimationClipsToExport.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var anim = state.AnimationClipsToExport[i];
                if (anim.Exported) continue;

                var animPath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(animDir, anim.SafeName + ".anim"));
                var animMeta = EnsureConfinedPath(state.RootDirWithSep, animPath + ".meta");
                try
                {
                    bool hasNativeCurveData = anim.Clip.m_MuscleClip?.m_Clip != null
                        || anim.Clip.m_FloatCurves is { Length: > 0 }
                        || anim.Clip.m_PositionCurves is { Length: > 0 }
                        || anim.Clip.m_RotationCurves is { Length: > 0 }
                        || anim.Clip.m_EulerCurves is { Length: > 0 }
                        || anim.Clip.m_ScaleCurves is { Length: > 0 };

                    if (hasNativeCurveData)
                    {
                        AssetExportHelper.ExportAnimationClipToFile(anim.Clip, animPath, emptyBones, emptyMorphs);
                    }
                    else
                    {
                        WriteMinimalValidAnimationClipFile(animPath, anim.Clip, anim.SafeName);
                    }

                    WriteNativeAssetMetaFile(animMeta, anim.Guid, AnimationClipMainObjectFileId);
                    anim.Exported = true;
                }
                catch (OperationCanceledException)
                {
                    AssetExportHelper.TryDeletePartialExport(animPath);
                    throw;
                }
                catch (Exception ex)
                {
                    AssetExportHelper.TryDeletePartialExport(animPath);
                    WriteMinimalValidAnimationClipFile(animPath, anim.Clip, anim.SafeName);
                    WriteNativeAssetMetaFile(animMeta, anim.Guid, AnimationClipMainObjectFileId);
                    anim.Exported = true;
                    state.RecordAssetPartial(
                        "AnimationClip",
                        anim.Clip.m_Name ?? anim.SafeName,
                        anim.Clip.assetsFile?.fileName,
                        anim.Clip.m_PathID,
                        "AnimationClipFallbackYaml",
                        anim.SafeName + ".anim",
                        $"AnimationClip '{anim.SafeName}' fell back to minimal Unity YAML clip ({ex.Message}).");
                }
            }
        }

        if (state.AudioClipsToExport.Count > 0)
        {
            var audioDir = EnsureConfinedDirectory(state.RootDirWithSep, Path.Combine(assetsDir, "Audio"));
            var audioDirMeta = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(assetsDir, "Audio.meta"));
            if (!File.Exists(audioDirMeta))
            {
                WriteFolderMeta(state.RootDirWithSep, audioDirMeta, "Audio");
            }

            for (int i = 0; i < state.AudioClipsToExport.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var audio = state.AudioClipsToExport[i];
                if (audio.Exported) continue;

                var wavPath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(audioDir, audio.SafeName + ".wav"));
                var wavMeta = EnsureConfinedPath(state.RootDirWithSep, wavPath + ".meta");
                try
                {
                    byte[]? wavBytes = null;
                    try
                    {
                        var converter = new AudioClipConverter(audio.Clip);
                        if (converter.IsSupport)
                        {
                            wavBytes = converter.ConvertToWav();
                        }
                    }
                    catch
                    {
                    }

                    if (wavBytes == null || wavBytes.Length < 44)
                    {
                        wavBytes = BuildSilentPcmWav(
                            sampleRate: audio.Clip.m_Frequency > 0 ? audio.Clip.m_Frequency : 44100,
                            channels: audio.Clip.m_Channels > 0 ? Math.Clamp(audio.Clip.m_Channels, 1, 2) : 1,
                            durationSeconds: audio.Clip.m_Length > 0.01f && float.IsFinite(audio.Clip.m_Length)
                                ? Math.Clamp(audio.Clip.m_Length, 0.05f, 10f)
                                : 0.25f);
                    }

                    File.WriteAllBytes(wavPath, wavBytes);
                    WriteAudioImporterMetaFile(wavMeta, audio.Guid);
                    audio.Exported = true;
                }
                catch (OperationCanceledException)
                {
                    AssetExportHelper.TryDeletePartialExport(wavPath);
                    throw;
                }
                catch (Exception ex)
                {
                    AssetExportHelper.TryDeletePartialExport(wavPath);
                    state.RecordAssetFailure(
                        "AudioClip",
                        audio.Clip.m_Name ?? audio.SafeName,
                        audio.Clip.assetsFile?.fileName,
                        audio.Clip.m_PathID,
                        "AudioClipWriteError",
                        audio.SafeName + ".wav",
                        $"Failed to export AudioClip '{audio.SafeName}': {ex.Message}");
                }
            }
        }

        if (state.TimelinesToExport.Count > 0)
        {
            var timelinesDir = EnsureConfinedDirectory(state.RootDirWithSep, Path.Combine(assetsDir, "Timelines"));
            var timelinesDirMeta = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(assetsDir, "Timelines.meta"));
            if (!File.Exists(timelinesDirMeta))
            {
                WriteFolderMeta(state.RootDirWithSep, timelinesDirMeta, "Timelines");
            }

            for (int i = 0; i < state.TimelinesToExport.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var timeline = state.TimelinesToExport[i];
                if (timeline.Exported) continue;

                var playablePath = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(timelinesDir, timeline.SafeName + ".playable"));
                var playableMeta = EnsureConfinedPath(state.RootDirWithSep, playablePath + ".meta");
                try
                {
                    WriteTimelinePlayableAssetStreaming(playablePath, timeline, cancellationToken);
                    WriteNativeAssetMetaFile(playableMeta, timeline.Guid, TimelineAssetMainObjectFileId);
                    timeline.Exported = true;
                }
                catch (OperationCanceledException)
                {
                    AssetExportHelper.TryDeletePartialExport(playablePath);
                    throw;
                }
                catch (Exception ex)
                {
                    AssetExportHelper.TryDeletePartialExport(playablePath);
                    state.RecordAssetFailure(
                        "TimelineAsset",
                        timeline.SafeName,
                        timeline.SourceObject?.assetsFile?.fileName,
                        timeline.SourceObject?.m_PathID ?? 0,
                        "TimelineAssetWriteError",
                        timeline.SafeName + ".playable",
                        $"Failed to write TimelineAsset '{timeline.SafeName}': {ex.Message}");
                }
            }
        }
    }

    private static void WriteMinimalValidAnimationClipFile(string animPath, AnimationClip clip, string safeName)
    {
        float sampleRate = clip.m_SampleRate > 0f && float.IsFinite(clip.m_SampleRate) ? clip.m_SampleRate : 60f;
        using var fs = new FileStream(animPath, FileMode.Create, FileAccess.Write, FileShare.None, SmallFileStreamBufferSize);
        using var sw = new StreamWriter(fs, Utf8NoBom, SmallStreamWriterCharBufferSize) { NewLine = "\n" };

        sw.WriteLine("%YAML 1.1");
        sw.WriteLine("%TAG !u! tag:unity3d.com,2011:");
        sw.Write("--- !u!74 &");
        WriteInvariant(sw, AnimationClipMainObjectFileId);
        sw.WriteLine();
        sw.WriteLine("AnimationClip:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.Write("  m_Name: ");
        WriteYamlScalarString(sw, string.IsNullOrWhiteSpace(clip.m_Name) ? safeName : clip.m_Name);
        sw.WriteLine();
        sw.WriteLine("  serializedVersion: 7");
        sw.WriteLine("  m_Legacy: 0");
        sw.WriteLine("  m_Compressed: 0");
        sw.WriteLine("  m_UseHighQualityCurve: 1");
        sw.WriteLine("  m_RotationCurves: []");
        sw.WriteLine("  m_CompressedRotationCurves: []");
        sw.WriteLine("  m_EulerCurves: []");
        sw.WriteLine("  m_PositionCurves: []");
        sw.WriteLine("  m_ScaleCurves: []");
        sw.WriteLine("  m_FloatCurves: []");
        sw.WriteLine("  m_PPtrCurves: []");
        sw.Write("  m_SampleRate: ");
        WriteFloat(sw, sampleRate, 60f);
        sw.WriteLine();
        sw.WriteLine("  m_WrapMode: 0");
        sw.WriteLine("  m_Bounds:");
        sw.WriteLine("    m_Center: {x: 0, y: 0, z: 0}");
        sw.WriteLine("    m_Extent: {x: 0, y: 0, z: 0}");
        sw.WriteLine("  m_ClipBindingConstant:");
        sw.WriteLine("    genericBindings: []");
        sw.WriteLine("    pptrCurveMapping: []");
        sw.WriteLine("  m_AnimationClipSettings:");
        sw.WriteLine("    serializedVersion: 2");
        sw.WriteLine("    m_AdditiveReferencePoseClip: {fileID: 0}");
        sw.WriteLine("    m_AdditiveReferencePoseTime: 0");
        sw.WriteLine("    m_StartTime: 0");
        sw.WriteLine("    m_StopTime: 1");
        sw.WriteLine("    m_OrientationOffsetY: 0");
        sw.WriteLine("    m_Level: 0");
        sw.WriteLine("    m_CycleOffset: 0");
        sw.WriteLine("    m_HasAdditiveReferencePose: 0");
        sw.WriteLine("    m_LoopTime: 0");
        sw.WriteLine("    m_LoopBlend: 0");
        sw.WriteLine("    m_LoopBlendOrientation: 0");
        sw.WriteLine("    m_LoopBlendPositionY: 0");
        sw.WriteLine("    m_LoopBlendPositionXZ: 0");
        sw.WriteLine("    m_KeepOriginalOrientation: 0");
        sw.WriteLine("    m_KeepOriginalPositionY: 1");
        sw.WriteLine("    m_KeepOriginalPositionXZ: 0");
        sw.WriteLine("    m_HeightFromFeet: 0");
        sw.WriteLine("    m_Mirror: 0");
        sw.WriteLine("  m_EditorCurves: []");
        sw.WriteLine("  m_EulerEditorCurves: []");
        sw.WriteLine("  m_HasGenericRootTransform: 0");
        sw.WriteLine("  m_HasMotionFloatCurves: 0");
        sw.WriteLine("  m_Events: []");
    }

    private static byte[] BuildSilentPcmWav(int sampleRate, int channels, float durationSeconds)
    {
        int clampedRate = Math.Clamp(sampleRate, 8000, 48000);
        int clampedChannels = Math.Clamp(channels, 1, 2);
        int sampleFrames = Math.Max(64, (int)(clampedRate * durationSeconds));
        int dataBytes = sampleFrames * clampedChannels * 2;
        byte[] wav = new byte[44 + dataBytes];

        wav[0] = (byte)'R'; wav[1] = (byte)'I'; wav[2] = (byte)'F'; wav[3] = (byte)'F';
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), 36 + dataBytes);
        wav[8] = (byte)'W'; wav[9] = (byte)'A'; wav[10] = (byte)'V'; wav[11] = (byte)'E';
        wav[12] = (byte)'f'; wav[13] = (byte)'m'; wav[14] = (byte)'t'; wav[15] = (byte)' ';
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22, 2), (short)clampedChannels);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24, 4), clampedRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28, 4), clampedRate * clampedChannels * 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32, 2), (short)(clampedChannels * 2));
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34, 2), 16);
        wav[36] = (byte)'d'; wav[37] = (byte)'a'; wav[38] = (byte)'t'; wav[39] = (byte)'a';
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40, 4), dataBytes);
        return wav;
    }

    private static void WriteAudioImporterMetaFile(string metaPath, string guid)
    {
        using var fs = new FileStream(metaPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096);
        using var sw = new StreamWriter(fs, Utf8NoBom, 4096) { NewLine = "\n" };

        sw.WriteLine("fileFormatVersion: 2");
        sw.Write("guid: ");
        sw.WriteLine(guid);
        sw.WriteLine("AudioImporter:");
        sw.WriteLine("  externalObjects: {}");
        sw.WriteLine("  serializedVersion: 6");
        sw.WriteLine("  defaultSettings:");
        sw.WriteLine("    loadType: 0");
        sw.WriteLine("    sampleRateSetting: 0");
        sw.WriteLine("    sampleRateOverride: 44100");
        sw.WriteLine("    compressionFormat: 0");
        sw.WriteLine("    quality: 1");
        sw.WriteLine("    conversionMode: 0");
        sw.WriteLine("  platformSettingOverrides: {}");
        sw.WriteLine("  forceToMono: 0");
        sw.WriteLine("  normalize: 1");
        sw.WriteLine("  preloadAudioData: 1");
        sw.WriteLine("  loadInBackground: 0");
        sw.WriteLine("  ambisonic: 0");
        sw.WriteLine("  3D: 1");
        sw.WriteLine("  userData: ");
        sw.WriteLine("  assetBundleName: ");
        sw.WriteLine("  assetBundleVariant: ");
    }

    private static void WriteTimelinePlayableAssetStreaming(
        string playablePath,
        ExportedTimelineAsset timeline,
        CancellationToken cancellationToken)
    {
        using var fs = new FileStream(playablePath, FileMode.Create, FileAccess.Write, FileShare.None, FileStreamBufferSize);
        using var sw = new StreamWriter(fs, Utf8NoBom, SceneStreamWriterCharBufferSize) { NewLine = "\n" };

        sw.WriteLine("%YAML 1.1");
        sw.WriteLine("%TAG !u! tag:unity3d.com,2011:");

        // Main TimelineAsset object (fileID 11400000)
        sw.Write("--- !u!114 &");
        WriteInvariant(sw, TimelineAssetMainObjectFileId);
        sw.WriteLine();
        sw.WriteLine("MonoBehaviour:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.WriteLine("  m_GameObject: {fileID: 0}");
        sw.WriteLine("  m_Enabled: 1");
        sw.WriteLine("  m_EditorHideFlags: 0");
        sw.Write("  m_Script: {fileID: 11500000, guid: ");
        sw.Write(TimelineAssetScriptGuid);
        sw.WriteLine(", type: 3}");
        sw.Write("  m_Name: ");
        WriteYamlScalarString(sw, timeline.SafeName);
        sw.WriteLine();
        sw.WriteLine("  m_EditorClassIdentifier: ");
        sw.WriteLine("  m_Version: 0");
        if (timeline.Tracks.Count == 0)
        {
            sw.WriteLine("  m_Tracks: []");
        }
        else
        {
            sw.WriteLine("  m_Tracks:");
            for (int t = 0; t < timeline.Tracks.Count; t++)
            {
                sw.Write("  - {fileID: ");
                WriteInvariant(sw, timeline.Tracks[t].FileId);
                sw.WriteLine("}");
            }
        }
        sw.Write("  m_FixedDuration: ");
        WriteDouble(sw, timeline.FixedDuration);
        sw.WriteLine();
        sw.WriteLine("  m_EditorSettings:");
        sw.Write("    m_Framerate: ");
        WriteDouble(sw, timeline.Framerate);
        sw.WriteLine();
        sw.WriteLine("    m_ScenePreview: 1");
        sw.Write("  m_DurationMode: ");
        WriteInvariant(sw, timeline.DurationMode);
        sw.WriteLine();
        sw.WriteLine("  m_MarkerTrack: {fileID: 0}");

        // Emit each track and its clip PlayableAssets as deterministic sub-assets inside the .playable file
        for (int t = 0; t < timeline.Tracks.Count; t++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var track = timeline.Tracks[t];
            WriteTimelineTrackYaml(sw, track);

            for (int c = 0; c < track.Clips.Count; c++)
            {
                WriteTimelineClipPlayableAssetYaml(sw, track.Kind, track.Clips[c]);
            }
        }
    }

    private static void WriteTimelineTrackYaml(StreamWriter sw, ExportedTimelineTrackRecord track)
    {
        string scriptGuid = track.Kind switch
        {
            UnityTimelineTrackKind.Animation => TimelineAnimationTrackScriptGuid,
            UnityTimelineTrackKind.Activation => TimelineActivationTrackScriptGuid,
            UnityTimelineTrackKind.Audio => TimelineAudioTrackScriptGuid,
            UnityTimelineTrackKind.Group => TimelineGroupTrackScriptGuid,
            _ => TimelineMarkerTrackScriptGuid
        };

        sw.Write("--- !u!114 &");
        WriteInvariant(sw, track.FileId);
        sw.WriteLine();
        sw.WriteLine("MonoBehaviour:");
        sw.WriteLine("  m_ObjectHideFlags: 1");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.WriteLine("  m_GameObject: {fileID: 0}");
        sw.WriteLine("  m_Enabled: 1");
        sw.WriteLine("  m_EditorHideFlags: 0");
        sw.Write("  m_Script: {fileID: 11500000, guid: ");
        sw.Write(scriptGuid);
        sw.WriteLine(", type: 3}");
        sw.Write("  m_Name: ");
        WriteYamlScalarString(sw, track.Name);
        sw.WriteLine();
        sw.WriteLine("  m_EditorClassIdentifier: ");
        sw.WriteLine("  m_Version: 3");
        sw.WriteLine("  m_AnimClip: {fileID: 0}");
        sw.Write("  m_Locked: ");
        sw.WriteLine(track.Locked ? "1" : "0");
        sw.Write("  m_Muted: ");
        sw.WriteLine(track.Muted ? "1" : "0");
        sw.WriteLine("  m_CustomPlayableFullTypename: ");
        sw.WriteLine("  m_Curves: {fileID: 0}");
        sw.Write("  m_Parent: {fileID: ");
        WriteInvariant(sw, TimelineAssetMainObjectFileId);
        sw.WriteLine("}");
        sw.WriteLine("  m_Children: []");

        if (track.Clips.Count == 0)
        {
            sw.WriteLine("  m_Clips: []");
        }
        else
        {
            sw.WriteLine("  m_Clips:");
            for (int c = 0; c < track.Clips.Count; c++)
            {
                var clip = track.Clips[c];
                sw.WriteLine("  - m_Version: 1");
                sw.Write("    m_Start: "); WriteDouble(sw, clip.Start); sw.WriteLine();
                sw.Write("    m_ClipIn: "); WriteDouble(sw, clip.ClipIn); sw.WriteLine();
                sw.Write("    m_Asset: {fileID: "); WriteInvariant(sw, clip.PlayableAssetFileId); sw.WriteLine("}");
                sw.Write("    m_Duration: "); WriteDouble(sw, clip.Duration); sw.WriteLine();
                sw.Write("    m_TimeScale: "); WriteDouble(sw, clip.TimeScale); sw.WriteLine();
                sw.Write("    m_ParentTrack: {fileID: "); WriteInvariant(sw, track.FileId); sw.WriteLine("}");
                sw.Write("    m_EaseInDuration: "); WriteDouble(sw, clip.EaseInDuration); sw.WriteLine();
                sw.Write("    m_EaseOutDuration: "); WriteDouble(sw, clip.EaseOutDuration); sw.WriteLine();
                sw.Write("    m_BlendInDuration: "); WriteDouble(sw, clip.BlendInDuration); sw.WriteLine();
                sw.Write("    m_BlendOutDuration: "); WriteDouble(sw, clip.BlendOutDuration); sw.WriteLine();
                WriteTimelineLinearMixCurve(sw, "    m_MixInCurve:", 0f, 1f);
                WriteTimelineLinearMixCurve(sw, "    m_MixOutCurve:", 1f, 0f);
                sw.WriteLine("    m_BlendInCurveMode: 0");
                sw.WriteLine("    m_BlendOutCurveMode: 0");
                sw.WriteLine("    m_ExposedParameterNames: []");
                sw.WriteLine("    m_AnimationCurves: {fileID: 0}");
                sw.WriteLine("    m_Recordable: 0");
                sw.WriteLine("    m_PostExtrapolationMode: 0");
                sw.WriteLine("    m_PreExtrapolationMode: 0");
                sw.WriteLine("    m_PostExtrapolationTime: 0");
                sw.WriteLine("    m_PreExtrapolationTime: 0");
                sw.Write("    m_DisplayName: ");
                WriteYamlScalarString(sw, clip.DisplayName);
                sw.WriteLine();
            }
        }

        sw.WriteLine("  m_Markers:");
        sw.WriteLine("    m_Objects: []");

        switch (track.Kind)
        {
            case UnityTimelineTrackKind.Animation:
                sw.WriteLine("  m_InfiniteClipPreExtrapolation: 0");
                sw.WriteLine("  m_InfiniteClipPostExtrapolation: 0");
                sw.WriteLine("  m_InfiniteClipOffsetPosition: {x: 0, y: 0, z: 0}");
                sw.WriteLine("  m_InfiniteClipOffsetEulerAngles: {x: 0, y: 0, z: 0}");
                sw.WriteLine("  m_InfiniteClipTimeOffset: 0");
                sw.WriteLine("  m_InfiniteClipRemoveOffset: 0");
                sw.WriteLine("  m_InfiniteClipApplyFootIK: 1");
                sw.WriteLine("  mInfiniteClipLoop: 0");
                sw.WriteLine("  m_MatchTargetFields: 63");
                sw.WriteLine("  m_Position: {x: 0, y: 0, z: 0}");
                sw.WriteLine("  m_EulerAngles: {x: 0, y: 0, z: 0}");
                sw.WriteLine("  m_AvatarMask: {fileID: 0}");
                sw.WriteLine("  m_ApplyAvatarMask: 1");
                sw.WriteLine("  m_TrackOffset: 0");
                sw.WriteLine("  m_InfiniteClip: {fileID: 0}");
                sw.WriteLine("  m_OpenClipOffsetRotation: {x: 0, y: 0, z: 0, w: 1}");
                sw.WriteLine("  m_Rotation: {x: 0, y: 0, z: 0, w: 1}");
                sw.WriteLine("  m_ApplyOffsets: 0");
                break;

            case UnityTimelineTrackKind.Activation:
                sw.Write("  m_PostPlaybackState: ");
                WriteInvariant(sw, Math.Clamp(track.PostPlaybackState, 0, 3));
                sw.WriteLine();
                break;

            case UnityTimelineTrackKind.Audio:
                sw.WriteLine("  m_TrackProperties:");
                sw.Write("    volume: "); WriteFloat(sw, track.Volume, 1f); sw.WriteLine();
                sw.Write("    stereoPan: "); WriteFloat(sw, track.StereoPan); sw.WriteLine();
                sw.Write("    spatialBlend: "); WriteFloat(sw, track.SpatialBlend); sw.WriteLine();
                break;
        }
    }

    private static void WriteTimelineClipPlayableAssetYaml(
        StreamWriter sw,
        UnityTimelineTrackKind trackKind,
        ExportedTimelineClipRecord clip)
    {
        sw.Write("--- !u!114 &");
        WriteInvariant(sw, clip.PlayableAssetFileId);
        sw.WriteLine();
        sw.WriteLine("MonoBehaviour:");
        sw.WriteLine("  m_ObjectHideFlags: 1");
        sw.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
        sw.WriteLine("  m_PrefabInstance: {fileID: 0}");
        sw.WriteLine("  m_PrefabAsset: {fileID: 0}");
        sw.WriteLine("  m_GameObject: {fileID: 0}");
        sw.WriteLine("  m_Enabled: 1");
        sw.WriteLine("  m_EditorHideFlags: 0");

        switch (trackKind)
        {
            case UnityTimelineTrackKind.Animation:
                sw.Write("  m_Script: {fileID: 11500000, guid: ");
                sw.Write(TimelineAnimationPlayableAssetScriptGuid);
                sw.WriteLine(", type: 3}");
                sw.WriteLine("  m_Name: AnimationPlayableAsset");
                sw.WriteLine("  m_EditorClassIdentifier: ");
                sw.Write("  m_Clip: ");
                if (clip.AnimationClip != null && clip.AnimationClip.Exported)
                {
                    sw.Write("{fileID: ");
                    WriteInvariant(sw, AnimationClipMainObjectFileId);
                    sw.Write(", guid: ");
                    sw.Write(clip.AnimationClip.Guid);
                    sw.WriteLine(", type: 2}");
                }
                else
                {
                    sw.WriteLine("{fileID: 0}");
                }
                sw.Write("  m_Position: {x: ");
                WriteFloat(sw, clip.PositionOffset.X);
                sw.Write(", y: ");
                WriteFloat(sw, clip.PositionOffset.Y);
                sw.Write(", z: ");
                WriteFloat(sw, clip.PositionOffset.Z);
                sw.WriteLine("}");
                sw.Write("  m_EulerAngles: {x: ");
                WriteFloat(sw, clip.EulerAnglesOffset.X);
                sw.Write(", y: ");
                WriteFloat(sw, clip.EulerAnglesOffset.Y);
                sw.Write(", z: ");
                WriteFloat(sw, clip.EulerAnglesOffset.Z);
                sw.WriteLine("}");
                sw.WriteLine("  m_UseTrackMatchFields: 1");
                sw.WriteLine("  m_MatchTargetFields: 63");
                sw.Write("  m_RemoveStartOffset: ");
                sw.WriteLine(clip.RemoveStartOffset ? "1" : "0");
                sw.Write("  m_ApplyFootIK: ");
                sw.WriteLine(clip.ApplyFootIk ? "1" : "0");
                sw.Write("  m_Loop: ");
                sw.WriteLine(clip.Loop ? "1" : "0");
                sw.WriteLine("  m_Version: 1");
                sw.WriteLine("  m_Rotation: {x: 0, y: 0, z: 0, w: 1}");
                break;

            case UnityTimelineTrackKind.Activation:
                sw.Write("  m_Script: {fileID: 11500000, guid: ");
                sw.Write(TimelineActivationPlayableAssetScriptGuid);
                sw.WriteLine(", type: 3}");
                sw.WriteLine("  m_Name: ActivationPlayableAsset");
                sw.WriteLine("  m_EditorClassIdentifier: ");
                break;

            case UnityTimelineTrackKind.Audio:
                sw.Write("  m_Script: {fileID: 11500000, guid: ");
                sw.Write(TimelineAudioPlayableAssetScriptGuid);
                sw.WriteLine(", type: 3}");
                sw.WriteLine("  m_Name: AudioPlayableAsset");
                sw.WriteLine("  m_EditorClassIdentifier: ");
                sw.Write("  m_Clip: ");
                if (clip.AudioClip != null && clip.AudioClip.Exported)
                {
                    sw.Write("{fileID: ");
                    WriteInvariant(sw, AudioClipMainObjectFileId);
                    sw.Write(", guid: ");
                    sw.Write(clip.AudioClip.Guid);
                    sw.WriteLine(", type: 3}");
                }
                else
                {
                    sw.WriteLine("{fileID: 0}");
                }
                sw.Write("  m_Loop: ");
                sw.WriteLine(clip.Loop ? "1" : "0");
                sw.Write("  m_bufferingTime: ");
                WriteFloat(sw, clip.BufferingTime, 0.1f);
                sw.WriteLine();
                sw.WriteLine("  m_ClipProperties:");
                sw.Write("    volume: ");
                WriteFloat(sw, clip.Volume, 1f);
                sw.WriteLine();
                break;

            default:
                sw.Write("  m_Script: {fileID: 11500000, guid: ");
                sw.Write(TimelineActivationPlayableAssetScriptGuid);
                sw.WriteLine(", type: 3}");
                sw.Write("  m_Name: ");
                WriteYamlScalarString(sw, clip.DisplayName);
                sw.WriteLine();
                sw.WriteLine("  m_EditorClassIdentifier: ");
                break;
        }
    }

    private static void WriteTimelineLinearMixCurve(StreamWriter sw, string keyLine, float startValue, float endValue)
    {
        sw.WriteLine(keyLine);
        sw.WriteLine("      serializedVersion: 2");
        sw.WriteLine("      m_Curve:");
        sw.WriteLine("      - serializedVersion: 3");
        sw.WriteLine("        time: 0");
        sw.Write("        value: "); WriteFloat(sw, startValue); sw.WriteLine();
        sw.WriteLine("        inSlope: 0");
        sw.WriteLine("        outSlope: 0");
        sw.WriteLine("        tangentMode: 0");
        sw.WriteLine("        weightedMode: 0");
        sw.WriteLine("        inWeight: 0");
        sw.WriteLine("        outWeight: 0");
        sw.WriteLine("      - serializedVersion: 3");
        sw.WriteLine("        time: 1");
        sw.Write("        value: "); WriteFloat(sw, endValue); sw.WriteLine();
        sw.WriteLine("        inSlope: 0");
        sw.WriteLine("        outSlope: 0");
        sw.WriteLine("        tangentMode: 0");
        sw.WriteLine("        weightedMode: 0");
        sw.WriteLine("        inWeight: 0");
        sw.WriteLine("        outWeight: 0");
        sw.WriteLine("      m_PreInfinity: 2");
        sw.WriteLine("      m_PostInfinity: 2");
        sw.WriteLine("      m_RotationOrder: 4");
    }

    private static void WritePlayableDirectorYaml(StreamWriter sw, ExportedComponentRecord comp, ExportState state)
    {
        var data = comp.PlayableDirectorData;
        var timeline = data?.Timeline;

        sw.Write("--- !u!320 &");
        WriteInvariant(sw, comp.FileId);
        sw.WriteLine();
        sw.WriteLine("PlayableDirector:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        WritePrefabHeaderFields(sw, comp.OwnerNode, comp.SourceObject);
        sw.Write("  m_GameObject: {fileID: ");
        WriteInvariant(sw, comp.OwnerGameObjectFileId);
        sw.WriteLine("}");
        sw.Write("  m_Enabled: ");
        sw.WriteLine(data == null || data.Enabled ? "1" : "0");
        sw.WriteLine("  serializedVersion: 3");
        sw.Write("  m_PlayableAsset: ");
        if (timeline != null && timeline.Exported)
        {
            sw.Write("{fileID: ");
            WriteInvariant(sw, TimelineAssetMainObjectFileId);
            sw.Write(", guid: ");
            sw.Write(timeline.Guid);
            sw.WriteLine(", type: 2}");
        }
        else
        {
            sw.WriteLine("{fileID: 0}");
        }
        sw.Write("  m_InitialState: ");
        WriteInvariant(sw, data?.InitialState ?? 1);
        sw.WriteLine();
        sw.Write("  m_WrapMode: ");
        WriteInvariant(sw, data?.WrapMode ?? 0);
        sw.WriteLine();
        sw.Write("  m_DirectorUpdateMode: ");
        WriteInvariant(sw, data?.DirectorUpdateMode ?? 1);
        sw.WriteLine();
        sw.Write("  m_InitialTime: ");
        WriteDouble(sw, data?.InitialTime ?? 0.0);
        sw.WriteLine();

        if (data == null || timeline == null || !timeline.Exported || data.SceneBindings.Count == 0)
        {
            sw.WriteLine("  m_SceneBindings: []");
        }
        else
        {
            sw.WriteLine("  m_SceneBindings:");
            int boundCount = 0;
            for (int i = 0; i < data.SceneBindings.Count; i++)
            {
                var binding = data.SceneBindings[i];
                long resolvedTargetFileId = 0;
                if (binding.TargetObject != null)
                {
                    state.LocalFileIdByObject.TryGetValue(binding.TargetObject, out resolvedTargetFileId);
                }
                if (resolvedTargetFileId == 0 && binding.TargetPPtrPathId != 0)
                {
                    TryLookupLocalFileId(binding.SourceOwnerFile, binding.TargetPPtrFileId, binding.TargetPPtrPathId, state, out resolvedTargetFileId);
                }

                if (resolvedTargetFileId > 0)
                {
                    boundCount++;
                }

                sw.Write("  - key: {fileID: ");
                WriteInvariant(sw, binding.TrackFileId);
                sw.Write(", guid: ");
                sw.Write(timeline.Guid);
                sw.WriteLine(", type: 2}");
                sw.Write("    value: {fileID: ");
                WriteInvariant(sw, resolvedTargetFileId);
                sw.WriteLine("}");
            }
            timeline.BoundSceneTrackCount = Math.Max(timeline.BoundSceneTrackCount, boundCount);
        }

        sw.WriteLine("  m_ExposedReferences:");
        sw.WriteLine("    m_References: []");
    }

    private static void WriteAnimatorComponentYaml(StreamWriter sw, ExportedComponentRecord comp)
    {
        sw.Write("--- !u!95 &");
        WriteInvariant(sw, comp.FileId);
        sw.WriteLine();
        sw.WriteLine("Animator:");
        sw.WriteLine("  serializedVersion: 5");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        WritePrefabHeaderFields(sw, comp.OwnerNode, comp.SourceObject);
        sw.Write("  m_GameObject: {fileID: ");
        WriteInvariant(sw, comp.OwnerGameObjectFileId);
        sw.WriteLine("}");
        sw.WriteLine("  m_Enabled: 1");
        sw.WriteLine("  m_Avatar: {fileID: 0}");
        sw.WriteLine("  m_Controller: {fileID: 0}");
        sw.WriteLine("  m_CullingMode: 0");
        sw.WriteLine("  m_UpdateMode: 0");
        sw.WriteLine("  m_ApplyRootMotion: 0");
        sw.WriteLine("  m_LinearVelocityBlending: 0");
        sw.WriteLine("  m_StabilizeFeet: 0");
        sw.WriteLine("  m_HasTransformHierarchy: 1");
        sw.WriteLine("  m_AllowConstantClipSamplingOptimization: 1");
        sw.WriteLine("  m_KeepAnimatorStateOnDisable: 0");
        sw.WriteLine("  m_WriteDefaultValuesOnDisable: 0");
    }

    private static void WriteAudioSourceComponentYaml(StreamWriter sw, ExportedComponentRecord comp, ExportState state)
    {
        var obj = comp.SourceObject;
        var fields = obj != null ? ReadNativeObjectFields(obj, state, recordDiagnostics: false, ownerGameObjectName: comp.OwnerGameObjectName) : null;
        bool enabled = fields == null || ReadBoolField(fields, "m_Enabled", true);
        bool playOnAwake = fields != null && ReadBoolField(fields, "m_PlayOnAwake", false);
        bool loop = fields != null && ReadBoolField(fields, "Loop", false);
        float volume = fields != null ? ReadFloatField(fields, "m_Volume", 1f) : 1f;
        float pitch = fields != null ? ReadFloatField(fields, "m_Pitch", 1f) : 1f;

        sw.Write("--- !u!82 &");
        WriteInvariant(sw, comp.FileId);
        sw.WriteLine();
        sw.WriteLine("AudioSource:");
        sw.WriteLine("  m_ObjectHideFlags: 0");
        WritePrefabHeaderFields(sw, comp.OwnerNode, comp.SourceObject);
        sw.Write("  m_GameObject: {fileID: ");
        WriteInvariant(sw, comp.OwnerGameObjectFileId);
        sw.WriteLine("}");
        sw.Write("  m_Enabled: ");
        sw.WriteLine(enabled ? "1" : "0");
        sw.WriteLine("  serializedVersion: 4");
        sw.WriteLine("  OutputAudioMixerGroup: {fileID: 0}");
        sw.WriteLine("  m_audioClip: {fileID: 0}");
        sw.Write("  m_PlayOnAwake: ");
        sw.WriteLine(playOnAwake ? "1" : "0");
        sw.Write("  m_Volume: ");
        WriteFloat(sw, volume, 1f);
        sw.WriteLine();
        sw.Write("  m_Pitch: ");
        WriteFloat(sw, pitch, 1f);
        sw.WriteLine();
        sw.Write("  Loop: ");
        sw.WriteLine(loop ? "1" : "0");
        sw.WriteLine("  Mute: 0");
        sw.WriteLine("  Spatialize: 0");
        sw.WriteLine("  SpatializePostEffects: 0");
        sw.WriteLine("  Priority: 128");
        sw.WriteLine("  DopplerLevel: 1");
        sw.WriteLine("  MinDistance: 1");
        sw.WriteLine("  MaxDistance: 500");
        sw.WriteLine("  Pan2D: 0");
        sw.WriteLine("  rolloffMode: 0");
        sw.WriteLine("  BypassEffects: 0");
        sw.WriteLine("  BypassListenerEffects: 0");
        sw.WriteLine("  BypassReverbZones: 0");
    }

    private static List<UnityProjectTimelineExportEntry> BuildTimelineExportManifestEntries(ExportState state)
    {
        var list = new List<UnityProjectTimelineExportEntry>(state.TimelinesToExport.Count);
        for (int i = 0; i < state.TimelinesToExport.Count; i++)
        {
            var tl = state.TimelinesToExport[i];
            var animGuids = new SortedSet<string>(StringComparer.Ordinal);
            var audioGuids = new SortedSet<string>(StringComparer.Ordinal);
            int animTracks = 0, actTracks = 0, audioTracks = 0, clipCount = 0;

            for (int t = 0; t < tl.Tracks.Count; t++)
            {
                var tr = tl.Tracks[t];
                switch (tr.Kind)
                {
                    case UnityTimelineTrackKind.Animation: animTracks++; break;
                    case UnityTimelineTrackKind.Activation: actTracks++; break;
                    case UnityTimelineTrackKind.Audio: audioTracks++; break;
                }
                clipCount += tr.Clips.Count;
                for (int c = 0; c < tr.Clips.Count; c++)
                {
                    var clip = tr.Clips[c];
                    if (clip.AnimationClip != null && clip.AnimationClip.Exported) animGuids.Add(clip.AnimationClip.Guid);
                    if (clip.AudioClip != null && clip.AudioClip.Exported) audioGuids.Add(clip.AudioClip.Guid);
                }
            }

            list.Add(new UnityProjectTimelineExportEntry
            {
                TimelineName = tl.SafeName,
                AssetPath = tl.RelativeAssetPath,
                Guid = tl.Guid,
                SourceFile = tl.SourceObject?.assetsFile?.fileName ?? string.Empty,
                PathId = tl.SourceObject?.m_PathID ?? 0,
                TrackCount = tl.Tracks.Count,
                AnimationTrackCount = animTracks,
                ActivationTrackCount = actTracks,
                AudioTrackCount = audioTracks,
                ClipCount = clipCount,
                BoundSceneTracks = tl.BoundSceneTrackCount,
                Framerate = tl.Framerate,
                AnimationClipGuids = animGuids.ToList(),
                AudioClipGuids = audioGuids.ToList()
            });
        }
        return list;
    }

    private static List<string> BuildPrefabLineageNotes(ExportState state)
    {
        var notes = new List<string>();
        if (!state.Options.ExportPrefabInstances)
        {
            return notes;
        }

        if (state.PrefabInstanceCount == 0 && state.PrefabVariantCount == 0)
        {
            notes.Add("Source serialized data contained no PrefabInstance (ClassID 1001) lineage; compiled player builds discard editor prefab links, so objects were reconstructed as standalone hierarchy nodes.");
        }
        else
        {
            int modCount = 0;
            for (int i = 0; i < state.PrefabInstances.Count; i++)
            {
                modCount += state.PrefabInstances[i].Modifications.Count;
            }
            notes.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"Reconstructed {state.PrefabInstanceCount} PrefabInstance record(s) and {state.PrefabVariantCount} Prefab Variant(s) with {modCount} property override(s)."));
        }

        return notes;
    }

    private static double ReadDoubleField(IDictionary dict, string key, double defaultValue)
    {
        if (!dict.Contains(key) || dict[key] == null)
        {
            return defaultValue;
        }
        try
        {
            double value = Convert.ToDouble(dict[key], CultureInfo.InvariantCulture);
            return double.IsFinite(value) ? value : defaultValue;
        }
        catch
        {
            return defaultValue;
        }
    }

    private static float ReadNestedFloatField(IDictionary? dict, string parentKey, string childKey, float defaultValue)
    {
        if (dict == null || !dict.Contains(parentKey) || dict[parentKey] is not IDictionary sub)
        {
            return defaultValue;
        }
        return ReadFloatField(sub, childKey, defaultValue);
    }

    private static Vector3 ReadVector3Field(IDictionary dict, string key, Vector3 defaultValue)
    {
        if (!dict.Contains(key) || dict[key] == null)
        {
            return defaultValue;
        }
        if (dict[key] is Vector3 v)
        {
            return v;
        }
        if (dict[key] is IDictionary vd)
        {
            return new Vector3(
                ReadFloatField(vd, "x", defaultValue.X),
                ReadFloatField(vd, "y", defaultValue.Y),
                ReadFloatField(vd, "z", defaultValue.Z));
        }
        return defaultValue;
    }
}
