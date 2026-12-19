using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

namespace AssetStudio;

public sealed partial class UnityProjectExporterService
{
    private sealed record AnimatorLinks(RegisteredAnimatorAsset? Avatar, RegisteredAnimatorAsset? Controller);

    private sealed record RegisteredAnimatorAsset(NamedObject Source, string Guid, string FileName, long FileId)
    {
        public string? Yaml { get; set; }
        public string Reference => ExternalAnimationReference(FileId, Guid);
        public HashSet<string> Dependencies { get; } = new(StringComparer.Ordinal);
    }

    private static string ExternalAnimationReference(long id, string guid)
        => $"{{fileID: {id}, guid: {guid}, type: 2}}";

    private static T? ResolveAnimationReference<T>(Object owner, PPtr<T>? pointer, ExportState state) where T : Object
    {
        if (pointer == null || pointer.m_PathID == 0) return null;
        T? value;
        if (pointer.m_FileID < 0) throw new InvalidDataException($"Invalid {typeof(T).Name} file ID {pointer.m_FileID}.");
        if (state.Options.ObjectResolver is { } resolver)
            value = resolver(owner.assetsFile, pointer.m_FileID, pointer.m_PathID) as T;
        else
            pointer.TryGet(out value);
        return value ?? throw new InvalidDataException(
            $"Missing {typeof(T).Name} {pointer.m_FileID}:{pointer.m_PathID} referenced by {owner.assetsFile?.fileName}#{owner.m_PathID}.");
    }

    private static void RegisterAnimator(SceneNodeRecord node, Animator animator, ExportState state)
    {
        if (state.LocalFileIdByObject.ContainsKey(animator)) return;
        var avatar = ResolveAnimationReference(animator, animator.m_Avatar, state);
        var controller = ResolveAnimationReference(animator, animator.m_Controller, state);
        var links = new AnimatorLinks(
            avatar == null ? null : RegisterAnimatorAsset(avatar, state),
            controller == null ? null : RegisterAnimatorAsset(controller, state));
        var id = state.AllocateFileId();
        state.RegisterLocalObject(animator, id);
        node.Components.Add(new ExportedComponentRecord
        {
            Kind = ExportedComponentKind.Animator,
            FileId = id,
            OwnerGameObjectFileId = node.GameObjectFileId,
            OwnerGameObjectName = node.GameObject.m_Name,
            OwnerNode = node,
            SourceObject = animator,
            AnimatorLinks = links
        });
    }

    private static RegisteredAnimatorAsset RegisterAnimatorAsset(NamedObject source, ExportState state)
    {
        if (state.AnimatorAssets.TryGetValue(source, out var previous))
        {
            if (previous.Yaml == null && source is RuntimeAnimatorController)
                throw new InvalidDataException($"Cyclic AnimatorOverrideController '{source.m_Name}'.");
            return previous;
        }

        var (kind, ext, id) = source switch
        {
            Avatar => ("avatar", ".asset", 9000000L),
            AnimatorController => ("animator-controller", ".controller", 9100000L),
            AnimatorOverrideController => ("animator-override-controller", ".overrideController", 22100000L),
            _ => throw new InvalidDataException($"Invalid animator dependency {source.GetType().Name}.")
        };
        var safeName = state.AllocateUniqueAssetName(state.AnimatorFileNames, source.m_Name, source.GetType().Name, source.m_PathID);
        var guid = ComputeUnityAssetGuid(kind, source.assetsFile?.fileName, source.m_PathID, safeName);
        var asset = new RegisteredAnimatorAsset(source, guid, safeName + ext, id);
        state.AnimatorAssets.Add(source, asset);

        string? Clip(PPtr<AnimationClip>? pointer)
        {
            var clip = ResolveAnimationReference(source, pointer, state);
            if (clip == null) return null;
            var registered = RegisterAnimationClipAsset(clip, state);
            asset.Dependencies.Add(registered.Guid);
            return ExternalAnimationReference(AnimationClipMainObjectFileId, registered.Guid);
        }

        switch (source)
        {
            case Avatar avatar:
                AssetExportHelper.CollectBonePathHash(avatar, state.AnimatorBones);
                break;
            case AnimatorController controller:
                var clips = (controller.m_AnimationClips ?? []).Select(Clip).ToArray();
                asset.Yaml = new AnimatorControllerYaml(controller, clips).Write();
                break;
            case AnimatorOverrideController overrides:
                var parent = ResolveAnimationReference(overrides, overrides.m_Controller, state);
                var parentAsset = parent == null ? null : RegisterAnimatorAsset(parent, state);
                if (parentAsset != null)
                {
                    asset.Dependencies.Add(parentAsset.Guid);
                    asset.Dependencies.UnionWith(parentAsset.Dependencies);
                }
                else if (overrides.m_Clips is { Length: > 0 })
                    throw new InvalidDataException($"Override '{overrides.m_Name}' has clips but no base controller.");
                var pairs = new List<(string, string)>();
                foreach (var pair in overrides.m_Clips ?? [])
                {
                    var original = Clip(pair.m_OriginalClip)
                        ?? throw new InvalidDataException($"Override '{overrides.m_Name}' has no original clip.");
                    pairs.Add((original, Clip(pair.m_OverrideClip) ?? "{fileID: 0}"));
                }
                asset.Yaml = AnimatorControllerYaml.WriteOverride(overrides, parentAsset?.Reference ?? "{fileID: 0}", pairs);
                break;
        }
        return asset;
    }

