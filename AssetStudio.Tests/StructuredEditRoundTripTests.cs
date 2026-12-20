#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using AssetStudio.Analysis;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

public sealed class StructuredEditRoundTripTests
{
    [Fact]
    public async System.Threading.Tasks.Task UnitySplitEdit_ReassembleCopyAndRollbackAfterFirstReplacement()
    {
        using var temp = new TempTestDir("as-split-edit-");
        byte[] original = File.ReadAllBytes(FixturePath("6000.5/fixture/StandaloneWindows64/lz4/fixture"));
        string stem = Path.Combine(temp.Root, "source.bundle");
        int size = (original.Length + 11) / 12;
        int index = 0;
        foreach (var block in original.Chunk(size))
            File.WriteAllBytes(stem + ".split" + index++, block);
        string first = stem + ".split0";
        string output = Path.Combine(temp.Root, "edited.bundle.split0");
        using var archive = UnitySplitArchive.Open(stem + ".split10");
        Assert.Equal(original, File.ReadAllBytes(archive.LogicalPath));
        Assert.Equal(ContainerStorageKind.SplitArchive, archive.Probe().StorageKind);
        string message = "Split archive transactional replacement " + new string('x', 5000);
        AssetEditCommand cmd;
        using (var manager = CreateIsolatedManager())
        {
            manager.LoadFiles(archive.LogicalPath);
            var asset = manager.assetsFileList.Single().Objects.OfType<TextAsset>().First();
            cmd = AssetEditCommand.CreateReplaceTextAsset(asset, message, containerFilePath: first);
        }
        var patch = EditRoundTripVerifier.WritePatchedContainerCopy(first, output, new[] { cmd });
        using (var result = UnitySplitArchive.Open(output))
        using (var manager = CreateIsolatedManager())
        {
            Assert.Equal(patch.ContainerBytes, File.ReadAllBytes(result.LogicalPath));
            manager.LoadFiles(result.LogicalPath);
            Assert.Equal(message, Encoding.UTF8.GetString(manager.assetsFileList.Single().Objects
                .OfType<TextAsset>().Single(t => t.m_PathID == cmd.Target.PathId).m_Script));
        }
        var options = new AssetEditTransactionOptions { JournalDirectory = Path.Combine(temp.Root, "journal") };
        var failed = await archive.CommitAsync(new[] { cmd }, first, options with
        {
            FaultInjector = new DelegateTransactionFaultInjector(ctx =>
            {
                if (ctx.Stage == TransactionFaultStage.AfterReplaceFile && ctx.OperationIndex == 0)
                    throw new IOException("Injected fragment replacement failure.");
            })
        }, inPlace: true);
        Assert.Equal(TransactionStatus.RolledBack, failed.Status);
        using (var restored = UnitySplitArchive.Open(first))
            Assert.Equal(original, File.ReadAllBytes(restored.LogicalPath));
        var success = await archive.CommitAsync(new[] { cmd }, first, options, inPlace: true);
        Assert.True(success.IsSuccess, success.FailureReason);
        using var written = UnitySplitArchive.Open(first);
        Assert.Equal(patch.ContainerBytes, File.ReadAllBytes(written.LogicalPath));
        Assert.False(File.Exists(stem));
    }

    [Fact]
    public void UnitySplitEdit_RejectsGapsAliasesAndEmptyFragments()
    {
        using var temp = new TempTestDir("as-split-bad-");
        string prefix = Path.Combine(temp.Root, "level.split");
        File.WriteAllBytes(prefix + "0", new byte[] { 1 });
        File.WriteAllBytes(prefix + "2", new byte[] { 2 });
        Assert.Throws<InvalidDataException>(() => UnitySplitArchive.Open(prefix + "0"));
        File.WriteAllBytes(prefix + "1", Array.Empty<byte>());
        Assert.Throws<InvalidDataException>(() => UnitySplitArchive.Open(prefix + "0"));
        File.WriteAllBytes(prefix + "1", new byte[] { 1 });
        File.WriteAllBytes(prefix + "01", new byte[] { 1 });
        Assert.Throws<InvalidDataException>(() => UnitySplitArchive.Open(prefix + "0"));
    }

    [Fact]
    public async System.Threading.Tasks.Task UnitySplitEdit_ShrinkRemovesTrailingFragmentsAndRollsBack()
    {
        using var temp = new TempTestDir("as-split-shrink-");
        byte[] original = File.ReadAllBytes(FixturePath("6000.5/fixture/StandaloneWindows64/extracted/fixture"));
        string stem = Path.Combine(temp.Root, "source.bundle");
        const int originalPartCount = 8;
        int firstPartLength = original.Length - (originalPartCount - 1);
        File.WriteAllBytes(stem + ".split0", original.AsSpan(0, firstPartLength));
        for (int index = 1; index < originalPartCount; index++)
            File.WriteAllBytes(stem + ".split" + index, new[] { original[firstPartLength + index - 1] });

        string first = stem + ".split0";
        using var archive = UnitySplitArchive.Open(stem + ".split0");
        AssetEditCommand command;
        using (var manager = CreateIsolatedManager())
        {
            manager.LoadFiles(archive.LogicalPath);
            var asset = manager.assetsFileList.Single().Objects.OfType<TextAsset>().First();
            command = AssetEditCommand.CreateReplaceTextAsset(asset, Array.Empty<byte>(), containerFilePath: first);
        }

        var patch = EditRoundTripVerifier.BuildPatchedContainerBytes(first, new[] { command });
        Assert.True(patch.ContainerBytes.Length < original.Length,
            $"original={original.Length} patched={patch.ContainerBytes.Length}");

        var options = new AssetEditTransactionOptions { JournalDirectory = Path.Combine(temp.Root, "journal") };
        var failed = await archive.CommitAsync(new[] { command }, first, options with
        {
            FaultInjector = new DelegateTransactionFaultInjector(ctx =>
            {
                if (ctx.Stage == TransactionFaultStage.AfterReplaceFile && ctx.TargetPath?.EndsWith(".split7", StringComparison.Ordinal) == true)
                    throw new IOException("Injected trailing-fragment deletion failure.");
            })
            }, inPlace: true);
        Assert.Equal(TransactionStatus.RolledBack, failed.Status);
        Assert.Equal(originalPartCount, Directory.EnumerateFiles(temp.Root, "source.bundle.split*").Count());
        using (var restored = UnitySplitArchive.Open(first))
            Assert.Equal(original, File.ReadAllBytes(restored.LogicalPath));

            var success = await archive.CommitAsync(new[] { command }, first, options, inPlace: true);
        Assert.True(success.IsSuccess, success.FailureReason);
        using var written = UnitySplitArchive.Open(first);
        Assert.True(written.PartCount < originalPartCount);
        Assert.Equal(patch.ContainerBytes, File.ReadAllBytes(written.LogicalPath));
        for (int i = written.PartCount; i < originalPartCount; i++)
            Assert.False(File.Exists(stem + ".split" + i));
    }

    [Fact]
    public void ManagedPayloads_EditConcreteTypesAndShareExistingIdentity()
    {
        using var temp = new TempTestDir("as-managed-ref-");
        string source = CopyFixtureToTemp("6000.5/fixture/StandaloneWindows64/lz4/fixture", temp.Root, "input.bundle");
        string output = Path.Combine(temp.Root, "edited.bundle");
        using var original = CreateIsolatedManager();
        original.LoadFiles(source);
        var mono = FindRichMonoBehaviour(original.assetsFileList.Single());
        var layout = ManagedReferenceEditLayout.Resolve(mono.assetsFile, mono.serializedType!.m_Type!, mono.ToType()!)!;
        var records = layout.Entries.ToList();
        Assert.True(records.Count >= 2);
        var field = records.SelectMany(p => p.Data.Keys.Cast<string>().Where(k => p.Data[k] is float)
            .Select(k => (Record: p, Key: k))).First();
        string id = field.Record.Rid.ToString(CultureInfo.InvariantCulture);
        var command = AssetEditCommand.CreateGenericSerializedField(mono, new[]
        {
            new GenericSerializedFieldPatch(field.Record.Path + "." + field.Key, "123.75"),
            new GenericSerializedFieldPatch("shape.rid", id),
            new GenericSerializedFieldPatch("shapes[0].rid", id)
        }, containerFilePath: source);
        EditRoundTripVerifier.WritePatchedContainerCopy(source, output, new[] { command });
        using var edited = CreateIsolatedManager();
        edited.LoadFiles(output);
        var after = FindRichMonoBehaviour(edited.assetsFileList.Single());
        var parsed = after.ToType()!;
        var reopened = ManagedReferenceEditLayout.Resolve(after.assetsFile, after.serializedType!.m_Type!, parsed)!;
        Assert.Equal(records.Select(p => (p.Rid, p.ClassName)), reopened.Entries.Select(p => (p.Rid, p.ClassName)));
        Assert.Equal(123.75f, reopened.Entries.Single(p => p.Rid == field.Record.Rid).Data[field.Key]);
        Assert.Equal(field.Record.Rid, ((OrderedDictionary)parsed["shape"]!)["rid"]);
        Assert.Equal(field.Record.Rid, ((OrderedDictionary)((IList)parsed["shapes"]!)[0]!)["rid"]);
        var invalid = AssetEditCommand.CreateGenericSerializedField(mono, field.Record.Path[..^4] + "rid", "123", containerFilePath: source);
        Assert.False(invalid.Validate(mono, mono.assetsFile).IsValid);
    }

