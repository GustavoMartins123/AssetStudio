using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;
using static AssetStudio.Tests.AnimatorGraphAndClipMetaTests;

namespace AssetStudio.Tests;

public sealed class AnimatorControllerExportTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("animator-export-").FullName;
    private readonly SerializedFile file = CreateSyntheticSerializedFile("hero.assets", "2022.3.20f1");
    private readonly AnimatorController controller;
    private readonly AnimatorOverrideController overrides;

    public AnimatorControllerExportTests()
    {
        var clips = Enumerable.Range(1, 7).Select(i => CreateSyntheticClip(file, i, $"Clip_{i}")).ToArray();
        controller = BuildRichMultiLayerController(file, 10, "Hero", clips);
        controller.m_TOS = [.. controller.m_TOS, new KeyValuePair<uint, string>(99999, "Additive")];
        controller.version = [2022, 3, 20, 1];
        overrides = Asset<AnimatorOverrideController>(11, ClassIDType.AnimatorOverrideController);
        overrides.m_Name = "Skin";
        overrides.m_Controller = new PPtr<RuntimeAnimatorController>(0, 10, file);
        var replacement = CreateSyntheticClip(file, 8, "SkinIdle");
        var pair = Empty<AnimationClipOverride>();
        pair.m_OriginalClip = new PPtr<AnimationClip>(0, clips[0].m_PathID, file);
        pair.m_OverrideClip = new PPtr<AnimationClip>(0, replacement.m_PathID, file);
        overrides.m_Clips = [pair];
    }

    private static T Empty<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private T Asset<T>(long pathId, ClassIDType type) where T : AssetStudio.Object
    {
        var asset = Empty<T>();
        asset.assetsFile = file;
        asset.type = type;
        asset.m_PathID = pathId;
        asset.version = [2022, 3, 20, 1];
        file.AddObject(asset);
        return asset;
    }

    private static string GuidFor(string path)
        => File.ReadLines(path + ".meta").Single(line => line.StartsWith("guid: ", StringComparison.Ordinal))[6..];

    [Fact]
    public void ControllerEmitsGraphAndLinksAllMotionAssets()
    {
        string path = Path.Combine(directory, "Hero.controller");
        Assert.True(AssetExportHelper.ExportAnimatorController(controller, path));
        var yaml = File.ReadAllText(path);
        Assert.Contains("m_DefaultFloat: 1.25", yaml);
        Assert.Contains("m_DefaultInt: 2", yaml);
        Assert.Contains("m_DefaultBool: 1", yaml);
        Assert.Contains("m_Type: 9", yaml);
        Assert.Contains("m_Name: \"Additive\"", yaml);
        Assert.Contains("m_DefaultWeight: 0.65", yaml);
        Assert.Contains("m_ConditionEvent: \"Speed\"", yaml);
        Assert.Contains("m_EventTreshold: 0.1", yaml);
        Assert.Contains("m_ExitTime: 0.9", yaml);
        Assert.Contains("m_Threshold: 0.5", yaml);
        Assert.Contains("m_Position: {x: 1, y: 0.5}", yaml);
        Assert.Contains("m_BlendType: 2", yaml);
        Assert.Equal(5, Regex.Matches(yaml, @"--- !u!1102 &").Count);
        Assert.Equal(2, Regex.Matches(yaml, @"--- !u!1107 &").Count);
        Assert.Equal(2, Regex.Matches(yaml, @"--- !u!206 &").Count);
        Assert.Contains("--- !u!1109 &", yaml);
        var ids = Regex.Matches(yaml, @"--- !u!\d+ &(\d+)").Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(ids.Length, ids.Distinct().Count());
        foreach (Match match in Regex.Matches(yaml, @"\{fileID: ([1-9]\d*)\}"))
            Assert.Contains(match.Groups[1].Value, ids);
        var clips = Directory.GetFiles(directory, "*.anim", SearchOption.AllDirectories);
        Assert.Equal(7, clips.Length);
        foreach (var clip in clips)
            Assert.Contains($"{{fileID: 7400000, guid: {GuidFor(clip)}, type: 2}}", yaml);
        Assert.Contains("mainObjectFileID: 9100000", File.ReadAllText(path + ".meta"));
    }

    [Fact]
    public void ScenePreservesAvatarOverrideChainAndClipBindings()
    {
        var go = Asset<GameObject>(20, ClassIDType.GameObject);
        go.m_Name = "Hero";
        go.m_IsActive = true;
        var transform = Asset<Transform>(21, ClassIDType.Transform);
        transform.m_GameObject = new PPtr<GameObject>(0, 20, file);
        transform.m_Children = [];
        transform.m_Father = new PPtr<Transform>(0, 0, file);
        transform.m_LocalRotation = new Quaternion(0, 0, 0, 1);
        transform.m_LocalScale = Vector3.One;
        var avatar = Asset<Avatar>(22, ClassIDType.Avatar);
        avatar.m_Name = "HeroRig";
        var animator = Asset<Animator>(23, ClassIDType.Animator);
        animator.m_GameObject = new PPtr<GameObject>(0, 20, file);
        animator.m_Avatar = new PPtr<Avatar>(0, 22, file);
        animator.m_Controller = new PPtr<RuntimeAnimatorController>(0, 11, file);
        animator.m_Enabled = 1;
        animator.m_ApplyRootMotion = true;
        go.m_Transform = transform;
        go.m_Animator = animator;
        go.m_Components = [new PPtr<Component>(0, 21, file), new PPtr<Component>(0, 23, file)];
        var result = new UnityProjectExporterService().ExportSceneToUnityProject([go],
            new UnityProjectExportOptions { OutputDirectory = directory, SceneName = "Hero" });
        Assert.True(result.Success, result.ErrorMessage);
        var scene = File.ReadAllText(result.SceneFilePath);
        var folder = Path.Combine(result.OutputDirectory, "Assets", "Animations");
        string GuidOf(string name) => GuidFor(Path.Combine(folder, name));
        Assert.Contains("m_ApplyRootMotion: 1", scene);
        Assert.Contains("m_Avatar: {fileID: 9000000, guid: " + GuidOf("HeroRig.asset"), scene);
        Assert.Contains("m_Controller: {fileID: 22100000, guid: " + GuidOf("Skin.overrideController"), scene);
        var yaml = File.ReadAllText(Path.Combine(folder, "Skin.overrideController"));
        Assert.Contains("m_Controller: {fileID: 9100000, guid: " + GuidOf("Hero.controller"), yaml);
        Assert.Contains("m_OriginalClip: {fileID: 7400000, guid: " + GuidOf("Clip_1.anim"), yaml);
        Assert.Contains("m_OverrideClip: {fileID: 7400000, guid: " + GuidOf("SkinIdle.anim"), yaml);
        Assert.Equal(8, Directory.GetFiles(folder, "*.anim").Length);
    }

    [Fact]
    public void AvatarExportWritesIdentityRootMotionWhenOptionalDataIsMissing()
    {
        var builder = typeof(AnimationAndExportFidelityTests).GetMethod(
            "BuildSyntheticHumanoidAvatar",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(builder);
        var avatar = (Avatar)builder!.Invoke(null, new object[] { 1.0f, "ProofAvatar" })!;
        Assert.NotNull(avatar.m_Avatar);
        Assert.NotNull(avatar.m_Avatar!.m_AvatarSkeleton);
        Assert.NotNull(avatar.m_Avatar.m_AvatarSkeletonPose);
        Assert.NotNull(avatar.m_Avatar.m_DefaultPose);
        Assert.NotNull(avatar.m_Avatar.m_Human);
        var path = Path.Combine(directory, "ProofAvatar.asset");

        Assert.True(AssetExportHelper.ExportAvatar(avatar, path));
        var yaml = File.ReadAllText(path);
        Assert.Contains("--- !u!90 &9000000", yaml);
        Assert.Contains("m_RootMotionBoneX:", yaml);
        Assert.Contains("q: {x: 0, y: 0, z: 0, w: 1}", yaml);
    }

    [Theory]
    [InlineData("cycle")]
    [InlineData("clip")]
    [InlineData("transition")]
    [InlineData("override")]
    public void InvalidGraphFailsBeforeWritingFiles(string invalid)
    {
        var states = controller.m_Controller.m_StateMachineArray[0].m_StateConstantArray;
        switch (invalid)
        {
            case "cycle": states[1].m_BlendTreeConstantArray[0].m_NodeArray[0].m_ChildIndices[0] = 0; break;
            case "clip": controller.m_AnimationClips[0] = new PPtr<AnimationClip>(0, 555, file); break;
            case "transition": states[0].m_TransitionConstantArray[0].m_DestinationState = 555; break;
            case "override": overrides.m_Controller = new PPtr<RuntimeAnimatorController>(0, 11, file); break;
        }
        Assert.Throws<InvalidDataException>(() => AssetExportHelper.ExportAnimatorOverrideController(
            overrides, Path.Combine(directory, "Skin.overrideController")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
