using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using AssetStudio.Modding;
using Xunit;

namespace AssetStudio.Tests;

public sealed class UnityFsV9AssetEditorTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("as-v9-edit-");

    public void Dispose() => _root.Delete(recursive: true);

    private string CopyBundle(string version)
    {
        string path = Path.Combine(_root.FullName, "fixture");
        File.Copy(UnityFixtureCorpus.File($"{version}/fixture/StandaloneWindows64/lz4/fixture"), path);
        return path;
    }

    [Theory]
    [InlineData("6000.7")]
    [InlineData("7000.0.0a22")]
    public async Task Workbench_StagesAndVerifiesCopyWithExternalReferences(string version)
    {
        string source = CopyBundle(version);
        using var vm = new StructuredEditWorkbenchViewModel(source, journalDirectoryPath: Path.Combine(_root.FullName, "journals"));
        Assert.True(vm.ProbeContainer());
        var target = vm.EditableObjects.First(o => o.ClassId == ClassIDType.TextAsset);
        vm.SelectedObject = target;
        vm.TextAssetContent = "Reabertura com referências preservadas";
        Assert.True(vm.StageTextAssetEdit());
        vm.OutputCopyPath = Path.Combine(_root.FullName, "copy.bundle");
        Assert.True(await vm.ExecuteCommitAsync(), vm.VerificationSummary);
        Assert.True(vm.VerificationPassed, vm.VerificationSummary);
        Assert.Equal(1, vm.EditedObjectsVerified);
        using var manager = new AssetsManager();
        manager.LoadFiles(vm.OutputCopyPath);
        var file = Assert.Single(manager.assetsFileList);
        Assert.Equal(2, file.m_Externals.Count);
        Assert.Equal(file.m_Objects.Count - 1, vm.UntouchedObjectsVerified);
        Assert.Equal("Reabertura com referências preservadas", Encoding.UTF8.GetString(
            Assert.IsType<TextAsset>(file.ObjectsDic[target.PathId]).m_Script));
    }

    [Theory]
    [InlineData("6000.7")]
    [InlineData("7000.0.0a22")]
    public void ModdingHub_MixedBatchChangesOnlySelectedObjectsAndStreamedRanges(string version)
    {
        string source = CopyBundle(version);
        using var original = new AssetsManager();
        original.LoadFiles(source);
        var file = Assert.Single(original.assetsFileList);
        var texture = file.Objects.OfType<Texture2D>().Single(t => t.m_Name == "tex_rgba32");
        var material = file.Objects.OfType<Material>().Single(m => m.m_Name == "fixture_standard");
        var audio = file.Objects.OfType<AudioClip>().Single(a => a.m_Name == "sine_pcm");
        var mesh = file.Objects.OfType<Mesh>().Single(m => m.m_Name == "fixture_grid");
        var anim = Assert.Single(file.Objects.OfType<AnimationClip>());
        var behaviour = file.Objects.OfType<MonoBehaviour>().Single(m => m.m_Name == "fixture_data");
        var textureSpec = Texture2DReplacementSpec.FromRgba32(4, 4, Enumerable.Repeat((byte)101, 64).ToArray(),
            generateMipmaps: false, writeToStreamedResS: true);
        var audioSpec = AudioClipReplacementSpec.FromWavFile(UnityFixtureCorpus.File("6000.5/fixture/Truth/sine_mono.wav"),
            writeToStreamedResource: true);
        var queue = new ModBatchQueueService();
        var edited = new HashSet<long>();
        string entry = file.fileName;
        void Stage(Object obj, BatchEditOperation edit)
        {
            edited.Add(obj.m_PathID);
            queue.Enqueue(ModBatchQueuedItem.Create(source, entry, obj.type.ToString(), obj is NamedObject named ? named.m_Name : behaviour.m_Name,
                obj.m_PathID, "Replace", edit, _root.FullName));
        }

        Stage(material, new BatchMaterialEdit(entry, material.m_PathID, new MaterialEditSpec
        {
            CustomRenderQueue = 2601, Floats = new Dictionary<string, float> { ["_Metallic"] = 0.78f }
        }));
        Stage(behaviour, new BatchMonoBehaviourEdit(entry, behaviour.m_PathID, [new("title", "título expandido")]));
        Stage(texture, new BatchTexture2DEdit(entry, texture.m_PathID, textureSpec));
        Stage(audio, new BatchAudioClipEdit(entry, audio.m_PathID, audioSpec));
        Stage(mesh, new BatchMeshEdit(entry, mesh.m_PathID, Triangle()));
        Stage(anim, new BatchAnimationClipEdit(entry, anim.m_PathID, new AnimationClipReplacementSpec(
            clipName: "moved", sampleRate: 30, positionCurves: [new AnimationVector3Curve("",
                [new(0, new Vector3(0, 0, 0)), new(1, new Vector3(1, 2, 3))])])));

        var store = new ModHistoryStore(Path.Combine(_root.FullName, "history.json"));
        var result = queue.ExecuteQueue(Path.Combine(_root.FullName, "copies"), compression: UnityFsCompressionMode.Lz4HC,
            clearQueueOnSuccess: true, alsoBuildModPackage: false, historyStore: store);
        Assert.Equal(edited.Count, store.LoadSnapshot().AssetEdits.Count);
        var copy = Assert.Single(result.Files);
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(copy.BackupFilePath));
        using var reopened = new AssetsManager();
        reopened.LoadFiles(copy.EditedFilePath);
        var after = Assert.Single(reopened.assetsFileList);
        Assert.Equal(file.header.m_Version, after.header.m_Version);
        Assert.Equal(file.m_Objects.Count, after.m_Objects.Count);
        Assert.Equal("título expandido", Assert.IsType<MonoBehaviour>(after.ObjectsDic[behaviour.m_PathID]).ToType()!["title"]);
        Assert.Equal(2601, Assert.IsType<Material>(after.ObjectsDic[material.m_PathID]).m_CustomRenderQueue);
        Assert.Equal(textureSpec.ImageData, Assert.IsType<Texture2D>(after.ObjectsDic[texture.m_PathID]).image_data.GetData());
        Assert.Equal(audioSpec.PayloadBytes, Assert.IsType<AudioClip>(after.ObjectsDic[audio.m_PathID]).m_AudioData.GetData());
        Assert.Equal(3, Assert.IsType<Mesh>(after.ObjectsDic[mesh.m_PathID]).m_VertexCount);
        Assert.Equal(30f, Assert.IsType<AnimationClip>(after.ObjectsDic[anim.m_PathID]).m_SampleRate);
        foreach (var obj in file.Objects.Where(o => !edited.Contains(o.m_PathID)))
        {
            var other = after.ObjectsDic[obj.m_PathID];
            Assert.Equal(obj.GetRawData(), other.GetRawData());
            if (obj is Texture2D t)
                Assert.Equal(t.image_data.GetData(), Assert.IsType<Texture2D>(other).image_data.GetData());
            if (obj is AudioClip a)
                Assert.Equal(a.m_AudioData.GetData(), Assert.IsType<AudioClip>(other).m_AudioData.GetData());
        }
    }

    private static MeshReplacementSpec Triangle() => new()
    {
        Name = "triangle", VertexCount = 3,
        Positions = [0, 0, 0, 2, 0, 0, 0, 2, 0],
        Normals = [0, 0, -1, 0, 0, -1, 0, 0, -1],
        UV0 = [0, 0, 1, 0, 0, 1],
        Indices = [0, 1, 2],
        SubMeshes = [new(0, 3, 0, 3, new Vector3(1, 1, 0), new Vector3(1, 1, 0))],
        LocalAabbCenter = new Vector3(1, 1, 0), LocalAabbExtent = new Vector3(1, 1, 0),
        WriteToStreamedResS = true
    };
}