    [Fact]
    public void ManagedReferenceEditor_TypeSwitchCreateRemoveAndReadBack()
    {
        using var temp = new TempTestDir("as-managed-registry-edit-");
        string source = CopyFixtureToTemp("6000.5/fixture/StandaloneWindows64/lz4/fixture", temp.Root, "input.bundle");
        using var manager = CreateIsolatedManager();
        manager.LoadFiles(source);
        var mono = FindRichMonoBehaviour(manager.assetsFileList.Single());
        var tree = mono.serializedType!.m_Type!;
        var parsed = mono.ToType()!;
        var layout = ManagedReferenceEditLayout.Resolve(mono.assetsFile, tree, parsed)!;
        var records = layout.Entries.ToList();
        var sourceRecord = records[0];
        var targetRecord = records.FirstOrDefault(x => x.ClassName != sourceRecord.ClassName);
        Assert.NotNull(targetRecord);
        var registryNode = tree.m_Nodes.Single(x => x.m_Level == 1 && x.m_Type == "ManagedReferencesRegistry");
        var registry = Assert.IsType<OrderedDictionary>(parsed[registryNode.m_Name]);
        var sourceEntry = FindRegistryEntry(registry, sourceRecord.Rid);
        var targetEntry = FindRegistryEntry(registry, targetRecord!.Rid);
        string targetJson = JsonSerializer.Serialize(ToJsonCompatible(Assert.IsType<OrderedDictionary>(targetEntry["data"])));
        long newRid = records.Max(x => x.Rid) + 100;

        byte[] sourceAssets = ReadAllBytes(mono.assetsFile.reader.BaseStream);
        long linkedRid = Assert.IsType<long>(Assert.IsType<OrderedDictionary>(parsed["shape"]!)["rid"]);
        Assert.Throws<InvalidDataException>(() => MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
            sourceAssets,
            mono.m_PathID,
            new ManagedReferenceEditSpec(new[] { new ManagedReferenceRecordEdit(linkedRid, Remove: true) })));
        byte[] switched = MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
            sourceAssets,
            mono.m_PathID,
            new ManagedReferenceEditSpec(new[]
            {
                new ManagedReferenceRecordEdit(sourceRecord.Rid,
                    Assert.IsType<OrderedDictionary>(targetEntry["type"])["class"] as string,
                    Assert.IsType<OrderedDictionary>(targetEntry["type"])["ns"] as string,
                    Assert.IsType<OrderedDictionary>(targetEntry["type"])["asm"] as string,
                    targetJson),
                new ManagedReferenceRecordEdit(newRid,
                    Assert.IsType<OrderedDictionary>(targetEntry["type"])["class"] as string,
                    Assert.IsType<OrderedDictionary>(targetEntry["type"])["ns"] as string,
                    Assert.IsType<OrderedDictionary>(targetEntry["type"])["asm"] as string,
                    targetJson)
            }));
        string switchedPath = Path.Combine(temp.Root, "switched.assets");
        File.WriteAllBytes(switchedPath, switched);
        using var switchedManager = CreateIsolatedManager();
        switchedManager.LoadFiles(switchedPath);
        var switchedMono = FindRichMonoBehaviour(switchedManager.assetsFileList.Single());
        var switchedLayout = ManagedReferenceEditLayout.Resolve(switchedMono.assetsFile, switchedMono.serializedType!.m_Type!, switchedMono.ToType()!)!;
        Assert.Equal(targetRecord.ClassName, switchedLayout.Entries.Single(x => x.Rid == sourceRecord.Rid).ClassName);
        Assert.Equal(targetRecord.ClassName, switchedLayout.Entries.Single(x => x.Rid == newRid).ClassName);

        byte[] removed = MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
            switched,
            mono.m_PathID,
            new ManagedReferenceEditSpec(new[] { new ManagedReferenceRecordEdit(newRid, Remove: true) }));
        string removedPath = Path.Combine(temp.Root, "removed.assets");
        File.WriteAllBytes(removedPath, removed);
        using var removedManager = CreateIsolatedManager();
        removedManager.LoadFiles(removedPath);
        var removedMono = FindRichMonoBehaviour(removedManager.assetsFileList.Single());
        var removedLayout = ManagedReferenceEditLayout.Resolve(removedMono.assetsFile, removedMono.serializedType!.m_Type!, removedMono.ToType()!)!;
        Assert.DoesNotContain(removedLayout.Entries, x => x.Rid == newRid);
        Assert.Throws<InvalidDataException>(() => MonoBehaviourFieldEditor.PatchManagedReferenceSerializedFileBytes(
            switched,
            mono.m_PathID,
            new ManagedReferenceEditSpec(new[] { new ManagedReferenceRecordEdit(newRid + 1, Remove: true) })));
    }

    private static OrderedDictionary FindRegistryEntry(OrderedDictionary registry, long rid)
    {
        if (registry["RefIds"] is IList list)
            return list.Cast<OrderedDictionary>().Single(x => (long)x["rid"]! == rid);
        string key = rid.ToString("D8", CultureInfo.InvariantCulture);
        return Assert.IsType<OrderedDictionary>(registry[key]);
    }

    private static object? ToJsonCompatible(object? value)
    {
        if (value is IDictionary dictionary)
        {
            var result = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (DictionaryEntry entry in dictionary)
                result[Convert.ToString(entry.Key, CultureInfo.InvariantCulture)!] = ToJsonCompatible(entry.Value);
            return result;
        }
        if (value is IEnumerable enumerable && value is not string)
            return enumerable.Cast<object?>().Select(ToJsonCompatible).ToList();
        return value;
    }

    private static byte[] ReadAllBytes(Stream stream)
    {
        long position = stream.CanSeek ? stream.Position : 0;
        if (stream.CanSeek) stream.Position = 0;
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        if (stream.CanSeek) stream.Position = position;
        return copy.ToArray();
    }

    private static string FixturePath(string relativePath) => UnityFixtureCorpus.File(relativePath);

    // =========================================================================
    // 1. No-Op Round-Trip Across Real Unity 5.6, 2019.4, 2022.3, 6000.0, 6000.5
    // =========================================================================

    [Theory]
    [InlineData("5.6/fixture/StandaloneWindows64/lz4/fixture", UnityFsCompressionMode.Lz4)]
    [InlineData("5.6/fixture/StandaloneWindows64/lzma/fixture", UnityFsCompressionMode.Lz4HC)]
    [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture", UnityFsCompressionMode.Lz4)]
    [InlineData("2022.3/fixture/StandaloneWindows64/lz4/fixture", UnityFsCompressionMode.Lz4HC)]
    [InlineData("6000.0/fixture/StandaloneWindows64/lz4/fixture", UnityFsCompressionMode.None)]
    [InlineData("6000.5/fixture/StandaloneWindows64/lz4/fixture", UnityFsCompressionMode.Lz4)]
    [InlineData("6000.5/fixture/StandaloneWindows64/lzma/fixture", UnityFsCompressionMode.Lz4HC)]
    public void NoOpRoundTrip_RealUnityBundlesAcrossGenerationsAndCompressions_PreservesEveryObjectBitForBit(
        string relativeFixturePath,
        UnityFsCompressionMode targetCompression)
    {
        using var temp = new TempTestDir("as-rt-noop-bundle-");
        string sourceCopy = CopyFixtureToTemp(relativeFixturePath, temp.Root, "source.bundle");
        string writtenPath = Path.Combine(temp.Root, "repacked_noop.bundle");

        byte[] sourceBytesBefore = File.ReadAllBytes(sourceCopy);
        byte[] repackedBytes = EditRoundTripVerifier.BuildNoOpRepackedContainerBytes(sourceCopy, targetCompression);
        Assert.NotEmpty(repackedBytes);
        File.WriteAllBytes(writtenPath, repackedBytes);

        // Source file must remain untouched
        Assert.Equal(sourceBytesBefore, File.ReadAllBytes(sourceCopy));

        // Independent round-trip verification via brand-new isolated AssetsManager instances
        var report = EditRoundTripVerifier.VerifyNoOpRoundTrip(sourceCopy, writtenPath);
        Assert.True(report.Passed, report.ToSummaryString());
        Assert.True(report.IsNoOpVerification);
        Assert.Empty(report.Issues);
        Assert.True(report.OriginalSerializedFileCount >= 1);
        Assert.Equal(report.OriginalSerializedFileCount, report.WrittenSerializedFileCount);
        Assert.True(report.TotalObjectsVerified > 0);
        Assert.Equal(report.TotalObjectsVerified, report.UntouchedObjectsVerified);
        Assert.Equal(0, report.EditedObjectsVerified);
        Assert.True(report.UntouchedPPtrReferencesVerified > 0);
        Assert.True(report.BundleDirectoryNodesVerified >= 1);
    }

    [Theory]
    [InlineData("5.6/player-mono/sharedassets0.assets")]
    [InlineData("2019.4/player-mono/sharedassets0.assets")]
    [InlineData("2022.3/player-mono/sharedassets0.assets")]
    [InlineData("6000.5/player-mono/sharedassets0.assets")]
    public void NoOpRoundTrip_RealUnityStandalonePlayerAssets_PreservesEveryObjectBitForBit(string relativeFixturePath)
    {
        using var temp = new TempTestDir("as-rt-noop-assets-");
        string sourceCopy = CopyFixtureWithSidecarsToTemp(relativeFixturePath, temp.Root, "orig");
        string writtenDir = Path.Combine(temp.Root, "written");
        Directory.CreateDirectory(writtenDir);
        string writtenPath = Path.Combine(writtenDir, Path.GetFileName(sourceCopy));

        byte[] repackedBytes = EditRoundTripVerifier.BuildNoOpRepackedContainerBytes(sourceCopy);
        File.WriteAllBytes(writtenPath, repackedBytes);

        var report = EditRoundTripVerifier.VerifyNoOpRoundTrip(sourceCopy, writtenPath);
        Assert.True(report.Passed, report.ToSummaryString());
        Assert.True(report.IsNoOpVerification);
        Assert.Empty(report.Issues);
        Assert.True(report.TotalObjectsVerified > 0);
        Assert.Equal(report.TotalObjectsVerified, report.UntouchedObjectsVerified);
        Assert.Equal(0, report.EditedObjectsVerified);
    }

    // =========================================================================
    // 2. Isolated Single-Object & Multi-Object Typed Edit Round-Trips
    // =========================================================================

    [Theory]
    [InlineData("2022.3/fixture/StandaloneWindows64/lz4/fixture")]
    [InlineData("6000.0/fixture/StandaloneWindows64/lz4/fixture")]
    [InlineData("6000.5/fixture/StandaloneWindows64/lz4/fixture")]
    [InlineData("6000.5/fixture/StandaloneWindows64/lzma/fixture")]
    public void MultiObjectTypedEditRoundTrip_RealUnityBundles_AppliesAllFiveTypedEditsWhileUntouchedObjectsStayBitIdentical(
        string relativeFixturePath)
    {
        using var temp = new TempTestDir("as-rt-multi-");
        string sourceCopy = CopyFixtureToTemp(relativeFixturePath, temp.Root, "source.bundle");
        string writtenPath = Path.Combine(temp.Root, "edited.bundle");
        byte[] sourceBytesBefore = File.ReadAllBytes(sourceCopy);

        string serializedEntryName;
        long textPathId;
        long matPathId;
        long transformPathId;
        long texPathId;
        long monoPathId;

        string replacementText = "Structured typed round-trip payload with UTF-8 content: alpha-beta-gamma-42";
        byte[] replacementTextBytes = Encoding.UTF8.GetBytes(replacementText);

        var matSpec = new MaterialEditSpec
        {
            Floats = new Dictionary<string, float>
            {
                ["_Metallic"] = 0.625f,
                ["_Glossiness"] = 0.375f
            },
            Colors = new Dictionary<string, Color>
            {
                ["_Color"] = new Color(0.25f, 0.5f, 0.75f, 1.0f)
            },
            CustomRenderQueue = 2450
        };

        var transformSpec = new TransformEditSpec
        {
            LocalPosition = new Vector3(11.5f, -4.25f, 7.75f),
            LocalRotation = new Quaternion(0f, 0f, 0f, 1f),
            LocalScale = new Vector3(1.5f, 2.0f, 0.75f)
        };

        byte[] rgba8x8 = new byte[8 * 8 * 4];
        for (int i = 0; i < rgba8x8.Length; i += 4)
        {
            rgba8x8[i + 0] = 200;
            rgba8x8[i + 1] = 80;
            rgba8x8[i + 2] = 40;
            rgba8x8[i + 3] = 255;
        }
        var texSpec = Texture2DReplacementSpec.FromRgba32(8, 8, rgba8x8, generateMipmaps: true, writeToStreamedResS: false);

        var monoPatches = new MonoBehaviourFieldPatch[]
        {
            new("intValue", "1337"),
            new("floatValue", "6.25"),
            new("text", "roundtrip_monobehaviour_updated_text"),
            new("nested.id", "404"),
            new("names[0]", "updated_slot_zero")
        };

        var commands = new List<AssetEditCommand>();

        using (var loadManager = CreateIsolatedManager())
        {
            loadManager.LoadFiles(sourceCopy);
            var sf = Assert.Single(loadManager.assetsFileList);
            serializedEntryName = sf.fileName;

            var textAsset = sf.Objects.OfType<TextAsset>().First(t => t.m_Name == "notes");
            var material = sf.Objects.OfType<Material>().First(m => m.m_Name == "fixture_standard");
            var transform = sf.Objects.OfType<Transform>().First();
            var texture = sf.Objects.OfType<Texture2D>().First(t => t.m_Name == "tex_rgba32");
            var mono = FindRichMonoBehaviour(sf);

            textPathId = textAsset.m_PathID;
            matPathId = material.m_PathID;
            transformPathId = transform.m_PathID;
            texPathId = texture.m_PathID;
            monoPathId = mono.m_PathID;

            commands.Add(AssetEditCommand.CreateReplaceTextAsset(textAsset, replacementText, containerFilePath: sourceCopy));
            commands.Add(AssetEditCommand.CreateModifyMaterialProperty(material, matSpec, containerFilePath: sourceCopy));
            commands.Add(AssetEditCommand.CreateModifyTransform(transform, transformSpec, containerFilePath: sourceCopy));
            commands.Add(AssetEditCommand.CreateReplaceTexture2D(texture, texSpec, containerFilePath: sourceCopy));
            commands.Add(AssetEditCommand.CreateModifyMonoBehaviourField(mono, monoPatches, containerFilePath: sourceCopy));

            foreach (var cmd in commands)
            {
                var targetObj = sf.ObjectsDic[cmd.Target.PathId];
                var validation = cmd.Validate(targetObj, sf);
                Assert.True(validation.IsValid, validation.ToSummaryString());
                Assert.Equal(EditSupportLevel.Supported, validation.SupportLevel);
            }
        }

        var patchResult = EditRoundTripVerifier.WritePatchedContainerCopy(
            sourceCopy,
            writtenPath,
            commands,
            UnityFsCompressionMode.Lz4HC);
        Assert.Equal(5, patchResult.AppliedCommandCount);
        Assert.Equal(sourceBytesBefore, File.ReadAllBytes(sourceCopy));

        var expectations = new EditedObjectExpectation[]
        {
            new()
            {
                SerializedFileName = serializedEntryName,
                PathId = textPathId,
                ExpectedClassId = ClassIDType.TextAsset,
                AssertEditedObject = (obj, _) =>
                {
                    var ta = Assert.IsType<TextAsset>(obj);
                    Assert.Equal(replacementTextBytes, ta.m_Script);
                }
            },
            new()
            {
                SerializedFileName = serializedEntryName,
                PathId = matPathId,
                ExpectedClassId = ClassIDType.Material,
                AssertEditedObject = (obj, _) =>
                {
                    var mat = Assert.IsType<Material>(obj);
                    Assert.Equal(2450, mat.m_CustomRenderQueue);
                    Assert.Equal(0.625f, mat.m_SavedProperties.m_Floats.Single(kv => kv.Key == "_Metallic").Value, precision: 5);
                    Assert.Equal(0.375f, mat.m_SavedProperties.m_Floats.Single(kv => kv.Key == "_Glossiness").Value, precision: 5);
                    var color = mat.m_SavedProperties.m_Colors.Single(kv => kv.Key == "_Color").Value;
                    Assert.Equal(0.25f, color.R, precision: 5);
                    Assert.Equal(0.5f, color.G, precision: 5);
                    Assert.Equal(0.75f, color.B, precision: 5);
                    Assert.Equal(1.0f, color.A, precision: 5);
                }
            },
            new()
            {
                SerializedFileName = serializedEntryName,
                PathId = transformPathId,
                ExpectedClassId = ClassIDType.Transform,
                AssertEditedObject = (obj, _) =>
                {
                    var tr = Assert.IsAssignableFrom<Transform>(obj);
                    Assert.Equal(transformSpec.LocalPosition!.Value, tr.m_LocalPosition);
                    Assert.Equal(transformSpec.LocalScale!.Value, tr.m_LocalScale);
                }
            },
            new()
            {
                SerializedFileName = serializedEntryName,
                PathId = texPathId,
                ExpectedClassId = ClassIDType.Texture2D,
                AssertEditedObject = (obj, _) =>
                {
                    var tex = Assert.IsType<Texture2D>(obj);
                    Assert.Equal(8, tex.m_Width);
                    Assert.Equal(8, tex.m_Height);
                    Assert.Equal(TextureFormat.RGBA32, tex.m_TextureFormat);
                    Assert.Equal(4, tex.m_MipCount);
                    Assert.Equal(texSpec.ImageData, tex.image_data.GetData());
                }
            },
            new()
            {
                SerializedFileName = serializedEntryName,
                PathId = monoPathId,
                ExpectedClassId = ClassIDType.MonoBehaviour,
                AssertEditedObject = (obj, _) =>
                {
                    var mb = Assert.IsType<MonoBehaviour>(obj);
                    var tree = mb.ToType();
                    Assert.NotNull(tree);
                    Assert.Equal(1337, Convert.ToInt32(tree!["intValue"], CultureInfo.InvariantCulture));
                    Assert.Equal(6.25f, Convert.ToSingle(tree["floatValue"], CultureInfo.InvariantCulture));
                    Assert.Equal("roundtrip_monobehaviour_updated_text", tree["text"]);
                    var nested = Assert.IsType<OrderedDictionary>(tree["nested"]);
                    Assert.Equal(404, Convert.ToInt32(nested["id"], CultureInfo.InvariantCulture));
                    var names = Assert.IsAssignableFrom<IList>(tree["names"]);
                    Assert.Equal("updated_slot_zero", names[0]);
                }
            }
        };

        var report = EditRoundTripVerifier.VerifyRoundTrip(sourceCopy, writtenPath, expectations);
        Assert.True(report.Passed, report.ToSummaryString());
        Assert.Empty(report.Issues);
        Assert.Equal(5, report.EditedObjectsVerified);
        Assert.Equal(report.TotalObjectsVerified - 5, report.UntouchedObjectsVerified);
        Assert.True(report.UntouchedObjectsVerified >= 30);
        Assert.True(report.UntouchedPPtrReferencesVerified > 0);
    }

    [Fact]
    public void SingleObjectIsolatedRoundTrip_GenericSerializedFieldAndStandaloneStreamedTexture_PreserveAllSiblingObjectsBitIdentical()
    {
        using var temp = new TempTestDir("as-rt-single-");

        // Part A: GenericSerializedField on a non-MonoBehaviour Unity class (Transform.m_LocalPosition.x) in Unity 6000.5 bundle
        string bundleCopy = CopyFixtureToTemp("6000.5/fixture/StandaloneWindows64/lz4/fixture", temp.Root, "bundle.unity3d");
        string bundleOut = Path.Combine(temp.Root, "bundle_generic_edited.unity3d");

        string entryName;
        long trPathId;
        Vector3 origPos;
        AssetEditCommand genericCmd;

        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(bundleCopy);
            var sf = Assert.Single(am.assetsFileList);
            entryName = sf.fileName;
            var tr = sf.Objects.OfType<Transform>().First();
            trPathId = tr.m_PathID;
            origPos = tr.m_LocalPosition;

            genericCmd = AssetEditCommand.CreateGenericSerializedField(
                tr,
                fieldPath: "m_LocalPosition.x",
                newValueText: "42.5",
                expectedTypeTreeType: "float",
                containerFilePath: bundleCopy);

            var validation = genericCmd.Validate(tr, sf);
            Assert.True(validation.IsValid, validation.ToSummaryString());
            Assert.Equal(EditSupportLevel.Supported, validation.SupportLevel);
        }

        EditRoundTripVerifier.WritePatchedContainerCopy(bundleCopy, bundleOut, new[] { genericCmd }, UnityFsCompressionMode.Lz4);

        var bundleReport = EditRoundTripVerifier.VerifyRoundTrip(
            bundleCopy,
            bundleOut,
            new[]
            {
                new EditedObjectExpectation
                {
                    SerializedFileName = entryName,
                    PathId = trPathId,
                    ExpectedClassId = ClassIDType.Transform,
                    AssertEditedObject = (obj, _) =>
                    {
                        var tr = Assert.IsAssignableFrom<Transform>(obj);
                        Assert.Equal(42.5f, tr.m_LocalPosition.X, precision: 5);
                        Assert.Equal(origPos.Y, tr.m_LocalPosition.Y, precision: 5);
                        Assert.Equal(origPos.Z, tr.m_LocalPosition.Z, precision: 5);
                    }
                }
            });

        Assert.True(bundleReport.Passed, bundleReport.ToSummaryString());
        Assert.Equal(1, bundleReport.EditedObjectsVerified);
        Assert.Equal(bundleReport.TotalObjectsVerified - 1, bundleReport.UntouchedObjectsVerified);

        // Part B: Standalone Unity 6000.5 player-mono sharedassets0.assets + .resS streamed Texture2D replacement
        string standaloneSrc = CopyFixtureWithSidecarsToTemp("6000.5/player-mono/sharedassets0.assets", temp.Root, "player_src");
        string standaloneOutDir = Path.Combine(temp.Root, "player_out");
        Directory.CreateDirectory(standaloneOutDir);
        string standaloneOut = Path.Combine(standaloneOutDir, "sharedassets0.assets");

        byte[] px = Enumerable.Repeat((byte)0x77, 4 * 4 * 4).ToArray();
        var streamedSpec = Texture2DReplacementSpec.FromRgba32(4, 4, px, generateMipmaps: false, writeToStreamedResS: true);
        long standaloneTexId;
        AssetEditCommand texCmd;

        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(standaloneSrc);
            var sf = Assert.Single(am.assetsFileList);
            var tex = sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == 6L);
            standaloneTexId = tex.m_PathID;
            texCmd = AssetEditCommand.CreateReplaceTexture2D(tex, streamedSpec, containerFilePath: standaloneSrc);
            Assert.True(texCmd.Validate(tex, sf).IsValid);
        }

        byte[] origSiblingPixels;
        using (var origPlayerAm = CreateIsolatedManager())
        {
            origPlayerAm.LoadFiles(standaloneSrc);
            origSiblingPixels = origPlayerAm.assetsFileList[0].Objects.OfType<Texture2D>()
                .Single(t => t.m_PathID == 5L).image_data.GetData();
        }

        var standalonePatch = EditRoundTripVerifier.WritePatchedContainerCopy(standaloneSrc, standaloneOut, new[] { texCmd });
        Assert.Single(standalonePatch.UpdatedSidecarFiles);
        Assert.True(File.Exists(Path.Combine(standaloneOutDir, "sharedassets0.assets.resS")));

        var standaloneReport = EditRoundTripVerifier.VerifyRoundTrip(
            standaloneSrc,
            standaloneOut,
            new[]
            {
                new EditedObjectExpectation
                {
                    SerializedFileName = "sharedassets0.assets",
                    PathId = standaloneTexId,
                    ExpectedClassId = ClassIDType.Texture2D,
                    AssertEditedObject = (obj, sf) =>
                    {
                        var tex = Assert.IsType<Texture2D>(obj);
                        Assert.Equal(4, tex.m_Width);
                        Assert.Equal(4, tex.m_Height);
                        Assert.Equal(streamedSpec.ImageData, tex.image_data.GetData());

                        var sibling = sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == 5L);
                        Assert.Equal(origSiblingPixels, sibling.image_data.GetData());
                    }
                }
            });
        Assert.True(standaloneReport.Passed, standaloneReport.ToSummaryString());
        Assert.Equal(1, standaloneReport.EditedObjectsVerified);
        Assert.Equal(standaloneReport.TotalObjectsVerified - 1, standaloneReport.UntouchedObjectsVerified);
    }

    [Fact]
    public void NestedStructuredFields_RealUnity60005Bundle_RoundTripAndRejectManagedReferenceEdits()
    {
        using var temp = new TempTestDir("as-rt-nested-structured-");
        string sourceCopy = CopyFixtureToTemp("6000.5/fixture/StandaloneWindows64/lz4/fixture", temp.Root, "source.bundle");
        string outputPath = Path.Combine(temp.Root, "nested-edited.bundle");
        byte[] sourceBytesBefore = File.ReadAllBytes(sourceCopy);

        string serializedFileName;
        long monoPathId;
        AssetEditCommand nestedCommand;

        using (var manager = CreateIsolatedManager())
        {
            manager.LoadFiles(sourceCopy);
            var sf = Assert.Single(manager.assetsFileList);
            serializedFileName = sf.fileName;
            var mono = FindRichMonoBehaviour(sf);
            monoPathId = mono.m_PathID;

            var nestedTree = Assert.IsType<OrderedDictionary>(mono.ToType());
            var nestedArray = Assert.IsAssignableFrom<IList>(nestedTree["nestedArray"]);
            Assert.True(nestedArray.Count >= 2);

            nestedCommand = AssetEditCommand.CreateGenericSerializedField(
                mono,
                new[]
                {
                    new GenericSerializedFieldPatch("nestedArray[0].id", "101"),
                    new GenericSerializedFieldPatch("nestedArray[1].pos", "x=3.5,y=-2.5")
                },
                containerFilePath: sourceCopy);

            var nestedValidation = nestedCommand.Validate(mono, sf);
            Assert.True(nestedValidation.IsValid, nestedValidation.ToSummaryString());

            var managedReferenceCommand = AssetEditCommand.CreateGenericSerializedField(
                mono,
                new[] { new GenericSerializedFieldPatch("shape.rid", "999") },
                containerFilePath: sourceCopy);
            var managedReferenceValidation = managedReferenceCommand.Validate(mono, sf);
            Assert.False(managedReferenceValidation.IsValid);
            Assert.Contains(
                managedReferenceValidation.Issues,
                issue => issue.Code == "MANAGED_REFERENCE_UNSUPPORTED");
        }

        EditRoundTripVerifier.WritePatchedContainerCopy(
            sourceCopy,
            outputPath,
            new[] { nestedCommand },
            UnityFsCompressionMode.Lz4);
        Assert.Equal(sourceBytesBefore, File.ReadAllBytes(sourceCopy));

        var report = EditRoundTripVerifier.VerifyRoundTrip(
            sourceCopy,
            outputPath,
            new[]
            {
                new EditedObjectExpectation
                {
                    SerializedFileName = serializedFileName,
                    PathId = monoPathId,
                    ExpectedClassId = ClassIDType.MonoBehaviour,
                    AssertEditedObject = (obj, _) =>
                    {
                        var parsed = Assert.IsType<OrderedDictionary>(obj.ToType());
                        var nestedArray = Assert.IsAssignableFrom<IList>(parsed["nestedArray"]);
                        var first = Assert.IsType<OrderedDictionary>(nestedArray[0]);
                        Assert.Equal(101, Assert.IsType<int>(first["id"]));

                        var second = Assert.IsType<OrderedDictionary>(nestedArray[1]);
                        var pos = Assert.IsType<OrderedDictionary>(second["pos"]);
                        Assert.Equal(3.5f, Assert.IsType<float>(pos["x"]), precision: 5);
                        Assert.Equal(-2.5f, Assert.IsType<float>(pos["y"]), precision: 5);
                    }
                }
            });

        Assert.True(report.Passed, report.ToSummaryString());
        Assert.Equal(1, report.EditedObjectsVerified);
        Assert.Equal(report.TotalObjectsVerified - 1, report.UntouchedObjectsVerified);
    }

    [Fact]
    public void AudioAnimationAndRawPayloadTypedEdits_RealUnity60005Bundle_RoundTripAndEnforceExperimentalOptIn()
    {
        using var temp = new TempTestDir("as-rt-audio-anim-");
        string sourceCopy = CopyFixtureToTemp("6000.5/fixture/StandaloneWindows64/lz4/fixture", temp.Root, "source.bundle");
        string outPath = Path.Combine(temp.Root, "edited_audio_anim.bundle");
        string wavTruth = FixturePath("6000.5/fixture/Truth/sine_mono.wav");

        var audioSpec = AudioClipReplacementSpec.FromWavFile(wavTruth, writeToStreamedResource: true);
        var animSpec = new AnimationClipReplacementSpec(
            clipName: "fixture_move_edited",
            sampleRate: 30f,
            positionCurves: new[]
            {
                new AnimationVector3Curve(
                    "Child",
                    new[]
                    {
                        new AnimationKeyframe<Vector3>(0f, new Vector3(0f, 0f, 0f)),
                        new AnimationKeyframe<Vector3>(1f, new Vector3(2f, 4f, 6f))
                    })
            });

        string entryName;
        long audioPathId;
        long animPathId;
        long rawTextPathId;
        AssetEditCommand audioCmd;
        AssetEditCommand animCmd;
        AssetEditCommand rawOptOutCmd;
        AssetEditCommand rawOptInCmd;

        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(sourceCopy);
            var sf = Assert.Single(am.assetsFileList);
            entryName = sf.fileName;

            var audio = sf.Objects.OfType<AudioClip>().First();
            var anim = sf.Objects.OfType<AnimationClip>().First();
            var text = sf.Objects.OfType<TextAsset>().First(t => t.m_Name == "notes");

            audioPathId = audio.m_PathID;
            animPathId = anim.m_PathID;
            rawTextPathId = text.m_PathID;

            audioCmd = AssetEditCommand.CreateReplaceAudioClip(audio, audioSpec, containerFilePath: sourceCopy);
            animCmd = AssetEditCommand.CreateModifyAnimationClip(anim, animSpec, containerFilePath: sourceCopy);

            byte[] untouchedRawText = text.GetRawData();
            rawOptOutCmd = AssetEditCommand.CreateReplaceRawObjectPayload(text, untouchedRawText, allowExperimental: false, containerFilePath: sourceCopy);
            rawOptInCmd = AssetEditCommand.CreateReplaceRawObjectPayload(text, untouchedRawText, allowExperimental: true, containerFilePath: sourceCopy);

            Assert.True(audioCmd.Validate(audio, sf).IsValid);
            Assert.True(animCmd.Validate(anim, sf).IsValid);

            var optOutVal = rawOptOutCmd.Validate(text, sf);
            Assert.False(optOutVal.IsValid);
            Assert.Equal(EditSupportLevel.Experimental, optOutVal.SupportLevel);

            var optInVal = rawOptInCmd.Validate(text, sf);
            Assert.True(optInVal.IsValid, optInVal.ToSummaryString());
            Assert.Equal(EditSupportLevel.Experimental, optInVal.SupportLevel);
        }

        // Unapproved Experimental raw payload is refused before writing
        Assert.Throws<InvalidOperationException>(() =>
            EditRoundTripVerifier.WritePatchedContainerCopy(sourceCopy, outPath, new[] { rawOptOutCmd }));
        Assert.False(File.Exists(outPath));

        // Approved AudioClip + AnimationClip + Raw payload edit round-trips cleanly
        EditRoundTripVerifier.WritePatchedContainerCopy(
            sourceCopy,
            outPath,
            new[] { audioCmd, animCmd, rawOptInCmd },
            UnityFsCompressionMode.Lz4HC);

        var report = EditRoundTripVerifier.VerifyRoundTrip(
            sourceCopy,
            outPath,
            new[]
            {
                new EditedObjectExpectation
                {
                    SerializedFileName = entryName,
                    PathId = audioPathId,
                    ExpectedClassId = ClassIDType.AudioClip,
                    AssertEditedObject = (obj, _) =>
                    {
                        var clip = Assert.IsType<AudioClip>(obj);
                        Assert.Equal(audioSpec.Channels, clip.m_Channels);
                        Assert.Equal(audioSpec.Frequency, clip.m_Frequency);
                        Assert.Equal(audioSpec.PayloadBytes, clip.m_AudioData.GetData());
                    }
                },
                new EditedObjectExpectation
                {
                    SerializedFileName = entryName,
                    PathId = animPathId,
                    ExpectedClassId = ClassIDType.AnimationClip,
                    AssertEditedObject = (obj, _) =>
                    {
                        var clip = Assert.IsType<AnimationClip>(obj);
                        Assert.Equal("fixture_move_edited", clip.m_Name);
                        Assert.Equal(30f, clip.m_SampleRate, precision: 3);
                    }
                },
                new EditedObjectExpectation
                {
                    SerializedFileName = entryName,
                    PathId = rawTextPathId,
                    ExpectedClassId = ClassIDType.TextAsset
                }
            });

        Assert.True(report.Passed, report.ToSummaryString());
        Assert.Equal(3, report.EditedObjectsVerified);
        Assert.Equal(report.TotalObjectsVerified - 3, report.UntouchedObjectsVerified);
    }

    [Fact]
    public void VerifyRoundTrip_DetectsUnexpectedMutationOnUntouchedObject()
    {
        using var temp = new TempTestDir("as-rt-detect-");
        string sourceCopy = CopyFixtureToTemp("6000.5/fixture/StandaloneWindows64/lz4/fixture", temp.Root, "src.bundle");
        string editedPath = Path.Combine(temp.Root, "edited.bundle");

        AssetEditCommand textCmd;
        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(sourceCopy);
            var sf = Assert.Single(am.assetsFileList);
            var ta = sf.Objects.OfType<TextAsset>().First(t => t.m_Name == "notes");
            textCmd = AssetEditCommand.CreateReplaceTextAsset(ta, "modified without declaring expectation", containerFilePath: sourceCopy);
        }

        EditRoundTripVerifier.WritePatchedContainerCopy(sourceCopy, editedPath, new[] { textCmd }, UnityFsCompressionMode.Lz4);

        // Claiming it was a no-op round-trip MUST fail and pinpoint the exact changed PathID!
        var noOpReport = EditRoundTripVerifier.VerifyNoOpRoundTrip(sourceCopy, editedPath);
        Assert.False(noOpReport.Passed);
        Assert.Contains(noOpReport.Issues, i => i.Code == "UNTOUCHED_BYTES_CHANGED" && i.PathId == textCmd.Target.PathId);
    }

    [Fact]
    public void VerifyRoundTrip_DetectsBundleNonSerializedSidecarCorruptionAndUnexpectedAddedEntries()
    {
        using var temp = new TempTestDir("as-rt-sidecar-verify-");
        string sourceCopy = CopyFixtureToTemp("6000.5/fixture/StandaloneWindows64/lz4/fixture", temp.Root, "src.bundle");

        // 1. Corrupt 1 byte inside the bundle's non-serialized .resS sidecar (or .resource if present)
        string corruptedSidecarBundle = Path.Combine(temp.Root, "corrupt_sidecar.bundle");
        string targetSidecarPath = string.Empty;
        string serializedEntryName;
        long textPathId;

        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(sourceCopy);
            var sf = Assert.Single(am.assetsFileList);
            serializedEntryName = sf.fileName;
            textPathId = sf.Objects.OfType<TextAsset>().First(t => t.m_Name == "notes").m_PathID;
        }

        // First create a base bundle guaranteed to contain a non-serialized .resS entry
        string baseWithSidecar = Path.Combine(temp.Root, "base_with_ress.bundle");
        UnityFsBundleRepacker.RepackBundle(
            sourceCopy,
            baseWithSidecar,
            (bundle, payload) =>
            {
                var existingSidecar = bundle.DirectoryNodes.FirstOrDefault(static n => (n.flags & 4) == 0);
                if (existingSidecar != null)
                {
                    targetSidecarPath = existingSidecar.path;
                    byte[] copy = payload.Slice(checked((int)existingSidecar.offset), checked((int)existingSidecar.size)).ToArray();
                    return new[] { new UnityFsEntryMutation(existingSidecar.path, copy) };
                }

                targetSidecarPath = serializedEntryName + ".resS";
                return new[] { new UnityFsEntryMutation(targetSidecarPath, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, FlagsIfAdded: 0u) };
            },
            UnityFsCompressionMode.Lz4);

        // Corrupt 1 byte in the non-serialized sidecar without touching any SerializedFile object
        UnityFsBundleRepacker.RepackBundle(
            baseWithSidecar,
            corruptedSidecarBundle,
            (bundle, payload) =>
            {
                var sidecarNode = bundle.DirectoryNodes.Single(n => string.Equals(n.path, targetSidecarPath, StringComparison.Ordinal));
                byte[] corrupted = payload.Slice(checked((int)sidecarNode.offset), checked((int)sidecarNode.size)).ToArray();
                corrupted[0] ^= 0xFF;
                return new[] { new UnityFsEntryMutation(sidecarNode.path, corrupted) };
            },
            UnityFsCompressionMode.Lz4);

        var noOpReport = EditRoundTripVerifier.VerifyNoOpRoundTrip(baseWithSidecar, corruptedSidecarBundle);
        Assert.False(noOpReport.Passed);
        Assert.Contains(noOpReport.Issues, i => i.Code == "BUNDLE_ENTRY_BYTES_CHANGED" && i.SerializedFileName == targetSidecarPath);

        // Even during an edit round-trip targeting a TextAsset (which must not alter .resS/.resource),
        // sidecar corruption MUST fail verification!
        var textEditReport = EditRoundTripVerifier.VerifyRoundTrip(
            baseWithSidecar,
            corruptedSidecarBundle,
            new[]
            {
                new EditedObjectExpectation
                {
                    SerializedFileName = serializedEntryName,
                    PathId = textPathId,
                    ExpectedClassId = ClassIDType.TextAsset
                }
            });
        Assert.False(textEditReport.Passed);
        Assert.Contains(textEditReport.Issues, i => i.Code == "BUNDLE_NONSERIALIZED_ENTRY_CHANGED" && i.SerializedFileName == targetSidecarPath);

        // 2. Appending an unexpected extra directory entry MUST fail both no-op and edit verification
        string rogueAddedBundle = Path.Combine(temp.Root, "rogue_added.bundle");
        UnityFsBundleRepacker.RepackBundle(
            baseWithSidecar,
            rogueAddedBundle,
            static (_, _) => new[] { new UnityFsEntryMutation("rogue_extra.bin", new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }, FlagsIfAdded: 0u) },
            UnityFsCompressionMode.Lz4);

        var rogueNoOp = EditRoundTripVerifier.VerifyNoOpRoundTrip(baseWithSidecar, rogueAddedBundle);
        Assert.False(rogueNoOp.Passed);
        Assert.Contains(rogueNoOp.Issues, i => i.Code == "BUNDLE_DIRECTORY_COUNT_MISMATCH");

        var rogueEdit = EditRoundTripVerifier.VerifyRoundTrip(
            baseWithSidecar,
            rogueAddedBundle,
            new[]
            {
                new EditedObjectExpectation
                {
                    SerializedFileName = serializedEntryName,
                    PathId = textPathId,
                    ExpectedClassId = ClassIDType.TextAsset
                }
            });
        Assert.False(rogueEdit.Passed);
        Assert.Contains(rogueEdit.Issues, i => i.Code == "BUNDLE_UNEXPECTED_ADDED_ENTRY" && i.SerializedFileName == "rogue_extra.bin");
    }

    [Fact]
    public void WritePatchedContainerCopy_DoesNotDeletePreExistingOutputOrSidecarOnFailure()
    {
        using var temp = new TempTestDir("as-rt-no-clobber-");

        // Case 1: Pre-existing main output file must remain intact when WritePatchedContainerCopy rejects overwrite
        string bundleSrc = CopyFixtureToTemp("6000.5/fixture/StandaloneWindows64/lz4/fixture", temp.Root, "src.bundle");
        string preExistingOut = Path.Combine(temp.Root, "existing_output.bundle");
        byte[] sentinelMain = Encoding.UTF8.GetBytes("DO-NOT-DELETE-EXISTING-MAIN-OUTPUT");
        File.WriteAllBytes(preExistingOut, sentinelMain);

        AssetEditCommand textCmd;
        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(bundleSrc);
            var sf = Assert.Single(am.assetsFileList);
            var ta = sf.Objects.OfType<TextAsset>().First(t => t.m_Name == "notes");
            textCmd = AssetEditCommand.CreateReplaceTextAsset(ta, "should not overwrite", containerFilePath: bundleSrc);
        }

        Assert.Throws<IOException>(() =>
            EditRoundTripVerifier.WritePatchedContainerCopy(bundleSrc, preExistingOut, new[] { textCmd }));
        Assert.True(File.Exists(preExistingOut));
        Assert.Equal(sentinelMain, File.ReadAllBytes(preExistingOut));

        // Case 2: Pre-existing sidecar file causes failure BEFORE main output is written ->
        // pre-existing sidecar must survive untouched and no partial main output is created
        string standaloneSrc = CopyFixtureWithSidecarsToTemp("6000.5/player-mono/sharedassets0.assets", temp.Root, "player_src");
        string outDir = Path.Combine(temp.Root, "player_out");
        Directory.CreateDirectory(outDir);
        string standaloneOut = Path.Combine(outDir, "sharedassets0.assets");
        string preExistingSidecar = Path.Combine(outDir, "sharedassets0.assets.resS");
        byte[] sentinelSidecar = Encoding.UTF8.GetBytes("DO-NOT-DELETE-EXISTING-SIDECAR");
        File.WriteAllBytes(preExistingSidecar, sentinelSidecar);

        byte[] px = Enumerable.Repeat((byte)0x55, 4 * 4 * 4).ToArray();
        var streamedSpec = Texture2DReplacementSpec.FromRgba32(4, 4, px, generateMipmaps: false, writeToStreamedResS: true);
        AssetEditCommand texCmd;
        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(standaloneSrc);
            var sf = Assert.Single(am.assetsFileList);
            var tex = sf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == 6L);
            texCmd = AssetEditCommand.CreateReplaceTexture2D(tex, streamedSpec, containerFilePath: standaloneSrc);
        }

        Assert.Throws<IOException>(() =>
            EditRoundTripVerifier.WritePatchedContainerCopy(standaloneSrc, standaloneOut, new[] { texCmd }));
        Assert.True(File.Exists(preExistingSidecar));
        Assert.Equal(sentinelSidecar, File.ReadAllBytes(preExistingSidecar));
        Assert.False(File.Exists(standaloneOut));
    }

    // =========================================================================
    // 3. Capability Matrix & Invariant Refusal Tests
    // =========================================================================

    [Fact]
    public void CapabilityRefusal_StrippedTypeTreeRawBundle_RefusesMonoBehaviourAndGenericFieldAsReadOnlyBeforeWrite()
    {
        using var temp = new TempTestDir("as-rt-raw-");
        string rawCopy = CopyFixtureToTemp("6000.5/fixture/StandaloneWindows64/raw-notypetree/fixture", temp.Root, "raw.bundle");
        string outPath = Path.Combine(temp.Root, "must_not_exist.bundle");
        byte[] beforeBytes = File.ReadAllBytes(rawCopy);

        AssetEditCommand mbCmd;
        AssetEditCommand genericCmd;

        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(rawCopy);
            var sf = Assert.Single(am.assetsFileList);
            Assert.DoesNotContain(sf.m_Types, static t => t.m_Type is { m_Nodes.Count: > 0 });

            var mb = sf.Objects.OfType<MonoBehaviour>().First();
            var tr = sf.Objects.OfType<Transform>().First();

            mbCmd = AssetEditCommand.CreateModifyMonoBehaviourField(mb, "intValue", "42", containerFilePath: rawCopy);
            genericCmd = AssetEditCommand.CreateGenericSerializedField(tr, "m_LocalPosition.x", "5.0", containerFilePath: rawCopy);

            var mbValidation = mbCmd.Validate(mb, sf);
            Assert.False(mbValidation.IsValid);
            Assert.Equal(EditSupportLevel.ReadOnly, mbValidation.SupportLevel);
            Assert.Contains(mbValidation.Issues, i => i.Code == "CAPABILITY_READ_ONLY");

            var genericValidation = genericCmd.Validate(tr, sf);
            Assert.False(genericValidation.IsValid);
            Assert.Equal(EditSupportLevel.ReadOnly, genericValidation.SupportLevel);
            Assert.Contains(genericValidation.Issues, i => i.Code == "CAPABILITY_READ_ONLY");
        }

        // Refused BEFORE any bytes are written
        Assert.Throws<InvalidOperationException>(() =>
            EditRoundTripVerifier.WritePatchedContainerCopy(rawCopy, outPath, new[] { mbCmd }));
        Assert.False(File.Exists(outPath));

        Assert.Throws<InvalidOperationException>(() =>
            EditRoundTripVerifier.WritePatchedContainerCopy(rawCopy, outPath, new[] { genericCmd }));
        Assert.False(File.Exists(outPath));
        Assert.Equal(beforeBytes, File.ReadAllBytes(rawCopy));

        // Extracted TypeTree bundle without external typetrees.bin attached must also refuse MonoBehaviour / generic edits
        string extractedCopy = CopyFixtureToTemp("6000.5/fixture/StandaloneWindows64/extracted/fixture", temp.Root, "extracted.bundle");
        using (var extAm = CreateIsolatedManager())
        {
            extAm.LoadFiles(extractedCopy);
            var extSf = Assert.Single(extAm.assetsFileList);
            Assert.True(extSf.ExternalTypeTreeCount > 0);
            var extMb = extSf.Objects.OfType<MonoBehaviour>().First();
            var extCmd = AssetEditCommand.CreateModifyMonoBehaviourField(extMb, "intValue", "7", containerFilePath: extractedCopy);
            var extVal = extCmd.Validate(extMb, extSf);
            Assert.False(extVal.IsValid);
            Assert.Equal(EditSupportLevel.ReadOnly, extVal.SupportLevel);
        }
    }

    [Fact]
    public void ValidationRefusal_InvalidTransformMaterialTextureTextAndTypeTreeValues_BlockedBeforeAnyWrite()
    {
        using var temp = new TempTestDir("as-rt-invalid-");
        string sourceCopy = CopyFixtureToTemp("6000.5/fixture/StandaloneWindows64/lz4/fixture", temp.Root, "source.bundle");
        string outPath = Path.Combine(temp.Root, "refused.bundle");

        var invalidCommands = new List<AssetEditCommand>();

        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(sourceCopy);
            var sf = Assert.Single(am.assetsFileList);

            var tr = sf.Objects.OfType<Transform>().First();
            var mat = sf.Objects.OfType<Material>().First(m => m.m_Name == "fixture_standard");
            var tex = sf.Objects.OfType<Texture2D>().First(t => t.m_Name == "tex_rgba32");
            var ta = sf.Objects.OfType<TextAsset>().First(t => t.m_Name == "notes");
            var mb = FindRichMonoBehaviour(sf);

            // 1. NaN / Infinity Transform position, scale, and degenerate rotation
            var nanPosCmd = AssetEditCommand.CreateModifyTransform(tr, new TransformEditSpec { LocalPosition = new Vector3(float.NaN, 0f, 0f) }, containerFilePath: sourceCopy);
            var infScaleCmd = AssetEditCommand.CreateModifyTransform(tr, new TransformEditSpec { LocalScale = new Vector3(1f, float.PositiveInfinity, 1f) }, containerFilePath: sourceCopy);
            var zeroRotCmd = AssetEditCommand.CreateModifyTransform(tr, new TransformEditSpec { LocalRotation = new Quaternion(0f, 0f, 0f, 0f) }, containerFilePath: sourceCopy);
            Assert.False(nanPosCmd.Validate(tr, sf).IsValid);
            Assert.False(infScaleCmd.Validate(tr, sf).IsValid);
            Assert.False(zeroRotCmd.Validate(tr, sf).IsValid);

            // 2. NaN / Infinity Material float & color
            var nanMatFloat = AssetEditCommand.CreateModifyMaterialProperty(mat, new MaterialEditSpec
            {
                Floats = new Dictionary<string, float> { ["_Metallic"] = float.NaN }
            }, containerFilePath: sourceCopy);
            var infMatColor = AssetEditCommand.CreateModifyMaterialProperty(mat, new MaterialEditSpec
            {
                Colors = new Dictionary<string, Color> { ["_Color"] = new Color(1f, float.NegativeInfinity, 0f, 1f) }
            }, containerFilePath: sourceCopy);
            Assert.False(nanMatFloat.Validate(mat, sf).IsValid);
            Assert.False(infMatColor.Validate(mat, sf).IsValid);

            // 3. Invalid Texture2D dims (zero, negative, oversized), invalid format, and mismatched uncompressed length
            var badTexZero = AssetEditCommand.CreateReplaceTexture2D(tex, new Texture2DEditRequest(0, 16, TextureFormat.RGBA32, new byte[64]), containerFilePath: sourceCopy);
            var badTexHuge = AssetEditCommand.CreateReplaceTexture2D(tex, new Texture2DEditRequest(32768, 16, TextureFormat.RGBA32, new byte[64]), containerFilePath: sourceCopy);
            var badTexFormat = AssetEditCommand.CreateReplaceTexture2D(tex, new Texture2DEditRequest(4, 4, (TextureFormat)99999, new byte[64]), containerFilePath: sourceCopy);
            var badTexLength = AssetEditCommand.CreateReplaceTexture2D(tex, new Texture2DEditRequest(4, 4, TextureFormat.RGBA32, new byte[12]), containerFilePath: sourceCopy);
            Assert.False(badTexZero.Validate(tex, sf).IsValid);
            Assert.False(badTexHuge.Validate(tex, sf).IsValid);
            Assert.False(badTexFormat.Validate(tex, sf).IsValid);
            Assert.False(badTexLength.Validate(tex, sf).IsValid);

            // 4. Invalid UTF-8 bytes when requireValidUtf8 is set
            var badUtf8Cmd = AssetEditCommand.CreateReplaceTextAsset(ta, new byte[] { 0xFF, 0xFE, 0x80 }, requireValidUtf8: true, containerFilePath: sourceCopy);
            var utf8Result = badUtf8Cmd.Validate(ta, sf);
            Assert.False(utf8Result.IsValid);
            Assert.Contains(utf8Result.Issues, i => i.Code == "INVALID_UTF8");

            // 5. TypeTree MonoBehaviour validation: nonexistent field, NaN float, overflow byte, out-of-range array index
            var missingFieldCmd = AssetEditCommand.CreateModifyMonoBehaviourField(mb, "nonExistentField", "123", containerFilePath: sourceCopy);
            var nanFieldCmd = AssetEditCommand.CreateModifyMonoBehaviourField(mb, "floatValue", "NaN", containerFilePath: sourceCopy);
            var overflowFieldCmd = AssetEditCommand.CreateModifyMonoBehaviourField(mb, "smallByte", "999", containerFilePath: sourceCopy);
            var badIndexCmd = AssetEditCommand.CreateModifyMonoBehaviourField(mb, "names[99]", "oops", containerFilePath: sourceCopy);
            Assert.False(missingFieldCmd.Validate(mb, sf).IsValid);
            Assert.False(nanFieldCmd.Validate(mb, sf).IsValid);
            Assert.False(overflowFieldCmd.Validate(mb, sf).IsValid);
            Assert.False(badIndexCmd.Validate(mb, sf).IsValid);

            invalidCommands.AddRange(new[]
            {
                nanPosCmd, infScaleCmd, zeroRotCmd, nanMatFloat, infMatColor,
                badTexZero, badTexHuge, badTexFormat, badTexLength,
                badUtf8Cmd, missingFieldCmd, nanFieldCmd, overflowFieldCmd, badIndexCmd
            });
        }

        // Every single invalid command must throw BEFORE creating output
        foreach (var badCmd in invalidCommands)
        {
            Assert.Throws<InvalidOperationException>(() =>
                EditRoundTripVerifier.WritePatchedContainerCopy(sourceCopy, outPath, new[] { badCmd }));
            Assert.False(File.Exists(outPath));
        }
    }

    [Fact]
    public void CapabilityRegistry_RefusesUnsupportedFormatsCompressionsStoragesEndiannessAndBounds()
    {
        var reg = AssetEditCapabilityRegistry.Default;

        // Legacy formats (fmt 17/21) are now supported; unsupported formats and mismatched SharedTypeTrees remain ReadOnly.
        var fmt17 = reg.Assess(ClassIDType.TextAsset, "5.6.7f1", SerializedFileFormatVersion.RefactorTypeData, true, ContainerCompressionKind.Lz4, ContainerStorageKind.UnityFsBundle, AssetEditCommandKind.ReplaceTextAsset);
        Assert.Equal(EditSupportLevel.Supported, fmt17.SupportLevel);

        var fmt21 = reg.Assess(ClassIDType.Material, "2019.4.41f2", SerializedFileFormatVersion.StoresTypeDependencies, true, ContainerCompressionKind.Lz4, ContainerStorageKind.UnityFsBundle, AssetEditCommandKind.ModifyMaterialProperty);
        Assert.Equal(EditSupportLevel.Supported, fmt21.SupportLevel);

        var fmt28 = reg.Assess(ClassIDType.TextAsset, "7000.0.0a22", SerializedFileFormatVersion.SharedTypeTrees, true, ContainerCompressionKind.Lz4, ContainerStorageKind.UnityFsBundle, AssetEditCommandKind.ReplaceTextAsset);
        Assert.Equal(EditSupportLevel.Supported, fmt28.SupportLevel);
        foreach (int unsupported in new[] { 24, 25, 27, 29 })
        {
            var assessment = reg.Assess(ClassIDType.TextAsset, "7000.0.0a22", (SerializedFileFormatVersion)unsupported,
                true, ContainerCompressionKind.Lz4, ContainerStorageKind.UnityFsBundle, AssetEditCommandKind.ReplaceTextAsset);
            Assert.Equal(EditSupportLevel.ReadOnly, assessment.SupportLevel);
        }
        Assert.Equal(EditSupportLevel.ReadOnly, reg.Assess(fmt28.Query with { UnityVersion = "6000.7.1f1" }).SupportLevel);

        // Zstd repacking is now natively supported; other unsupported compression kinds remain ReadOnly
        var zstdComp = reg.Assess(ClassIDType.TextAsset, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, true, ContainerCompressionKind.Zstd, ContainerStorageKind.UnityFsBundle, AssetEditCommandKind.ReplaceTextAsset);
        Assert.Equal(EditSupportLevel.Supported, zstdComp.SupportLevel);

        foreach (var badComp in new[] { ContainerCompressionKind.Unknown, ContainerCompressionKind.Lzham, ContainerCompressionKind.GZip, ContainerCompressionKind.Brotli })
        {
            var res = reg.Assess(ClassIDType.TextAsset, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, true, badComp, ContainerStorageKind.UnityFsBundle, AssetEditCommandKind.ReplaceTextAsset);
            Assert.Equal(EditSupportLevel.ReadOnly, res.SupportLevel);
            Assert.NotEmpty(res.Reason);
        }

        // Single-level legacy UnityWeb/UnityRaw is supported; multi-level legacy and unsupported storage kinds remain ReadOnly
        var validLegacyRaw = reg.Assess(ClassIDType.TextAsset, "5.6.7f1", SerializedFileFormatVersion.RefactorTypeData, true, ContainerCompressionKind.None, ContainerStorageKind.LegacyUnityWebOrRaw, AssetEditCommandKind.ReplaceTextAsset);
        Assert.Equal(EditSupportLevel.Supported, validLegacyRaw.SupportLevel);
        Assert.Equal(EditSupportLevel.ReadOnly, reg.Assess(validLegacyRaw.Query with { IsMultiLevelLegacyBundle = true }).SupportLevel);

        foreach (var badStorage in new[]
        {
            ContainerStorageKind.StreamingOnly,
            ContainerStorageKind.EncryptedUnityFsReadOnly,
            ContainerStorageKind.WebFile,
            ContainerStorageKind.ArchiveContainer,
            ContainerStorageKind.Unknown
        })
        {
            var res = reg.Assess(ClassIDType.TextAsset, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, true, ContainerCompressionKind.None, badStorage, AssetEditCommandKind.ReplaceTextAsset);
            Assert.Equal(EditSupportLevel.ReadOnly, res.SupportLevel);
        }

        // Big-endian edits are supported across legacy and modern formats for specialized editors
        var bigEndianText = reg.Assess(ClassIDType.TextAsset, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, true, ContainerCompressionKind.None, ContainerStorageKind.StandaloneSerializedFile, AssetEditCommandKind.ReplaceTextAsset, isLittleEndian: false);
        Assert.Equal(EditSupportLevel.Supported, bigEndianText.SupportLevel);

        var bigEndianTransformSupported = reg.Assess(ClassIDType.Transform, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, true, ContainerCompressionKind.None, ContainerStorageKind.StandaloneSerializedFile, AssetEditCommandKind.ModifyTransform, isLittleEndian: false);
        Assert.Equal(EditSupportLevel.Supported, bigEndianTransformSupported.SupportLevel);

        var bigEndianLegacy17 = reg.Assess(ClassIDType.Transform, "5.6.7f1", SerializedFileFormatVersion.RefactorTypeData, true, ContainerCompressionKind.None, ContainerStorageKind.StandaloneSerializedFile, AssetEditCommandKind.ModifyTransform, isLittleEndian: false);
        Assert.Equal(EditSupportLevel.Supported, bigEndianLegacy17.SupportLevel);

        var bigEndianLegacy21 = reg.Assess(ClassIDType.Transform, "2019.4.41f2", SerializedFileFormatVersion.StoresTypeDependencies, true, ContainerCompressionKind.None, ContainerStorageKind.StandaloneSerializedFile, AssetEditCommandKind.ModifyTransform, isLittleEndian: false);
        Assert.Equal(EditSupportLevel.Supported, bigEndianLegacy21.SupportLevel);

        var noTarget = reg.Assess(ClassIDType.TextAsset, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, true, ContainerCompressionKind.None, ContainerStorageKind.StandaloneSerializedFile, AssetEditCommandKind.ReplaceTextAsset, targetPlatform: BuildTarget.NoTarget);
        Assert.Equal(EditSupportLevel.ReadOnly, noTarget.SupportLevel);

        var negativeBounds = reg.Assess(ClassIDType.TextAsset, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, true, ContainerCompressionKind.None, ContainerStorageKind.StandaloneSerializedFile, AssetEditCommandKind.ReplaceTextAsset, objectByteOffset: -16, objectByteSize: 64, containerByteLength: 4096);
        Assert.Equal(EditSupportLevel.ReadOnly, negativeBounds.SupportLevel);

        var outOfBounds = reg.Assess(ClassIDType.TextAsset, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, true, ContainerCompressionKind.None, ContainerStorageKind.StandaloneSerializedFile, AssetEditCommandKind.ReplaceTextAsset, objectByteOffset: 4080, objectByteSize: 64, containerByteLength: 4096);
        Assert.Equal(EditSupportLevel.ReadOnly, outOfBounds.SupportLevel);

        var zeroOffsetOverflow = reg.Assess(ClassIDType.TextAsset, "6000.5.10f1", SerializedFileFormatVersion.ExtractableTypeTree, true, ContainerCompressionKind.None, ContainerStorageKind.StandaloneSerializedFile, AssetEditCommandKind.ReplaceTextAsset, objectByteOffset: 0, objectByteSize: 8192, containerByteLength: 4096);
        Assert.Equal(EditSupportLevel.ReadOnly, zeroOffsetOverflow.SupportLevel);

        // Real Unity 5.6 bundle object mutation is now supported and writes a verified copy
        using var temp = new TempTestDir("as-rt-fmt17-");
        string legacyBundle = CopyFixtureToTemp("5.6/fixture/StandaloneWindows64/lz4/fixture", temp.Root, "legacy56.bundle");
        string outLegacy = Path.Combine(temp.Root, "edited_legacy56.bundle");

        AssetEditCommand legacyCmd;
        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(legacyBundle);
            var sf = Assert.Single(am.assetsFileList);
            var ta = sf.Objects.OfType<TextAsset>().First();
            legacyCmd = AssetEditCommand.CreateReplaceTextAsset(ta, "supported legacy edit", containerFilePath: legacyBundle);
            var val = legacyCmd.Validate(ta, sf);
            Assert.True(val.IsValid, val.ToSummaryString());
            Assert.Equal(EditSupportLevel.Supported, val.SupportLevel);
        }

        var legacyPatch = EditRoundTripVerifier.WritePatchedContainerCopy(legacyBundle, outLegacy, new[] { legacyCmd });
        Assert.Equal(1, legacyPatch.AppliedCommandCount);
        Assert.True(File.Exists(outLegacy));

        // Split archive file probe returns SplitArchive -> ReadOnly
        string splitFile = Path.Combine(temp.Root, "level0.split0");
        File.WriteAllBytes(splitFile, new byte[64]);
        var splitProbe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(splitFile);
        Assert.Equal(ContainerStorageKind.SplitArchive, splitProbe.StorageKind);

        var splitWithoutLogicalLength = reg.Assess(
            ClassIDType.TextAsset,
            "6000.5.10f1",
            SerializedFileFormatVersion.ExtractableTypeTree,
            true,
            ContainerCompressionKind.None,
            ContainerStorageKind.SplitArchive,
            AssetEditCommandKind.ReplaceTextAsset,
            containerByteLength: 0);
        Assert.Equal(EditSupportLevel.ReadOnly, splitWithoutLogicalLength.SupportLevel);

        var splitWithLogicalLength = reg.Assess(
            ClassIDType.TextAsset,
            "6000.5.10f1",
            SerializedFileFormatVersion.ExtractableTypeTree,
            true,
            ContainerCompressionKind.None,
            ContainerStorageKind.SplitArchive,
            AssetEditCommandKind.ReplaceTextAsset,
            objectByteOffset: 16,
            objectByteSize: 16,
            containerByteLength: 64);
        Assert.NotEqual(EditSupportLevel.ReadOnly, splitWithLogicalLength.SupportLevel);
    }

    // =========================================================================
    // 4. Command History Undo/Redo & Coalescing Round-Trip
    // =========================================================================

    [Fact]
    public void CommandHistory_StageUndoRedoCoalesceAndInverseRoundTrip_RestoresExactBeforeState()
    {
        using var temp = new TempTestDir("as-rt-history-");
        string sourceCopy = CopyFixtureToTemp("6000.5/fixture/StandaloneWindows64/lz4/fixture", temp.Root, "source.bundle");
        string editedPath = Path.Combine(temp.Root, "step1_edited.bundle");
        string revertedPath = Path.Combine(temp.Root, "step2_reverted.bundle");

        var history = new AssetEditCommandHistory();
        Assert.False(history.CanUndo);
        Assert.False(history.CanRedo);
        Assert.False(history.HasPendingEdits);

        AssetEditCommand textCmd1;
        AssetEditCommand textCmd2;
        AssetEditCommand transformCmd1;
        AssetEditCommand transformCmd2;
        long textPathId;
        long trPathId;
        string entryName;

        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(sourceCopy);
            var sf = Assert.Single(am.assetsFileList);
            entryName = sf.fileName;
            var ta = sf.Objects.OfType<TextAsset>().First(t => t.m_Name == "notes");
            var tr = sf.Objects.OfType<Transform>().First();
            textPathId = ta.m_PathID;
            trPathId = tr.m_PathID;

            textCmd1 = AssetEditCommand.CreateReplaceTextAsset(ta, "first staged version", containerFilePath: sourceCopy);
            textCmd2 = AssetEditCommand.CreateReplaceTextAsset(ta, "second coalesced version", containerFilePath: sourceCopy);
            transformCmd1 = AssetEditCommand.CreateModifyTransform(tr, new TransformEditSpec { LocalPosition = new Vector3(1f, 2f, 3f) }, containerFilePath: sourceCopy);
            transformCmd2 = AssetEditCommand.CreateModifyTransform(tr, new TransformEditSpec { LocalScale = new Vector3(4f, 5f, 6f) }, containerFilePath: sourceCopy);
        }

        // Stage 4 commands in memory without touching disk
        history.Stage(textCmd1);
        history.Stage(textCmd2);
        history.Stage(transformCmd1);
        history.Stage(transformCmd2);

        Assert.Equal(4, history.ActiveCount);
        Assert.True(history.CanUndo);
        Assert.False(history.CanRedo);
        Assert.Equal(2, history.GetAffectedTargets().Count);
        Assert.Single(history.GetAffectedContainerPaths());

        // Coalescing merges the two TextAsset replacements AND merges the Transform position+scale edits
        // while retaining the initial BeforeState SHA-256 and final AfterState
        var coalesced = history.GetCoalescedCommands();
        Assert.Equal(2, coalesced.Count);
        var coalescedText = Assert.Single(coalesced, c => c.Kind == AssetEditCommandKind.ReplaceTextAsset);
        Assert.Equal(textCmd1.BeforeState.PayloadSha256, coalescedText.BeforeState.PayloadSha256);
        Assert.Equal(textCmd2.AfterState.PayloadSha256, coalescedText.AfterState.PayloadSha256);

        var coalescedTr = Assert.Single(coalesced, c => c.Kind == AssetEditCommandKind.ModifyTransform);
        var mergedSpec = Assert.IsType<TransformEditSpec>(coalescedTr.AfterState.TypedValue);
        Assert.Equal(new Vector3(1f, 2f, 3f), mergedSpec.LocalPosition);
        Assert.Equal(new Vector3(4f, 5f, 6f), mergedSpec.LocalScale);

        // Undo 2 commands -> Redo 1 -> Undo 1 -> Redo 2 restores exact 4-command queue
        Assert.Same(transformCmd2, history.Undo());
        Assert.Same(transformCmd1, history.Undo());
        Assert.Equal(2, history.ActiveCount);
        Assert.Equal(2, history.RedoCount);
        Assert.True(history.CanRedo);

        Assert.Same(transformCmd1, history.Redo());
        Assert.Equal(3, history.ActiveCount);
        Assert.Same(transformCmd2, history.Redo());
        Assert.Equal(4, history.ActiveCount);
        Assert.False(history.CanRedo);

        // Apply coalesced edits to disk and verify round-trip
        EditRoundTripVerifier.WritePatchedContainerCopy(sourceCopy, editedPath, coalesced, UnityFsCompressionMode.Lz4);
        var editReport = EditRoundTripVerifier.VerifyRoundTrip(
            sourceCopy,
            editedPath,
            new[]
            {
                new EditedObjectExpectation
                {
                    SerializedFileName = entryName,
                    PathId = textPathId,
                    ExpectedClassId = ClassIDType.TextAsset,
                    AssertEditedObject = (obj, _) =>
                        Assert.Equal("second coalesced version", Encoding.UTF8.GetString(Assert.IsType<TextAsset>(obj).m_Script))
                },
                new EditedObjectExpectation
                {
                    SerializedFileName = entryName,
                    PathId = trPathId,
                    ExpectedClassId = ClassIDType.Transform,
                    AssertEditedObject = (obj, _) =>
                    {
                        var tr = Assert.IsAssignableFrom<Transform>(obj);
                        Assert.Equal(new Vector3(1f, 2f, 3f), tr.m_LocalPosition);
                        Assert.Equal(new Vector3(4f, 5f, 6f), tr.m_LocalScale);
                    }
                }
            });
        Assert.True(editReport.Passed, editReport.ToSummaryString());

        // Apply inverse commands (undoing the applied edits) to editedPath -> must restore EVERY object
        // bit-for-bit identical to the original sourceCopy!
        var inverseCommands = new List<AssetEditCommand>();
        using (var editedAm = CreateIsolatedManager())
        {
            editedAm.LoadFiles(editedPath);
            var sf = Assert.Single(editedAm.assetsFileList);
            foreach (var cmd in coalesced.Reverse())
            {
                var inv = cmd.CreateInverseCommand();
                Assert.NotNull(inv);

                // Rebind Target SHA-256 to the currently written edited object
                var editedObj = sf.ObjectsDic[inv!.Target.PathId];
                var liveTarget = AssetEditTarget.FromObject(editedObj, containerFilePath: editedPath);
                inverseCommands.Add(new AssetEditCommand(
                    inv.Kind,
                    liveTarget,
                    inv.FieldPath,
                    inv.BeforeState,
                    inv.AfterState,
                    inv.Description,
                    externalTypeTree: inv.ExternalTypeTree,
                    allowExperimental: inv.AllowExperimental));
            }
        }

        EditRoundTripVerifier.WritePatchedContainerCopy(editedPath, revertedPath, inverseCommands, UnityFsCompressionMode.Lz4);
        var revertReport = EditRoundTripVerifier.VerifyNoOpRoundTrip(sourceCopy, revertedPath);
        Assert.True(revertReport.Passed, revertReport.ToSummaryString());
        Assert.Equal(revertReport.TotalObjectsVerified, revertReport.UntouchedObjectsVerified);

        history.Clear();
        Assert.Equal(0, history.ActiveCount);
        Assert.Equal(0, history.RedoCount);
    }

    [Fact]
    public void CommandHistory_MergesMaterialEditSpecsWithoutDataLossAndUsesOsAwareTargetCaseSensitivity()
    {
        using var temp = new TempTestDir("as-rt-mat-coalesce-");
        string sourceCopy = CopyFixtureToTemp("6000.5/fixture/StandaloneWindows64/lz4/fixture", temp.Root, "source.bundle");
        string outPath = Path.Combine(temp.Root, "merged_material.bundle");

        string entryName;
        long matPathId;
        AssetEditCommand matCmd1;
        AssetEditCommand matCmd2;

        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(sourceCopy);
            var sf = Assert.Single(am.assetsFileList);
            entryName = sf.fileName;
            var mat = sf.Objects.OfType<Material>().Single(m => m.m_Name == "fixture_standard");
            matPathId = mat.m_PathID;

            // Both commands intentionally share an explicit FieldPath while modifying distinct MaterialEditSpec properties
            matCmd1 = AssetEditCommand.CreateModifyMaterialProperty(
                mat,
                new MaterialEditSpec
                {
                    Floats = new Dictionary<string, float>
                    {
                        ["_Metallic"] = 0.75f,
                        ["_Glossiness"] = 0.25f
                    },
                    Colors = new Dictionary<string, Color>
                    {
                        ["_Color"] = new Color(0.2f, 0.4f, 0.6f, 1.0f)
                    },
                    AddValidKeywords = new[] { "_EMISSION", "_TEMP_KW" },
                    CustomRenderQueue = 2400
                },
                fieldPath: "m_SavedProperties",
                containerFilePath: sourceCopy);

            matCmd2 = AssetEditCommand.CreateModifyMaterialProperty(
                mat,
                new MaterialEditSpec
                {
                    Floats = new Dictionary<string, float>
                    {
                        ["_Glossiness"] = 0.875f // override _Glossiness, must preserve _Metallic and _Color!
                    },
                    EnableInstancingVariants = true,
                    RemoveValidKeywords = new[] { "_TEMP_KW" }
                },
                fieldPath: "m_SavedProperties",
                containerFilePath: sourceCopy);
        }

        var history = new AssetEditCommandHistory();
        history.Stage(matCmd1);
        history.Stage(matCmd2);

        var coalesced = history.GetCoalescedCommands();
        var merged = Assert.Single(coalesced);
        Assert.Equal(matCmd1.BeforeState.PayloadSha256, merged.BeforeState.PayloadSha256);

        var mergedSpec = Assert.IsType<MaterialEditSpec>(merged.AfterState.TypedValue);
        Assert.NotNull(mergedSpec.Floats);
        Assert.Equal(0.75f, mergedSpec.Floats!["_Metallic"], precision: 5);
        Assert.Equal(0.875f, mergedSpec.Floats["_Glossiness"], precision: 5);
        Assert.NotNull(mergedSpec.Colors);
        Assert.True(mergedSpec.Colors!.ContainsKey("_Color"));
        Assert.Equal(2400, mergedSpec.CustomRenderQueue);
        Assert.True(mergedSpec.EnableInstancingVariants);
        Assert.Contains("_EMISSION", mergedSpec.AddValidKeywords!);
        Assert.DoesNotContain("_TEMP_KW", mergedSpec.AddValidKeywords!);
        Assert.Contains("_TEMP_KW", mergedSpec.RemoveValidKeywords!);

        // Apply merged command to real Unity 6000.5 bundle and verify EVERY merged property survived round-trip
        EditRoundTripVerifier.WritePatchedContainerCopy(sourceCopy, outPath, coalesced, UnityFsCompressionMode.Lz4);
        var report = EditRoundTripVerifier.VerifyRoundTrip(
            sourceCopy,
            outPath,
            new[]
            {
                new EditedObjectExpectation
                {
                    SerializedFileName = entryName,
                    PathId = matPathId,
                    ExpectedClassId = ClassIDType.Material,
                    AssertEditedObject = (obj, _) =>
                    {
                        var mat = Assert.IsType<Material>(obj);
                        Assert.Equal(0.75f, mat.m_SavedProperties.m_Floats.Single(kv => kv.Key == "_Metallic").Value, precision: 5);
                        Assert.Equal(0.875f, mat.m_SavedProperties.m_Floats.Single(kv => kv.Key == "_Glossiness").Value, precision: 5);
                        Assert.Equal(2400, mat.m_CustomRenderQueue);
                        Assert.True(mat.m_EnableInstancingVariants);
                    }
                }
            });
        Assert.True(report.Passed, report.ToSummaryString());

        // OS-aware target path case sensitivity in GetAffectedTargets()
        var caseHistory = new AssetEditCommandHistory();
        var snap = AssetEditStateSnapshot.FromBytes(new byte[] { 1 }, "snap");
        var targetUpper = new AssetEditTarget { ContainerFilePath = Path.Combine(temp.Root, "CaseDir", "Pack.bundle"), SerializedFileName = "CAB-1", PathId = 10, ClassId = ClassIDType.TextAsset };
        var targetLower = new AssetEditTarget { ContainerFilePath = Path.Combine(temp.Root, "casedir", "pack.bundle"), SerializedFileName = "CAB-1", PathId = 10, ClassId = ClassIDType.TextAsset };
        caseHistory.Stage(new AssetEditCommand(AssetEditCommandKind.ReplaceTextAsset, targetUpper, "m_Script", snap, snap));
        caseHistory.Stage(new AssetEditCommand(AssetEditCommandKind.ReplaceTextAsset, targetLower, "m_Script", snap, snap));

        int expectedDistinctTargets = SafePathValidator.IsCaseSensitiveHost ? 2 : 1;
        Assert.Equal(expectedDistinctTargets, caseHistory.GetAffectedTargets().Count);
        Assert.Equal(expectedDistinctTargets, caseHistory.GetAffectedContainerPaths().Count);
    }

    // =========================================================================
    // 5. Pre-Write EditImpactPreviewService Tests on Real Unity Fixtures
    // =========================================================================

    [Fact]
    public void EditImpactPreviewService_RealUnityFixture_ReportsProvenConsumersSeparatesHeuristicsDetectsHashDriftAndBlocksReadOnly()
    {
        using var temp = new TempTestDir("as-rt-preview-");
        string bundleCopy = CopyFixtureToTemp("6000.5/fixture/StandaloneWindows64/lz4/fixture", temp.Root, "fixture.bundle");
        string rawCopy = CopyFixtureToTemp("6000.5/fixture/StandaloneWindows64/raw-notypetree/fixture", temp.Root, "raw.bundle");

        var fingerprints = EditImpactPreviewService.CaptureSourceFileFingerprints(new[] { bundleCopy, rawCopy });

        using (var am = CreateIsolatedManager())
        {
            am.LoadFiles(bundleCopy);
            var sf = Assert.Single(am.assetsFileList);
            var graph = AssetDependencyGraph.Build(
                am.assetsFileList,
                new DependencyGraphBuildOptions
                {
                    BaseDirectory = temp.Root,
                    IncludeHeuristicMatches = true
                });

            var texRgba32 = sf.Objects.OfType<Texture2D>().Single(t => t.m_Name == "tex_rgba32");
            var fixtureMat = sf.Objects.OfType<Material>().Single(m => m.m_Name == "fixture_standard");

            byte[] pixels = Enumerable.Repeat((byte)0x99, 4 * 4 * 4).ToArray();
            var texCmd = AssetEditCommand.CreateReplaceTexture2D(
                texRgba32,
                Texture2DReplacementSpec.FromRgba32(4, 4, pixels, generateMipmaps: false, writeToStreamedResS: false),
                containerFilePath: bundleCopy,
                baseDirectory: temp.Root);
            var matCmd = AssetEditCommand.CreateModifyMaterialProperty(
                fixtureMat,
                new MaterialEditSpec { CustomRenderQueue = 2500 },
                containerFilePath: bundleCopy,
                baseDirectory: temp.Root);

            // 1. Clean pre-write preview: CanCommit == true, proven consumers reported, JSON v1 valid
            var preview = EditImpactPreviewService.GeneratePreview(
                new[] { texCmd, matCmd },
                am.assetsFileList,
                graph,
                new EditImpactPreviewOptions
                {
                    BaseDirectory = temp.Root,
                    ExpectedSourceFileSha256ByPath = fingerprints
                });

            Assert.Equal(PreWriteEditImpactPreview.CurrentSchemaVersion, preview.SchemaVersion);
            Assert.True(preview.CanCommit, preview.ToSummaryString());
            Assert.Empty(preview.BlockingIssues);
            Assert.Equal(2, preview.CommandValidations.Count);
            Assert.All(preview.CommandValidations, static v =>
            {
                Assert.True(v.IsValid);
                Assert.Equal(EditSupportLevel.Supported, v.SupportLevel);
            });
            Assert.Contains(preview.CommandValidations, v => v.Kind == AssetEditCommandKind.ReplaceTexture2D && v.MappedImpactOperation == ImpactOperationKind.Replace);
            Assert.Contains(preview.CommandValidations, v => v.Kind == AssetEditCommandKind.ModifyMaterialProperty && v.MappedImpactOperation == ImpactOperationKind.Modify);

            // Source file hash check matched
            var bundleHashCheck = Assert.Single(preview.SourceFileHashChecks, h => string.Equals(Path.GetFullPath(h.FilePath), Path.GetFullPath(bundleCopy), SafePathValidator.PathComparison));
            Assert.Equal(SourceFileHashCheckStatus.Matched, bundleHashCheck.Status);

            // Proven consumers for tex_rgba32 -> fixture_mat -> MeshRenderer / SkinnedMeshRenderer -> FixtureRoot
            Assert.Contains(preview.AllProvenDirectConsumers, n => n.Type == ClassIDType.Material && n.Name == "fixture_mat");
            Assert.Contains(preview.AllProvenTransitiveConsumers, n => n.Type == ClassIDType.MeshRenderer);
            Assert.Contains(preview.AllProvenTransitiveConsumers, n => n.Type == ClassIDType.GameObject && n.Name == "FixtureRoot");

            // Heuristic edges NEVER leak into proven consumers
            Assert.All(preview.AllHeuristicAssociations, static e => Assert.Equal(DependencyEvidenceKind.HeuristicMatch, e.EvidenceKind));
            Assert.All(preview.ImpactReports, static r =>
            {
                Assert.All(r.HeuristicAssociations, static e => Assert.False(e.IsProven));
            });

            // Structured JSON & summary output
            string summary = preview.ToSummaryString();
            Assert.Contains("CanCommit=True", summary, StringComparison.Ordinal);
            using var jsonDoc = JsonDocument.Parse(preview.ToJson());
            Assert.Equal(1, jsonDoc.RootElement.GetProperty("SchemaVersion").GetInt32());
            Assert.True(jsonDoc.RootElement.GetProperty("CanCommit").GetBoolean());
            Assert.Equal(2, jsonDoc.RootElement.GetProperty("CommandValidations").GetArrayLength());
            Assert.Equal(2, jsonDoc.RootElement.GetProperty("ImpactReports").GetArrayLength());

            // 2. Concurrent on-disk modification detection: alter bundleCopy on disk -> CanCommit MUST be false!
            using (var fs = File.Open(bundleCopy, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            {
                fs.WriteByte(0x00);
            }

            var driftPreview = EditImpactPreviewService.GeneratePreview(
                new[] { texCmd },
                am.assetsFileList,
                graph,
                new EditImpactPreviewOptions
                {
                    BaseDirectory = temp.Root,
                    ExpectedSourceFileSha256ByPath = fingerprints
                });

            Assert.False(driftPreview.CanCommit);
            Assert.Contains(driftPreview.SourceFileHashChecks, h => h.Status == SourceFileHashCheckStatus.Mismatch && h.IsBlocking);
            Assert.Contains(driftPreview.BlockingIssues, msg => msg.Contains("Concurrent modification detected", StringComparison.OrdinalIgnoreCase));
        }

        // 3. Staging a ReadOnly command (stripped-TypeTree MonoBehaviour) blocks commit cleanly
        using (var rawAm = CreateIsolatedManager())
        {
            rawAm.LoadFiles(rawCopy);
            var rawSf = Assert.Single(rawAm.assetsFileList);
            var rawGraph = AssetDependencyGraph.Build(
                rawAm.assetsFileList,
                new DependencyGraphBuildOptions { BaseDirectory = temp.Root });
            var rawMb = rawSf.Objects.OfType<MonoBehaviour>().First();
            var rawCmd = AssetEditCommand.CreateModifyMonoBehaviourField(
                rawMb,
                "intValue",
                "99",
                containerFilePath: rawCopy,
                baseDirectory: temp.Root);

            var rawPreview = EditImpactPreviewService.GeneratePreview(
                new[] { rawCmd },
                rawAm.assetsFileList,
                rawGraph,
                new EditImpactPreviewOptions
                {
                    BaseDirectory = temp.Root,
                    ExpectedSourceFileSha256ByPath = new Dictionary<string, string>
                    {
                        [rawCopy] = fingerprints[rawCopy]
                    }
                });

            Assert.False(rawPreview.CanCommit);
            Assert.NotEmpty(rawPreview.BlockingIssues);
            var cmdPreview = Assert.Single(rawPreview.CommandValidations);
            Assert.False(cmdPreview.IsValid);
            Assert.Equal(EditSupportLevel.ReadOnly, cmdPreview.SupportLevel);
        }
    }

    [Fact]
    public void EditImpactPreviewService_SeparatesProvenConsumersFromHeuristicMatchesInCrossFileGraph()
    {
        using var temp = new TempTestDir("as-rt-heur-");

        // Build two real standalone format-22 files:
        // - textures.assets: Texture2D "hero_mat_albedo" (only matched heuristically by name) + Texture2D "proven_tex" (referenced by PPtr)
        // - consumer.assets: Material "hero_mat" referencing "proven_tex" via external PPtr (fileId=1, pathId=10)
        string texPath = Path.Combine(temp.Root, "textures.assets");
        string matPath = Path.Combine(temp.Root, "consumer.assets");

        File.WriteAllBytes(texPath, BuildMinimalFormat22File(
            new[]
            {
                (10L, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("proven_tex")),
                (20L, (int)ClassIDType.Texture2D, EncodeMinimalTexture2D("hero_mat_albedo"))
            }));

        File.WriteAllBytes(matPath, BuildMinimalFormat22File(
            new[]
            {
                (100L, (int)ClassIDType.Material, EncodeMinimalMaterial("hero_mat", externalFileId: 1, texPathId: 10L))
            },
            externals: new[] { "textures.assets" }));

        var fingerprints = EditImpactPreviewService.CaptureSourceFileFingerprints(new[] { texPath, matPath });

        using var am = CreateIsolatedManager();
        am.LoadFiles(texPath, matPath);
        var graph = AssetDependencyGraph.Build(
            am.assetsFileList,
            new DependencyGraphBuildOptions
            {
                BaseDirectory = temp.Root,
                IncludeHeuristicMatches = true
            });

        var texSf = am.assetsFileList.Single(f => string.Equals(f.fileName, "textures.assets", StringComparison.OrdinalIgnoreCase));
        var provenTex = texSf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == 10L);
        var heuristicTex = texSf.Objects.OfType<Texture2D>().Single(t => t.m_PathID == 20L);

        byte[] px = new byte[4 * 4 * 4];
        var spec = Texture2DReplacementSpec.FromRgba32(4, 4, px, generateMipmaps: false, writeToStreamedResS: false);

        // Preview on heuristic-only texture: ZERO proven consumers, 1 heuristic association!
        var heurCmd = AssetEditCommand.CreateReplaceTexture2D(heuristicTex, spec, containerFilePath: texPath, baseDirectory: temp.Root);
        var heurPreview = EditImpactPreviewService.GeneratePreview(
            new[] { heurCmd },
            am.assetsFileList,
            graph,
            new EditImpactPreviewOptions
            {
                BaseDirectory = temp.Root,
                ExpectedSourceFileSha256ByPath = fingerprints
            });

        Assert.True(heurPreview.CanCommit, heurPreview.ToSummaryString());
        Assert.Empty(heurPreview.AllProvenDirectConsumers);
        Assert.Empty(heurPreview.AllProvenTransitiveConsumers);
        var heurEdge = Assert.Single(heurPreview.AllHeuristicAssociations);
        Assert.Equal(DependencyEvidenceKind.HeuristicMatch, heurEdge.EvidenceKind);
        Assert.False(heurEdge.IsProven);

        // Preview on proven texture: hero_mat in consumer.assets IS proven direct consumer + affected external file!
        var provenCmd = AssetEditCommand.CreateReplaceTexture2D(provenTex, spec, containerFilePath: texPath, baseDirectory: temp.Root);
        var provenPreview = EditImpactPreviewService.GeneratePreview(
            new[] { provenCmd },
            am.assetsFileList,
            graph,
            new EditImpactPreviewOptions
            {
                BaseDirectory = temp.Root,
                ExpectedSourceFileSha256ByPath = fingerprints
            });

        Assert.True(provenPreview.CanCommit, provenPreview.ToSummaryString());
        Assert.Single(provenPreview.AllProvenDirectConsumers, n => n.Name == "hero_mat" && n.Type == ClassIDType.Material);
        Assert.Contains("consumer.assets", provenPreview.AffectedExternalFiles);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static AssetsManager CreateIsolatedManager() => new()
    {
        AutoLoadExternalDependencies = false,
        AutoLoadCatalogDependencies = false,
        ReportInputFailures = true,
        LazyLoading = false
    };

    private static MonoBehaviour FindRichMonoBehaviour(SerializedFile sf)
    {
        foreach (var mb in sf.Objects.OfType<MonoBehaviour>())
        {
            var tree = mb.ToType();
            if (tree != null && tree.Contains("intValue") && tree.Contains("nested") && tree.Contains("names"))
            {
                return mb;
            }
        }
        throw new InvalidDataException($"Could not locate rich TypeTree MonoBehaviour in '{sf.fileName}'.");
    }

    private static string CopyFixtureToTemp(string relativeFixturePath, string tempRoot, string destName)
    {
        string src = FixturePath(relativeFixturePath);
        string dest = Path.Combine(tempRoot, destName);
        File.Copy(src, dest, overwrite: true);
        return dest;
    }

    private static string CopyFixtureWithSidecarsToTemp(string relativeFixturePath, string tempRoot, string subDirName)
    {
        string src = FixturePath(relativeFixturePath);
        string srcDir = Path.GetDirectoryName(src)!;
        string destDir = Path.Combine(tempRoot, subDirName);
        Directory.CreateDirectory(destDir);

        string baseName = Path.GetFileName(src);
        string destMain = Path.Combine(destDir, baseName);
        File.Copy(src, destMain, overwrite: true);

        string resS = src + ".resS";
        if (File.Exists(resS))
        {
            File.Copy(resS, destMain + ".resS", overwrite: true);
        }

        string resource = Path.Combine(srcDir, Path.GetFileNameWithoutExtension(baseName) + ".resource");
        if (File.Exists(resource))
        {
            File.Copy(resource, Path.Combine(destDir, Path.GetFileName(resource)), overwrite: true);
        }

        return destMain;
    }

    private static byte[] EncodeMinimalTexture2D(string name)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteAlignedString(bw, name);
        bw.Write(0); // m_ForcedFallbackFormat
        bw.Write((byte)0); // m_DownscaleFallback
        bw.Write((byte)0); // m_IsAlphaChannelOptional
        Align4(ms);
        bw.Write(2); // m_Width
        bw.Write(2); // m_Height
        bw.Write(16); // m_CompleteImageSize
        bw.Write(0); // m_MipsStripped
        bw.Write((int)TextureFormat.RGBA32);
        bw.Write(1); // m_MipCount
        bw.Write((byte)1); // m_IsReadable
        bw.Write((byte)0); // m_IsPreProcessed
        bw.Write((byte)0); // m_IgnoreMipmapLimit
        Align4(ms);
        WriteAlignedString(bw, string.Empty); // m_MipmapLimitGroupName
        bw.Write((byte)0); // m_StreamingMipmaps
        Align4(ms);
        bw.Write(0); // m_StreamingMipmapsPriority
        bw.Write(1); // m_ImageCount
        bw.Write(2); // m_TextureDimension
        for (int i = 0; i < 6; i++) bw.Write(0); // GLTextureSettings
        bw.Write(0); // m_LightmapFormat
        bw.Write(1); // m_ColorSpace
        bw.Write(0); // m_PlatformBlob
        bw.Write(16); // image data size
        bw.Write(new byte[16]);
        bw.Write(0UL); // m_StreamData.offset (64-bit)
        bw.Write(0u);  // m_StreamData.size
        WriteAlignedString(bw, string.Empty); // m_StreamData.path
        return ms.ToArray();
    }

    private static byte[] EncodeMinimalMaterial(string name, int externalFileId, long texPathId)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteAlignedString(bw, name);
        bw.Write(0); // m_Shader.m_FileID
        bw.Write(0L); // m_Shader.m_PathID
        bw.Write(0); // m_ValidKeywords count
        bw.Write(0); // m_InvalidKeywords count
        bw.Write(0u); // m_LightmapFlags
        bw.Write((byte)0); // m_EnableInstancingVariants
        bw.Write((byte)0); // m_DoubleSidedGI
        Align4(ms);
        bw.Write(-1); // m_CustomRenderQueue
        bw.Write(0); // stringTagMap
        bw.Write(0); // disabledShaderPasses
        // m_SavedProperties: m_TexEnvs(1), m_Ints(0), m_Floats(0), m_Colors(0)
        bw.Write(1);
        WriteAlignedString(bw, "_MainTex");
        bw.Write(externalFileId);
        bw.Write(texPathId);
        bw.Write(1f); bw.Write(1f); // scale
        bw.Write(0f); bw.Write(0f); // offset
        bw.Write(0); // m_Ints
        bw.Write(0); // m_Floats
        bw.Write(0); // m_Colors
        bw.Write(0); // m_BuildTextureStacks
        return ms.ToArray();
    }

    private static byte[] BuildMinimalFormat22File(
        IReadOnlyList<(long PathId, int ClassId, byte[] Bytes)> objects,
        IReadOnlyList<string>? externals = null)
    {
        var classOrder = objects.Select(static o => o.ClassId).Distinct().ToList();
        var typeIndexByClass = new Dictionary<int, int>();
        for (int i = 0; i < classOrder.Count; i++)
        {
            typeIndexByClass[classOrder[i]] = i;
        }

        // Compute relative 8-byte-aligned object offsets
        var relOffsets = new long[objects.Count];
        long cursor = 0;
        for (int i = 0; i < objects.Count; i++)
        {
            cursor = (cursor + 7) & ~7L;
            relOffsets[i] = cursor;
            cursor += objects[i].Bytes.Length;
        }
        long dataSectionSize = cursor;

        using var metaMs = new MemoryStream();
        using (var bw = new BinaryWriter(metaMs, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(Encoding.ASCII.GetBytes("2022.3.62f3"));
            bw.Write((byte)0);
            bw.Write((int)BuildTarget.StandaloneWindows64);
            bw.Write((byte)0); // m_EnableTypeTree = false

            bw.Write(classOrder.Count);
            foreach (int classId in classOrder)
            {
                bw.Write(classId);
                bw.Write((byte)0); // m_IsStrippedType
                bw.Write((short)-1); // m_ScriptTypeIndex
                bw.Write(new byte[16]); // m_OldTypeHash
            }

            bw.Write(objects.Count);
            for (int i = 0; i < objects.Count; i++)
            {
                Align4(metaMs);
                bw.Write(objects[i].PathId);
                bw.Write(relOffsets[i]);
                bw.Write((uint)objects[i].Bytes.Length);
                bw.Write(typeIndexByClass[objects[i].ClassId]);
            }

            bw.Write(0); // script types
            int extCount = externals?.Count ?? 0;
            bw.Write(extCount);
            for (int i = 0; i < extCount; i++)
            {
                bw.Write((byte)0); // tempEmpty
                bw.Write(new byte[16]); // guid
                bw.Write(0); // type
                bw.Write(Encoding.UTF8.GetBytes(externals![i]));
                bw.Write((byte)0);
            }
            bw.Write(0); // ref types
            bw.Write((byte)0); // userInformation
        }

        byte[] metadata = metaMs.ToArray();
        long dataOffset = Math.Max(4096L, ((48L + metadata.Length) + 15L) & ~15L);
        long totalFileSize = dataOffset + dataSectionSize;

        byte[] file = new byte[totalFileSize];
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(8), 22u);
        file[16] = 0; // little endian
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(20), (uint)metadata.Length);
        BinaryPrimitives.WriteInt64BigEndian(file.AsSpan(24), totalFileSize);
        BinaryPrimitives.WriteInt64BigEndian(file.AsSpan(32), dataOffset);
        metadata.CopyTo(file.AsSpan(48));

        for (int i = 0; i < objects.Count; i++)
        {
            objects[i].Bytes.CopyTo(file.AsSpan(checked((int)(dataOffset + relOffsets[i]))));
        }

        return file;
    }

    private static void WriteAlignedString(BinaryWriter bw, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        bw.Write(bytes.Length);
        if (bytes.Length > 0)
        {
            bw.Write(bytes);
        }
        Align4(bw.BaseStream);
    }

    private static void Align4(Stream s)
    {
        while ((s.Position & 3) != 0)
        {
            s.WriteByte(0);
        }
    }

    private sealed class TempTestDir : IDisposable
    {
        public string Root { get; }

        public TempTestDir(string prefix)
        {
            Root = Directory.CreateTempSubdirectory(prefix).FullName;
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