    private static void WriteAnimatorClip(ExportState state, ExportedAnimationClipAsset clip, string path)
    {
        if (clip.Clip.m_MuscleClip?.m_Clip != null && clip.Clip.assetsFile is { } file &&
            state.AnimatorBindingSources.Add(file))
        {
            foreach (var source in SnapshotAssetsFiles(file.assetsManager).Prepend(file))
            {
                if (!ReferenceEquals(file, source) && !state.AnimatorBindingSources.Add(source)) continue;
                foreach (var obj in source.SnapshotObjects())
                {
                    AssetExportHelper.CollectBonePathHash(obj, state.AnimatorBones);
                    AssetExportHelper.CollectMorphChannelNames(obj, state.AnimatorMorphs);
                }
            }
        }
        AssetExportHelper.ExportAnimationClipToFile(clip.Clip, path, state.AnimatorBones, state.AnimatorMorphs);
    }

    private static void ExportRegisteredAnimatorAssets(ExportState state, string assetsDir, CancellationToken token)
    {
        if (state.AnimatorAssets.Count == 0) return;
        var dir = EnsureConfinedDirectory(state.RootDirWithSep, Path.Combine(assetsDir, "Animations"));
        if (!File.Exists(dir + ".meta")) WriteFolderMeta(state.RootDirWithSep, dir + ".meta", "Animations");
        foreach (var asset in state.AnimatorAssets.Values)
        {
            token.ThrowIfCancellationRequested();
            var path = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(dir, asset.FileName));
            if (asset.Source is Avatar avatar)
            {
                if (!AssetExportHelper.ExportAvatar(avatar, path))
                    throw new IOException($"Cannot write Avatar to '{path}'.");
            }
            else File.WriteAllText(path, asset.Yaml!, Utf8NoBom);
            WriteNativeAssetMetaFile(path + ".meta", asset.Guid, asset.FileId);
        }
    }

    // The batch exporter stages the main file under a temporary name. Companions must use
    // the final name and be included in its resume manifest, never the temporary name.
    internal static (string Yaml, Action<string, Action<string>> WriteCompanions) PrepareStandaloneAnimator(
        RuntimeAnimatorController controller)
    {
        var state = new ExportState(string.Empty, new UnityProjectExportOptions { OutputDirectory = string.Empty });
        var main = RegisterAnimatorAsset(controller, state);
        return (main.Yaml!, WriteCompanions);

        void WriteCompanions(string mainPath, Action<string> record)
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(mainPath))!;
            var created = new List<string>();
            var outputs = new List<string>();
            try
            {
                if (state.AnimationClipsToExport.Count > 0 || state.AnimatorAssets.Count > 1)
                {
                    var folder = Path.Combine(directory, "Animations");
                    Directory.CreateDirectory(folder);
                    foreach (var clip in state.AnimationClipsToExport)
                    {
                        var path = Path.Combine(folder, clip.SafeName + "_" + clip.Guid + ".anim");
                        WriteUnique(path, temp => WriteAnimatorClip(state, clip, temp));
                        WriteUnique(path + ".meta", temp => WriteNativeAssetMetaFile(temp, clip.Guid, AnimationClipMainObjectFileId));
                    }
                    foreach (var asset in state.AnimatorAssets.Values)
                    {
                        if (ReferenceEquals(asset, main)) continue;
                        var name = Path.GetFileNameWithoutExtension(asset.FileName) + "_" + asset.Guid + Path.GetExtension(asset.FileName);
                        var path = Path.Combine(folder, name);
                        WriteUnique(path, temp => File.WriteAllText(temp, asset.Yaml!, Utf8NoBom));
                        WriteUnique(path + ".meta", temp => WriteNativeAssetMetaFile(temp, asset.Guid, asset.FileId));
                    }
                }
                WriteUnique(mainPath + ".meta", temp => WriteNativeAssetMetaFile(temp, main.Guid, main.FileId));
                foreach (var output in outputs) record(output);
            }
            catch
            {
                foreach (var path in created) AssetExportHelper.TryDeletePartialExport(path);
                throw;
            }

            void WriteUnique(string path, Action<string> emit)
            {
                var temp = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
                try
                {
                    emit(temp);
                    if (File.Exists(path))
                    {
                        using var existing = File.OpenRead(path);
                        using var incoming = File.OpenRead(temp);
                        if (!SHA256.HashData(existing).AsSpan().SequenceEqual(SHA256.HashData(incoming)))
                            throw new IOException($"Conflicting Animator dependency '{path}'.");
                    }
                    else
                    {
                        File.Move(temp, path);
                        created.Add(path);
                    }
                    outputs.Add(path);
                }
                finally { AssetExportHelper.TryDeletePartialExport(temp); }
            }
        }
    }

    internal static bool ExportStandaloneAnimator(RuntimeAnimatorController controller, string path)
    {
        if (File.Exists(path)) return false;
        var (yaml, writeCompanions) = PrepareStandaloneAnimator(controller);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (var writer = new StreamWriter(file, Utf8NoBom, leaveOpen: true)) writer.Write(yaml);
            writeCompanions(path, static _ => { });
            return true;
        }
        catch
        {
            file.Dispose();
            AssetExportHelper.TryDeletePartialExport(path);
            throw;
        }
    }
}
