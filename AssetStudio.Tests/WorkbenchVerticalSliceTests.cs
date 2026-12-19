#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using AssetStudio.Indexing;
using Xunit;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;

namespace AssetStudio.Tests;

public sealed class WorkbenchVerticalSliceTests
{
    private const string Bundle6000_5 = "6000.5/fixture/StandaloneWindows64/lz4/fixture";
    private const string Bundle6000_0 = "6000.0/fixture/StandaloneWindows64/lz4/fixture";
    private const string Bundle2022_3 = "2022.3/fixture/StandaloneWindows64/lz4/fixture";

    // =========================================================================
    // 1. Nested & Heterogeneous Structured Editing (Fail-Closed Contracts)
    // =========================================================================

    [Theory]
    [InlineData(Bundle2022_3)]
    [InlineData(Bundle6000_0)]
    [InlineData(Bundle6000_5)]
    public void NestedHeterogeneousStructsAndTypedArrays_RealUnityBundles_RoundTripAtomicallyWithExactAlignmentAndUntouchedSiblingPreservation(
        string relativeFixturePath)
    {
        using var temp = new TempTestDir("as-wb-nested-");
        string sourceCopy = CopyFixtureToTemp(relativeFixturePath, temp.Root, "source.bundle");
        string outputCopy = Path.Combine(temp.Root, "edited_nested.bundle");
        byte[] sourceBytesBefore = File.ReadAllBytes(sourceCopy);

        string sfName;
        long monoPathId;
        int origIntValue;
        float origFloatValue;
        double origDoubleValue;
        long origLongValue;
        string origText;
        string origMatPPtr;

        string newNestedJson = """{"id":777,"pos":{"x":12.5,"y":-9.25},"tag":"heterogeneous-nested-utf8-payload"}""";
        string newNestedArrayJson = """[{"id":10,"pos":{"x":1.25,"y":2.5},"tag":"first-elem"},{"id":20,"pos":{"x":-3.5,"y":4.75},"tag":"second-elem-longer-aligned"},{"id":30,"pos":{"x":0,"y":8.125},"tag":"third"}]""";
        string newNamesJson = """["alpha-updated","beta-updated-4byte","gamma","delta-extended"]""";

        List<AssetEditCommand> staged;
        using (var mgr = CreateIsolatedAssetsManager())
        {
            mgr.LoadFiles(sourceCopy);
            var sf = mgr.assetsFileList.Single();
            sfName = sf.fileName;

            var richMono = FindRichMonoBehaviour(sf);
            monoPathId = richMono.m_PathID;

            var parsedBefore = richMono.ToType();
            Assert.NotNull(parsedBefore);
            origIntValue = Convert.ToInt32(parsedBefore!["intValue"], CultureInfo.InvariantCulture);
            origFloatValue = Convert.ToSingle(parsedBefore["floatValue"], CultureInfo.InvariantCulture);
            origDoubleValue = Convert.ToDouble(parsedBefore["doubleValue"], CultureInfo.InvariantCulture);
            origLongValue = Convert.ToInt64(parsedBefore["longValue"], CultureInfo.InvariantCulture);
            origText = Convert.ToString(parsedBefore["text"], CultureInfo.InvariantCulture) ?? string.Empty;
            origMatPPtr = FormatPPtrFromDict(parsedBefore["mat"]);

            // Inspect contract coverage on the real MonoBehaviour TypeTree
            var tt = richMono.serializedType!.m_Type!;
            var summary = StructuredTypeContractBuilder.SummarizeTypeTreeContracts(tt);
            Assert.True(summary.EditableCompositeStructCount >= 3, "Expected top-level nested heterogeneous structs (nested, curve, gradient) to have explicit contracts.");
            Assert.True(summary.EditableTypedArrayCount >= 2, "Expected top-level typed arrays (names, nestedArray) to have explicit contracts.");
            Assert.True(summary.MaxSupportedContractDepth >= 3);

            // Also build an updated AnimationCurve JSON and Gradient JSON from current values to stress deep heterogeneous alignment
            var ttNodes = tt.m_Nodes;
            var nextSibling = TypeTreeHelper.GetNextSiblingTable(ttNodes);
            int curveIdx = FindTopLevelNodeIndex(ttNodes, nextSibling, "curve");
            Assert.True(StructuredTypeContractBuilder.TryBuildContract(ttNodes, nextSibling, curveIdx, "curve", out var curveContract, out _));
            Assert.NotNull(curveContract);
            Assert.Equal(StructuredContractKind.CompositeStruct, curveContract!.Kind);
            Assert.True(curveContract.IsHeterogeneousStruct);

            int gradIdx = FindTopLevelNodeIndex(ttNodes, nextSibling, "gradient");
            Assert.True(StructuredTypeContractBuilder.TryBuildContract(ttNodes, nextSibling, gradIdx, "gradient", out var gradContract, out _));
            Assert.NotNull(gradContract);
            Assert.Equal(StructuredContractKind.CompositeStruct, gradContract!.Kind);
            Assert.True(StructuredContractValueCodec.TryFormat(parsedBefore["gradient"], gradContract, out string origGradJson));
            string editedGradJson = MutateGradientJson(origGradJson);

            Assert.True(StructuredContractValueCodec.TryFormat(parsedBefore["curve"], curveContract, out string origCurveJson));
            string editedCurveJson = MutateAnimationCurveJson(origCurveJson);

            var patches = new[]
            {
                new GenericSerializedFieldPatch("nested", newNestedJson),
                new GenericSerializedFieldPatch("nestedArray", newNestedArrayJson),
                new GenericSerializedFieldPatch("names", newNamesJson),
                new GenericSerializedFieldPatch("curve", editedCurveJson),
                new GenericSerializedFieldPatch("gradient", editedGradJson)
            };

            var cmd = AssetEditCommand.CreateGenericSerializedField(richMono, patches, containerFilePath: sourceCopy);
            var probe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(sourceCopy);
            var validation = cmd.Validate(richMono, sf, AssetEditCapabilityRegistry.Default, probe.CompressionKind, probe.StorageKind);
            Assert.True(validation.IsValid, validation.ToSummaryString());

            staged = new List<AssetEditCommand> { cmd };
        }

        // Write verified edited copy
        EditRoundTripVerifier.WritePatchedContainerCopy(sourceCopy, outputCopy, staged);
        Assert.Equal(sourceBytesBefore, File.ReadAllBytes(sourceCopy));

        // Independent round-trip verification (all untouched objects bit-identical + all untouched PPtrs intact)
        var expectation = new EditedObjectExpectation
        {
            SerializedFileName = sfName,
            PathId = monoPathId,
            ExpectedClassId = ClassIDType.MonoBehaviour,
            Description = "Nested heterogeneous structs + typed arrays atomic patch"
        };
        var report = EditRoundTripVerifier.VerifyRoundTrip(sourceCopy, outputCopy, new[] { expectation });
        Assert.True(report.Passed, report.ToSummaryString());
        Assert.Equal(1, report.EditedObjectsVerified);
        Assert.Equal(report.TotalObjectsVerified - 1, report.UntouchedObjectsVerified);
        Assert.True(report.UntouchedPPtrReferencesVerified > 0);

        // Reopen in brand-new AssetsManager and verify patched values AND untouched sibling bytes/fields
        using (var reopened = CreateIsolatedAssetsManager())
        {
            reopened.LoadFiles(outputCopy);
            var sf = reopened.assetsFileList.Single();
            Assert.True(sf.TryGetObject(monoPathId, out var obj));
            var mb = Assert.IsType<MonoBehaviour>(obj);
            var parsedAfter = mb.ToType();
            Assert.NotNull(parsedAfter);

            // Verify atomic nested struct
            var nestedDict = Assert.IsAssignableFrom<IDictionary>(parsedAfter!["nested"]);
            Assert.Equal(777, Convert.ToInt32(nestedDict["id"], CultureInfo.InvariantCulture));
            Assert.Equal("heterogeneous-nested-utf8-payload", Convert.ToString(nestedDict["tag"], CultureInfo.InvariantCulture));
            var posDict = Assert.IsAssignableFrom<IDictionary>(nestedDict["pos"]);
            Assert.Equal(12.5f, Convert.ToSingle(posDict["x"], CultureInfo.InvariantCulture));
            Assert.Equal(-9.25f, Convert.ToSingle(posDict["y"], CultureInfo.InvariantCulture));

            // Verify resized typed array of nested heterogeneous structs
            var nestedArr = Assert.IsAssignableFrom<IList>(parsedAfter["nestedArray"]);
            Assert.Equal(3, nestedArr.Count);
            var elem1 = Assert.IsAssignableFrom<IDictionary>(nestedArr[1]);
            Assert.Equal(20, Convert.ToInt32(elem1["id"], CultureInfo.InvariantCulture));
            Assert.Equal("second-elem-longer-aligned", Convert.ToString(elem1["tag"], CultureInfo.InvariantCulture));

            // Verify resized string array
            var namesArr = Assert.IsAssignableFrom<IList>(parsedAfter["names"]);
            Assert.Equal(4, namesArr.Count);
            Assert.Equal("beta-updated-4byte", Convert.ToString(namesArr[1], CultureInfo.InvariantCulture));
            Assert.Equal("delta-extended", Convert.ToString(namesArr[3], CultureInfo.InvariantCulture));

            // Verify AnimationCurve & Gradient mutations preserved exact 4-byte alignment
            var curveAfter = Assert.IsAssignableFrom<IDictionary>(parsedAfter["curve"]);
            Assert.Equal(4, Convert.ToInt32(curveAfter["m_PreInfinity"], CultureInfo.InvariantCulture));
            var gradAfter = Assert.IsAssignableFrom<IDictionary>(parsedAfter["gradient"]);
            Assert.Equal((ushort)12345, Convert.ToUInt16(gradAfter["ctime1"], CultureInfo.InvariantCulture));

            // Verify untouched sibling fields remained exact
            Assert.Equal(origIntValue, Convert.ToInt32(parsedAfter["intValue"], CultureInfo.InvariantCulture));
            Assert.Equal(origFloatValue, Convert.ToSingle(parsedAfter["floatValue"], CultureInfo.InvariantCulture));
            Assert.Equal(origDoubleValue, Convert.ToDouble(parsedAfter["doubleValue"], CultureInfo.InvariantCulture));
            Assert.Equal(origLongValue, Convert.ToInt64(parsedAfter["longValue"], CultureInfo.InvariantCulture));
            Assert.Equal(origText, Convert.ToString(parsedAfter["text"], CultureInfo.InvariantCulture));
            Assert.Equal(origMatPPtr, FormatPPtrFromDict(parsedAfter["mat"]));
        }
    }

    [Fact]
    public void MonoBehaviourFieldEditor_SharesContractEngine_SupportsAtomicNestedStructAndTypedArray()
    {
        using var temp = new TempTestDir("as-wb-mbeditor-");
        string sourceCopy = CopyFixtureToTemp(Bundle6000_5, temp.Root, "source.bundle");
        string outputCopy = Path.Combine(temp.Root, "mb_edited.bundle");

        string sfName;
        long monoPathId;
        using (var mgr = CreateIsolatedAssetsManager())
        {
            mgr.LoadFiles(sourceCopy);
            var sf = mgr.assetsFileList.Single();
            sfName = sf.fileName;
            monoPathId = FindRichMonoBehaviour(sf).m_PathID;
        }

        var result = MonoBehaviourFieldEditor.WriteBundleEditedCopy(
            sourceCopy,
            sfName,
            monoPathId,
            new[]
            {
                new MonoBehaviourFieldPatch("nested", """{"id":909,"pos":{"x":3.5,"y":7.25},"tag":"via-mb-editor"}"""),
                new MonoBehaviourFieldPatch("names", """["one","two","three"]""")
            },
            outputCopy,
            UnityFsCompressionMode.Lz4);

        Assert.Equal(2, result.PatchedFieldCount);
        var report = EditRoundTripVerifier.VerifyRoundTrip(sourceCopy, outputCopy, new[]
        {
            new EditedObjectExpectation
            {
                SerializedFileName = sfName,
                PathId = monoPathId,
                ExpectedClassId = ClassIDType.MonoBehaviour
            }
        });
        Assert.True(report.Passed, report.ToSummaryString());
    }

    [Fact]
    public void FailClosedContracts_BlocksManagedReferenceArrayItemsMalformedTypeTreesAndInvalidJsonPayloads()
    {
        using var temp = new TempTestDir("as-wb-failclosed-");
        string sourceCopy = CopyFixtureToTemp(Bundle6000_5, temp.Root, "source.bundle");

        using (var mgr = CreateIsolatedAssetsManager())
        {
            mgr.LoadFiles(sourceCopy);
            var sf = mgr.assetsFileList.Single();
            var richMono = FindRichMonoBehaviour(sf);
            var probe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(sourceCopy);

            // 1. [SerializeReference] managedRefArrayItem list (`shapes`) MUST fail closed
            var shapesCmd = AssetEditCommand.CreateGenericSerializedField(richMono, "shapes", "[]", containerFilePath: sourceCopy);
            var shapesVal = shapesCmd.Validate(richMono, sf, AssetEditCapabilityRegistry.Default, probe.CompressionKind, probe.StorageKind);
            Assert.False(shapesVal.IsValid);
            Assert.Contains(shapesVal.Issues, static i => i.Code == "MANAGED_REFERENCE_UNSUPPORTED");

            // 2. Direct child inside managedRefArrayItem (`shapes[0].rid`) MUST fail closed
            var ridCmd = AssetEditCommand.CreateGenericSerializedField(richMono, "shapes[0].rid", "123", containerFilePath: sourceCopy);
            var ridVal = ridCmd.Validate(richMono, sf, AssetEditCapabilityRegistry.Default, probe.CompressionKind, probe.StorageKind);
            Assert.False(ridVal.IsValid);
            Assert.Contains(ridVal.Issues, static i => i.Code == "MANAGED_REFERENCE_UNSUPPORTED");

            // 3. Extra unknown field in JSON contract MUST fail closed
            var extraFieldCmd = AssetEditCommand.CreateGenericSerializedField(
                richMono,
                "nested",
                """{"id":1,"pos":{"x":0,"y":0},"tag":"ok","unexpectedField":42}""",
                containerFilePath: sourceCopy);
            var extraVal = extraFieldCmd.Validate(richMono, sf, AssetEditCapabilityRegistry.Default, probe.CompressionKind, probe.StorageKind);
            Assert.False(extraVal.IsValid);
            Assert.Contains(extraVal.Issues, static i => i.Code == "CONTRACT_UNKNOWN_PROPERTY");

            // 4. Missing required field in JSON contract MUST fail closed
            var missingFieldCmd = AssetEditCommand.CreateGenericSerializedField(
                richMono,
                "nested",
                """{"id":1,"pos":{"x":0,"y":0}}""",
                containerFilePath: sourceCopy);
            var missingVal = missingFieldCmd.Validate(richMono, sf, AssetEditCapabilityRegistry.Default, probe.CompressionKind, probe.StorageKind);
            Assert.False(missingVal.IsValid);
            Assert.Contains(missingVal.Issues, static i => i.Code == "CONTRACT_MISSING_FIELD");

            // 5. Conflict between atomic parent struct and child field MUST fail closed
            var conflictCmd = AssetEditCommand.CreateGenericSerializedField(
                richMono,
                new[]
                {
                    new GenericSerializedFieldPatch("nested", """{"id":1,"pos":{"x":0,"y":0},"tag":"a"}"""),
                    new GenericSerializedFieldPatch("nested.tag", "b")
                },
                containerFilePath: sourceCopy);
            var conflictVal = conflictCmd.Validate(richMono, sf, AssetEditCapabilityRegistry.Default, probe.CompressionKind, probe.StorageKind);
            Assert.False(conflictVal.IsValid);
            Assert.Contains(conflictVal.Issues, static i => i.Code == "COMPOSITE_COMPONENT_CONFLICT");

            // 6. Non-finite float inside nested struct MUST fail closed
            var nonFiniteCmd = AssetEditCommand.CreateGenericSerializedField(
                richMono,
                "nested.pos.x",
                "NaN",
                containerFilePath: sourceCopy);
            var nonFiniteVal = nonFiniteCmd.Validate(richMono, sf, AssetEditCapabilityRegistry.Default, probe.CompressionKind, probe.StorageKind);
            Assert.False(nonFiniteVal.IsValid);
            Assert.Contains(nonFiniteVal.Issues, static i => i.Code == "INVALID_FIELD_VALUE");
        }

        // 7. Synthetic malformed TypeTrees (duplicate siblings & invalid level jump) MUST fail closed
        var dupTree = new TypeTree
        {
            m_Nodes = new List<TypeTreeNode>
            {
                new("Base", "Base", 0, false) { m_ByteSize = -1 },
                new("int", "dup", 1, false) { m_ByteSize = 4 },
                new("int", "dup", 1, false) { m_ByteSize = 4 }
            }
        };
        var dupIssues = new List<AssetEditValidationIssue>();
        StructuredTypeContractBuilder.ValidateTypeTreeIntegrity(dupTree, dupIssues);
        Assert.Contains(dupIssues, static i => i.Code == "CONTRACT_DUPLICATE_SIBLING_NAME");

        var jumpTree = new TypeTree
        {
            m_Nodes = new List<TypeTreeNode>
            {
                new("Base", "Base", 0, false) { m_ByteSize = -1 },
                new("MyStruct", "s", 1, false) { m_ByteSize = -1 },
                new("int", "skippedLevel", 3, false) { m_ByteSize = 4 }
            }
        };
        var jumpIssues = new List<AssetEditValidationIssue>();
        StructuredTypeContractBuilder.ValidateTypeTreeIntegrity(jumpTree, jumpIssues);
        Assert.Contains(jumpIssues, static i => i.Code == "CONTRACT_MALFORMED_HIERARCHY");

        // 8. Missing TypeTree metadata & TypelessData / map / unknown leaf types MUST fail closed
        var missingMetaTree = new TypeTree
        {
            m_Nodes = new List<TypeTreeNode>
            {
                new("Base", "Base", 0, false) { m_ByteSize = -1 },
                new("", "namelessType", 1, false) { m_ByteSize = 4 }
            }
        };
        var missingMetaIssues = new List<AssetEditValidationIssue>();
        StructuredTypeContractBuilder.ValidateTypeTreeIntegrity(missingMetaTree, missingMetaIssues);
        Assert.Contains(missingMetaIssues, static i => i.Code == "CONTRACT_MISSING_METADATA");

        var unknownLeafTree = new TypeTree
        {
            m_Nodes = new List<TypeTreeNode>
            {
                new("Base", "Base", 0, false) { m_ByteSize = -1 },
                new("OpaqueBlobType", "blob", 1, false) { m_ByteSize = 16 },
                new("TypelessData", "rawData", 1, false) { m_ByteSize = -1 },
                new("map", "lookup", 1, false) { m_ByteSize = -1 }
            }
        };
        var unknownSummary = StructuredTypeContractBuilder.SummarizeTypeTreeContracts(unknownLeafTree);
        Assert.Equal(3, unknownSummary.RejectedNodeCount);
        Assert.Equal(0, unknownSummary.EditablePrimitiveCount + unknownSummary.EditableCompositeStructCount);
    }

    [Fact]
    public void MultiDimTypedArrayAndAllScalarTypes_ContractCodec_EncodesVerifiesAndPreservesAlignment()
    {
        // Build an explicit TypeTree containing a 2D nested array of heterogeneous structs mixing
        // bool, SInt8, UInt8, SInt16, UInt16, int, UInt32, SInt64, UInt64, float, double, string, and PPtr
        var tt = new TypeTree
        {
            m_Nodes = new List<TypeTreeNode>
            {
                new("Base", "Base", 0, false) { m_ByteSize = -1 },
                new("vector", "grid", 1, false) { m_ByteSize = -1 },
                new("Array", "Array", 2, true) { m_ByteSize = -1 },
                new("int", "size", 3, false) { m_ByteSize = 4 },
                new("vector", "data", 3, false) { m_ByteSize = -1 },
                new("Array", "Array", 4, true) { m_ByteSize = -1 },
                new("int", "size", 5, false) { m_ByteSize = 4 },
                new("Cell", "data", 5, false) { m_ByteSize = -1 },
                new("bool", "flag", 6, true) { m_ByteSize = 1 },
                new("SInt8", "s8", 6, false) { m_ByteSize = 1 },
                new("UInt8", "u8", 6, false) { m_ByteSize = 1 },
                new("SInt16", "s16", 6, true) { m_ByteSize = 2 },
                new("UInt16", "u16", 6, true) { m_ByteSize = 2 },
                new("int", "i32", 6, false) { m_ByteSize = 4 },
                new("UInt32", "u32", 6, false) { m_ByteSize = 4 },
                new("SInt64", "i64", 6, false) { m_ByteSize = 8 },
                new("UInt64", "u64", 6, false) { m_ByteSize = 8 },
                new("float", "f32", 6, false) { m_ByteSize = 4 },
                new("double", "f64", 6, false) { m_ByteSize = 8 },
                new("string", "label", 6, false) { m_ByteSize = -1 },
                new("Array", "Array", 7, true) { m_ByteSize = -1 },
                new("int", "size", 8, false) { m_ByteSize = 4 },
                new("char", "data", 8, false) { m_ByteSize = 1 },
                new("PPtr<Object>", "refObj", 6, false) { m_ByteSize = 12 },
                new("int", "m_FileID", 7, false) { m_ByteSize = 4 },
                new("SInt64", "m_PathID", 7, false) { m_ByteSize = 8 }
            }
        };

        var integrityIssues = new List<AssetEditValidationIssue>();
        StructuredTypeContractBuilder.ValidateTypeTreeIntegrity(tt, integrityIssues);
        Assert.Empty(integrityIssues);

        var nextSibling = TypeTreeHelper.GetNextSiblingTable(tt.m_Nodes);
        Assert.True(StructuredTypeContractBuilder.TryBuildContract(tt.m_Nodes, nextSibling, 1, "grid", out var contract, out var rejection));
        Assert.Null(rejection);
        Assert.NotNull(contract);
        Assert.Equal(StructuredContractKind.TypedArray, contract!.Kind);
        Assert.Equal(StructuredContractKind.TypedArray, contract.ElementContract!.Kind);
        Assert.Equal(StructuredContractKind.CompositeStruct, contract.ElementContract.ElementContract!.Kind);
        Assert.True(contract.ElementContract.ElementContract.IsHeterogeneousStruct);

        string json = """[[{"flag":true,"s8":-42,"u8":200,"s16":-1234,"u16":54321,"i32":-999999,"u32":3000000000,"i64":-9000000000000,"u64":12000000000000,"f32":1.5,"f64":3.14159265358979,"label":"aligned-cell","refObj":"fileID=0,pathID=0"}]]""";
        var parseIssues = new List<AssetEditValidationIssue>();
        Assert.True(StructuredContractValueCodec.TryParseAndValidate(json, contract, "grid", sourceFile: null, ownerInfo: null, parseIssues, out var parsedVal));
        Assert.Empty(parseIssues);
        Assert.NotNull(parsedVal);

        // Write binary payload with exact 4-byte alignment and read back via AssetStudio's real TypeTreeHelper
        using var ms = new MemoryStream();
        StructuredContractValueCodec.WriteBinary(ms, contract, parsedVal!, "grid");
        byte[] encoded = ms.ToArray();
        Assert.True(encoded.Length > 0);
        Assert.Equal(0, encoded.Length % 4);

        // Parse encoded bytes back through TypeTreeHelper using an ObjectReader over the encoded buffer
        using var readMs = new MemoryStream(encoded, writable: false);
        using var fr = new FileReader("synthetic_grid.assets", readMs);
        fr.Endian = EndianType.LittleEndian;
        var syntheticSf = (SerializedFile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        syntheticSf.fileName = "synthetic_grid.assets";
        syntheticSf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        syntheticSf.version = new[] { 6000, 5, 0, 1 };
        var syntheticInfo = new ObjectInfo
        {
            byteStart = 0,
            byteSize = (uint)encoded.Length,
            m_PathID = 1,
            classID = (int)ClassIDType.MonoBehaviour,
            serializedType = new SerializedType { m_Type = tt }
        };
        var objReader = new ObjectReader(fr, syntheticSf, syntheticInfo);
        objReader.Reset();
        var readBackRoot = TypeTreeHelper.ReadType(tt, objReader);
        Assert.Equal(encoded.Length, objReader.Position);
        Assert.True(StructuredContractValueCodec.VerifyParsedValue(readBackRoot["grid"], contract, json, "grid", out string verifyErr), verifyErr);
    }

    // =========================================================================
    // 2. Dependency Chain & PPtr Reference Validation
    // =========================================================================

    [Fact]
    public void PPtrDependencyValidation_BlocksMissingTargetsTypeMismatchInvalidExternalAndTransformCycles_AllowsValidTargetsAndNull()
    {
        using var temp = new TempTestDir("as-wb-pptrval-");
        string sourceCopy = CopyFixtureToTemp(Bundle6000_5, temp.Root, "source.bundle");

        using var mgr = CreateIsolatedAssetsManager();
        mgr.LoadFiles(sourceCopy);
        var sf = mgr.assetsFileList.Single();
        var probe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(sourceCopy);
        var richMono = FindRichMonoBehaviour(sf);
        var realMaterial = sf.Objects.OfType<Material>().First();
        var realTexture = sf.Objects.OfType<Texture2D>().First();
        var realTransform = sf.Objects.OfType<Transform>().First();

        // 1. Nonexistent local PathID -> blocked
        var missingLocal = AssetEditCommand.CreateGenericSerializedField(richMono, "mat", "fileID=0,pathID=987654321", containerFilePath: sourceCopy);
        var missingVal = missingLocal.Validate(richMono, sf, AssetEditCapabilityRegistry.Default, probe.CompressionKind, probe.StorageKind);
        Assert.False(missingVal.IsValid);
        Assert.Contains(missingVal.Issues, static i => i.Code == "PPTR_TARGET_NOT_FOUND");

        // 2. Wrong Unity class type (Transform assigned to PPtr<$Material>) -> blocked
        var wrongType = AssetEditCommand.CreateGenericSerializedField(richMono, "mat", $"fileID=0,pathID={realTransform.m_PathID}", containerFilePath: sourceCopy);
        var wrongTypeVal = wrongType.Validate(richMono, sf, AssetEditCapabilityRegistry.Default, probe.CompressionKind, probe.StorageKind);
        Assert.False(wrongTypeVal.IsValid);
        Assert.Contains(wrongTypeVal.Issues, static i => i.Code == "PPTR_TARGET_TYPE_MISMATCH");

        // 3. Out-of-bounds external FileID -> blocked
        var badExt = AssetEditCommand.CreateGenericSerializedField(richMono, "mat", "fileID=42,pathID=1", containerFilePath: sourceCopy);
        var badExtVal = badExt.Validate(richMono, sf, AssetEditCapabilityRegistry.Default, probe.CompressionKind, probe.StorageKind);
        Assert.False(badExtVal.IsValid);
        Assert.Contains(badExtVal.Issues, static i => i.Code == "PPTR_INVALID_EXTERNAL_FILE_ID");

        // 4. Null pathID with non-zero fileID -> blocked
        var badNull = AssetEditCommand.CreateGenericSerializedField(richMono, "mat", "fileID=1,pathID=0", containerFilePath: sourceCopy);
        var badNullVal = badNull.Validate(richMono, sf, AssetEditCapabilityRegistry.Default, probe.CompressionKind, probe.StorageKind);
        Assert.False(badNullVal.IsValid);
        Assert.Contains(badNullVal.Issues, static i => i.Code == "PPTR_NULL_WITH_NONZERO_FILE_ID");

        // 5. Explicit null PPtr (fileID=0,pathID=0) -> valid
        var validNull = AssetEditCommand.CreateGenericSerializedField(richMono, "mat", "fileID=0,pathID=0", containerFilePath: sourceCopy);
        var validNullVal = validNull.Validate(richMono, sf, AssetEditCapabilityRegistry.Default, probe.CompressionKind, probe.StorageKind);
        Assert.True(validNullVal.IsValid, validNullVal.ToSummaryString());

        // 6. Valid type-compatible targets (Material -> PPtr<$Material>, Texture2D -> PPtr<$Texture2D>) -> valid
        var validRefs = AssetEditCommand.CreateGenericSerializedField(
            richMono,
            new[]
            {
                new GenericSerializedFieldPatch("mat", $"fileID=0,pathID={realMaterial.m_PathID}"),
                new GenericSerializedFieldPatch("tex", $"fileID=0,pathID={realTexture.m_PathID}")
            },
            containerFilePath: sourceCopy);
        var validRefsVal = validRefs.Validate(richMono, sf, AssetEditCapabilityRegistry.Default, probe.CompressionKind, probe.StorageKind);
        Assert.True(validRefsVal.IsValid, validRefsVal.ToSummaryString());

        // 7. Circular Transform parent dependency (self-parenting AND parent->descendant cycle) -> blocked
        var selfCycle = AssetEditCommand.CreateGenericSerializedField(realTransform, "m_Father", $"fileID=0,pathID={realTransform.m_PathID}", containerFilePath: sourceCopy);
        var selfCycleVal = selfCycle.Validate(realTransform, sf, AssetEditCapabilityRegistry.Default, probe.CompressionKind, probe.StorageKind);
        Assert.False(selfCycleVal.IsValid);
        Assert.Contains(selfCycleVal.Issues, static i => i.Code == "PPTR_CIRCULAR_DEPENDENCY");

        var parentWithChild = sf.Objects.OfType<Transform>().FirstOrDefault(t => t.m_Children != null && t.m_Children.Any(c => c != null && !c.IsNull));
        if (parentWithChild != null)
        {
            var childPtr = parentWithChild.m_Children!.First(c => c != null && !c.IsNull);
            var descCycle = AssetEditCommand.CreateGenericSerializedField(
                parentWithChild,
                "m_Father",
                $"fileID={childPtr.m_FileID},pathID={childPtr.m_PathID}",
                containerFilePath: sourceCopy);
            var descCycleVal = descCycle.Validate(parentWithChild, sf, AssetEditCapabilityRegistry.Default, probe.CompressionKind, probe.StorageKind);
            Assert.False(descCycleVal.IsValid);
            Assert.Contains(descCycleVal.Issues, static i => i.Code == "PPTR_CIRCULAR_DEPENDENCY");
        }

        // 8. MaterialEditSpec invalid Shader PPtr -> blocked before mutation
        var badMatSpec = new MaterialEditSpec { ShaderPPtr = (0, realTransform.m_PathID) };
        var badMatCmd = AssetEditCommand.CreateModifyMaterialProperty(realMaterial, badMatSpec, containerFilePath: sourceCopy);
        var badMatVal = badMatCmd.Validate(realMaterial, sf, AssetEditCapabilityRegistry.Default, probe.CompressionKind, probe.StorageKind);
        Assert.False(badMatVal.IsValid);
        Assert.Contains(badMatVal.Issues, static i => i.Code == "PPTR_TARGET_TYPE_MISMATCH");
    }

    // =========================================================================
    // 3. Unified Inspector: Hierarchy <-> Graph <-> GameObject <-> Renderer <-> Material <-> MonoBehaviour
    // =========================================================================

    [Fact]
    public async Task UnifiedInspector_BridgesAllAssetTypesWithProvenanceInlineEditingAndNavigationHistory()
    {
        using var temp = new TempTestDir("as-wb-unified-");
        string sourceCopy = CopyFixtureToTemp(Bundle6000_5, temp.Root, "source.bundle");
        string inlineOutputCopy = Path.Combine(temp.Root, "inline_edited.bundle");

        using var mgr = CreateIsolatedAssetsManager();
        mgr.LoadFiles(sourceCopy);
        var sf = mgr.assetsFileList.Single();
        var loadedFiles = new[] { sf };

        var fixtureRoot = sf.Objects.OfType<GameObject>().First(go => string.Equals(go.m_Name, "FixtureRoot", StringComparison.Ordinal));
        var richMono = FindRichMonoBehaviour(sf);

        // 1. GameObjectInspectorService provenance + LinkedMaterials without artificial cap
        var goSnapshot = GameObjectInspectorService.BuildFromGameObject(fixtureRoot);
        Assert.Equal("FixtureRoot", goSnapshot.Name);
        Assert.True(goSnapshot.HasSourceFilePath);
        Assert.True(goSnapshot.HasUnityVersion);
        Assert.True(goSnapshot.HasPayloadSha256);
        Assert.Equal(64, goSnapshot.PayloadSha256.Length);
        Assert.True(goSnapshot.HasLinkedMaterials);

        // 2. Unified StructuredInspectorDocument from SceneHierarchy origin
        var goDoc = StructuredInspectorService.Build(
            fixtureRoot,
            sourceOrigin: StructuredInspectorSourceOrigin.SceneHierarchy,
            loadedFiles: loadedFiles);

        Assert.Equal(StructuredInspectorSourceOrigin.SceneHierarchy, goDoc.SourceOrigin);
        Assert.Equal("FixtureRoot", goDoc.HierarchyPath);
        Assert.True(goDoc.HasSourceFilePath);
        Assert.Equal(64, goDoc.PayloadSha256.Length);
        Assert.True(goDoc.HasLinkedMaterials);
        Assert.True(goDoc.HasOutgoingDependencies);
        Assert.Equal(EditSupportLevel.Supported, goDoc.EditSupportLevel);
        Assert.True(goDoc.EditableFieldCount > 20);

        // Build resolver callback bridging all loaded objects in-place
        Task<StructuredInspectorDocument?> ResolveInPlaceAsync(AssetReferenceItem refItem)
        {
            if (sf.TryGetObject(refItem.PathId, out var obj) && obj != null)
            {
                return Task.FromResult<StructuredInspectorDocument?>(StructuredInspectorService.Build(
                    obj,
                    sourceOrigin: StructuredInspectorSourceOrigin.ReferenceGraph,
                    loadedFiles: loadedFiles));
            }
            return Task.FromResult<StructuredInspectorDocument?>(null);
        }

        var livePreviewEvents = new List<int>();
        using var vm = new StructuredInspectorViewModel(
            document: goDoc,
            inspectReferenceAsync: ResolveInPlaceAsync,
            livePreviewChangedAsync: cmds =>
            {
                livePreviewEvents.Add(cmds.Count);
                return Task.CompletedTask;
            });

        // 3. Navigate unified graph: GameObject -> Linked Material -> Incoming Consumer (MeshRenderer) -> Owning GameObject
        var firstMatRef = vm.LinkedMaterials.First();
        Assert.True(await vm.InspectReferenceInPlaceAsync(firstMatRef));
        Assert.Equal("Material", vm.ClassName);
        Assert.Equal("Origin: Reference Graph", vm.SourceOriginText);
        Assert.True(vm.CanNavigateInspectorBack);
        Assert.True(vm.HasIncomingConsumers);

        var rendererConsumer = vm.IncomingConsumers.First(c => c.AssetType is ClassIDType.MeshRenderer or ClassIDType.SkinnedMeshRenderer);
        Assert.True(await vm.InspectReferenceInPlaceAsync(rendererConsumer));
        Assert.Equal(rendererConsumer.TypeName, vm.ClassName);
        Assert.True(vm.HasOwningGameObject);
        Assert.True(vm.HasLinkedMaterials);
        Assert.False(string.IsNullOrWhiteSpace(vm.HierarchyPath));

        // Back / Forward history works cleanly
        vm.NavigateInspectorBack();
        Assert.Equal("Material", vm.ClassName);
        Assert.True(vm.CanNavigateInspectorForward);
        vm.NavigateInspectorForward();
        Assert.Equal(rendererConsumer.TypeName, vm.ClassName);

        // 4. Inspect MonoBehaviour directly: check editable nested/heterogeneous contract AND fail-closed read-only diagnostic on ManagedReference
        var monoDoc = StructuredInspectorService.Build(
            richMono,
            sourceOrigin: StructuredInspectorSourceOrigin.AssetList,
            loadedFiles: loadedFiles);
        Assert.NotNull(monoDoc.ContractSummary);
        Assert.True(monoDoc.ContractSummary!.EditableCompositeStructCount >= 3);
        Assert.True(monoDoc.ContractSummary.RejectedNodeCount >= 1);

        vm.LoadDocument(monoDoc);
        var shapesNode = FindNodeVm(vm.VisibleRoots, "shapes");
        Assert.NotNull(shapesNode);
        Assert.False(shapesNode!.IsEditableField);
        Assert.Contains("MANAGED_REFERENCE_UNSUPPORTED", shapesNode.ReadOnlyReason, StringComparison.Ordinal);

        var nestedNode = FindNodeVm(vm.VisibleRoots, "nested");
        Assert.NotNull(nestedNode);
        Assert.True(nestedNode!.IsEditableField);
        Assert.Equal(StructuredContractKind.CompositeStruct, nestedNode.EditContractKind);

        // 5. Inline structured field editing with live preview callback, Undo/Redo, and verified copy commit
        vm.SelectedNode = nestedNode;
        Assert.True(vm.CanEditSelectedNode);
        vm.EditableValueInput = """{"id":555,"pos":{"x":9.5,"y":-4.25},"tag":"inline-inspector-edit"}""";
        Assert.True(await vm.StageSelectedFieldEditAsync());
        Assert.Equal(1, vm.InlineStagedEditCount);
        Assert.Equal(1, livePreviewEvents[^1]);

        Assert.True(await vm.UndoInlineEditAsync());
        Assert.Equal(0, vm.InlineStagedEditCount);
        Assert.Equal(0, livePreviewEvents[^1]);

        Assert.True(await vm.RedoInlineEditAsync());
        Assert.Equal(1, vm.InlineStagedEditCount);
        Assert.Equal(1, livePreviewEvents[^1]);

        var inlineReport = await vm.CommitInlineEditsToCopyAsync(inlineOutputCopy);
        Assert.NotNull(inlineReport);
        Assert.True(inlineReport!.Passed, inlineReport.ToSummaryString());
        Assert.Equal(1, inlineReport.EditedObjectsVerified);
        Assert.Equal(inlineReport.TotalObjectsVerified - 1, inlineReport.UntouchedObjectsVerified);
    }

    // =========================================================================
    // 4. Complete Vertical Slice:
    //    locate -> inspect -> edit -> live visual preview -> undo/redo -> patch -> reopen verified
    // =========================================================================

    [Fact]
    public async Task CompleteVerticalSlice_MaterialEdit_LiveVisualPreviewUndoRedoPatchAndReopenVisualParity()
    {
        using var temp = new TempTestDir("as-wb-vslice-mat-");
        string sourceCopy = CopyFixtureToTemp(Bundle6000_5, temp.Root, "source.bundle");
        string outputCopy = Path.Combine(temp.Root, "material_edited.bundle");
        string journalDir = Path.Combine(temp.Root, "journals");

        // 1. Locate & Inspect via GameObject -> Linked Material
        Material baselineMaterial;
        long matPathId;
        string sfName;
        RenderedFrame beforeFrame;
        using (var initialMgr = CreateIsolatedAssetsManager())
        {
            initialMgr.LoadFiles(sourceCopy);
            var sf = initialMgr.assetsFileList.Single();
            sfName = sf.fileName;
            var rootGo = sf.Objects.OfType<GameObject>().First(g => string.Equals(g.m_Name, "FixtureRoot", StringComparison.Ordinal));
            var goDoc = StructuredInspectorService.Build(rootGo, sourceOrigin: StructuredInspectorSourceOrigin.SceneHierarchy, loadedFiles: new[] { sf });
            Assert.True(goDoc.HasLinkedMaterials);
            var standardMat = sf.Objects.OfType<Material>().FirstOrDefault(m =>
                m.m_SavedProperties?.m_Colors != null
                && m.m_SavedProperties.m_Colors.Any(kv => string.Equals(kv.Key, "_Color", StringComparison.OrdinalIgnoreCase) || string.Equals(kv.Key, "_BaseColor", StringComparison.OrdinalIgnoreCase)))
                ?? sf.Objects.OfType<Material>().Single(m => m.m_PathID == goDoc.LinkedMaterials[0].PathId);
            matPathId = standardMat.m_PathID;

            baselineMaterial = standardMat;
            beforeFrame = StructuredLivePreviewBridge.RenderMaterialPreviewFrame(baselineMaterial, liveOverride: null, size: 128);
            Assert.Equal(128, beforeFrame.Width);
            Assert.False(string.IsNullOrWhiteSpace(beforeFrame.Sha256Hex));
        }

        // 2. Open Workbench with non-blocking async probe & attach live preview listener
        using var workbench = new StructuredEditWorkbenchViewModel(
            initialContainerFilePath: sourceCopy,
            initialTargetPathId: matPathId,
            initialSerializedFileName: sfName,
            journalDirectoryPath: journalDir);

        Assert.True(await workbench.ProbeContainerAsync());
        Assert.NotNull(workbench.SelectedObject);
        Assert.Equal(matPathId, workbench.SelectedObject!.PathId);
        Assert.True(workbench.IsMaterialSelected);
        Assert.True(workbench.HasMaterialColors);
        Assert.True(workbench.HasMaterialFloats);

        var liveEventCounts = new List<int>();
        workbench.LivePreviewCommandsChanged += cmds => liveEventCounts.Add(cmds.Count);

        // 3. Edit Material properties (albedo color + metallic + smoothness + render queue) and stage
        var colorRow = workbench.MaterialColors.First(c =>
            string.Equals(c.PropertyName, "_Color", StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.PropertyName, "_BaseColor", StringComparison.OrdinalIgnoreCase));
        colorRow.RText = "0.95";
        colorRow.GText = "0.18";
        colorRow.BText = "0.08";
        colorRow.AText = "1";

        var metallicRow = workbench.MaterialFloats.FirstOrDefault(f => string.Equals(f.PropertyName, "_Metallic", StringComparison.OrdinalIgnoreCase));
        if (metallicRow != null) metallicRow.ValueText = "0.85";

        var glossRow = workbench.MaterialFloats.FirstOrDefault(f =>
            string.Equals(f.PropertyName, "_Glossiness", StringComparison.OrdinalIgnoreCase)
            || string.Equals(f.PropertyName, "_Smoothness", StringComparison.OrdinalIgnoreCase));
        if (glossRow != null) glossRow.ValueText = "0.9";

        workbench.MaterialRenderQueueText = "2450";
        Assert.True(workbench.StageMaterialEdit());
        Assert.Single(workbench.StagedEdits);
        Assert.Equal(AssetEditCommandKind.ModifyMaterialProperty, workbench.StagedEdits[0].Kind);
        Assert.Equal(1, liveEventCounts[^1]);

        // 4. Live visual preview update + Undo/Redo bit-exact visual parity
        RenderedFrame livePreviewFrame;
        RenderedFrame afterUndoFrame;
        RenderedFrame afterRedoFrame;
        using (var liveMgr = CreateIsolatedAssetsManager())
        {
            liveMgr.LoadFiles(sourceCopy);
            var sf = liveMgr.assetsFileList.Single();
            var liveMat = sf.Objects.OfType<Material>().Single(m => m.m_PathID == matPathId);

            // Active staged edit -> live preview override shifts rendered pixels clearly
            var liveOverride = StructuredLivePreviewBridge.TryBuildMaterialLiveOverride(liveMat, workbench.GetCurrentStagedCommands(), sf);
            Assert.NotNull(liveOverride);
            livePreviewFrame = StructuredLivePreviewBridge.RenderMaterialPreviewFrame(liveMat, liveOverride, size: 128);
            var beforeVsLive = StructuredLivePreviewBridge.CompareMaterialFrames(beforeFrame, livePreviewFrame);
            Assert.NotEqual(beforeFrame.Sha256Hex, livePreviewFrame.Sha256Hex);
            Assert.True(beforeVsLive.Mae > 0.05, $"Expected measurable visual shift on Material live preview edit, got MAE={beforeVsLive.Mae:F4}.");

            // Undo -> live preview reverts BIT-EXACT to beforeFrame
            Assert.True(workbench.UndoStagedEdit());
            Assert.Equal(0, liveEventCounts[^1]);
            var undoOverride = StructuredLivePreviewBridge.TryBuildMaterialLiveOverride(liveMat, workbench.GetCurrentStagedCommands(), sf);
            Assert.Null(undoOverride);
            afterUndoFrame = StructuredLivePreviewBridge.RenderMaterialPreviewFrame(liveMat, undoOverride, size: 128);
            var beforeVsUndo = StructuredLivePreviewBridge.CompareMaterialFrames(beforeFrame, afterUndoFrame);
            Assert.Equal(beforeFrame.Sha256Hex, afterUndoFrame.Sha256Hex);
            Assert.Equal(0.0, beforeVsUndo.Mae);

            // Redo -> live preview matches livePreviewFrame BIT-EXACT
            Assert.True(workbench.RedoStagedEdit());
            Assert.Equal(1, liveEventCounts[^1]);
            var redoOverride = StructuredLivePreviewBridge.TryBuildMaterialLiveOverride(liveMat, workbench.GetCurrentStagedCommands(), sf);
            Assert.NotNull(redoOverride);
            afterRedoFrame = StructuredLivePreviewBridge.RenderMaterialPreviewFrame(liveMat, redoOverride, size: 128);
            var liveVsRedo = StructuredLivePreviewBridge.CompareMaterialFrames(livePreviewFrame, afterRedoFrame);
            Assert.Equal(livePreviewFrame.Sha256Hex, afterRedoFrame.Sha256Hex);
            Assert.Equal(0.0, liveVsRedo.Mae);
        }

        // 5. Commit Verified Copy & verify independent round-trip report
        workbench.CommitMode = StructuredEditCommitMode.VerifiedCopy;
        workbench.OutputCopyPath = outputCopy;
        Assert.True(await workbench.ExecuteCommitAsync());
        Assert.True(workbench.HasVerificationReport);
        Assert.True(workbench.VerificationPassed, workbench.VerificationSummary);
        Assert.Equal(1, workbench.EditedObjectsVerified);
        Assert.Equal(workbench.TotalObjectsVerified - 1, workbench.UntouchedObjectsVerified);
        Assert.True(workbench.UntouchedPPtrsVerified > 0);

        // 6. Reopen written bundle in brand-new AssetsManager & verify TypeTree + references + bytes + RENDERED IMAGE PARITY!
        using (var reopenedMgr = CreateIsolatedAssetsManager())
        {
            reopenedMgr.LoadFiles(outputCopy);
            var sf = reopenedMgr.assetsFileList.Single();
            var reopenedMat = sf.Objects.OfType<Material>().Single(m => m.m_PathID == matPathId);
            Assert.Equal(2450, reopenedMat.m_CustomRenderQueue);

            var reopenedFrame = StructuredLivePreviewBridge.RenderMaterialPreviewFrame(reopenedMat, liveOverride: null, size: 128);
            var liveVsReopened = StructuredLivePreviewBridge.CompareMaterialFrames(livePreviewFrame, reopenedFrame);
            Assert.Equal(livePreviewFrame.Sha256Hex, reopenedFrame.Sha256Hex);
            Assert.Equal(0.0, liveVsReopened.Mae);
        }
    }

    [Fact]
    public async Task CompleteVerticalSlice_TransformAndMonoBehaviour_LivePreviewUndoRedoTransactionalInPlaceAndReopen()
    {
        using var temp = new TempTestDir("as-wb-vslice-tx-");
        string workingBundle = CopyFixtureToTemp(Bundle6000_5, temp.Root, "working.bundle");
        string journalDir = Path.Combine(temp.Root, "journals");

        long transformPathId;
        long monoPathId;
        string sfName;

        using (var probeMgr = CreateIsolatedAssetsManager())
        {
            probeMgr.LoadFiles(workingBundle);
            var sf = probeMgr.assetsFileList.Single();
            sfName = sf.fileName;
            transformPathId = sf.Objects.OfType<Transform>().First().m_PathID;
            monoPathId = FindRichMonoBehaviour(sf).m_PathID;
        }

        using var workbench = new StructuredEditWorkbenchViewModel(
            initialContainerFilePath: workingBundle,
            journalDirectoryPath: journalDir);
        Assert.True(await workbench.ProbeContainerAsync());

        // Stage Transform TRS edit
        workbench.SelectedObject = workbench.EditableObjects.Single(o => o.PathId == transformPathId);
        Assert.True(workbench.IsTransformSelected);
        workbench.PositionX = "11.5";
        workbench.PositionY = "-2.75";
        workbench.PositionZ = "4.25";
        workbench.ScaleX = "2";
        workbench.ScaleY = "2";
        workbench.ScaleZ = "2";
        Assert.True(workbench.StageTransformEdit());

        // Stage nested heterogeneous MonoBehaviour struct edit
        workbench.SelectedObject = workbench.EditableObjects.Single(o => o.PathId == monoPathId);
        Assert.Contains(workbench.EditableFields, f => f.FieldPath == "nested");
        Assert.Contains(workbench.EditableFields, f => f.FieldPath == "names");
        Assert.DoesNotContain(workbench.EditableFields, f => f.FieldPath == "shapes");
        Assert.DoesNotContain(workbench.EditableFields, f => f.FieldPath.StartsWith("shapes[", StringComparison.Ordinal) && !f.FieldPath.EndsWith(".rid", StringComparison.Ordinal));
        Assert.Contains(workbench.EditableFields, f => f.FieldPath == "shape.rid");
        Assert.Contains(workbench.EditableFields, f => f.FieldPath == "shapes[0].rid");
        Assert.True(workbench.StageFieldEdit("nested", """{"id":404,"pos":{"x":6.25,"y":-1.5},"tag":"tx-vertical-slice"}"""));

        // Verify live preview projections (Transform RH matrix override + MonoBehaviour in-memory inspector document) & Undo/Redo
        using (var liveMgr = CreateIsolatedAssetsManager())
        {
            liveMgr.LoadFiles(workingBundle);
            var sf = liveMgr.assetsFileList.Single();
            var tr = sf.Objects.OfType<Transform>().Single(t => t.m_PathID == transformPathId);
            var mb = sf.Objects.OfType<MonoBehaviour>().Single(m => m.m_PathID == monoPathId);

            var trOverride = StructuredLivePreviewBridge.TryBuildTransformLiveOverride(tr, workbench.GetCurrentStagedCommands());
            Assert.NotNull(trOverride);
            Assert.NotEqual(NumericsMatrix4x4.Identity, trOverride!.WorldMatrix);

            var patchedDoc = StructuredLivePreviewBridge.TryBuildPatchedInspectorPreviewDocument(mb, sf, workbench.GetCurrentStagedCommands());
            Assert.NotNull(patchedDoc);
            var patchedTagNode = FindNode(patchedDoc!.Roots, "nested.tag");
            Assert.NotNull(patchedTagNode);
            Assert.Equal("tx-vertical-slice", patchedTagNode!.RawValue);

            // Undo MonoBehaviour edit -> live in-memory inspector reverts cleanly
            Assert.True(workbench.UndoStagedEdit());
            var revertedDoc = StructuredLivePreviewBridge.TryBuildPatchedInspectorPreviewDocument(mb, sf, workbench.GetCurrentStagedCommands());
            Assert.NotNull(revertedDoc);
            var revertedTagNode = FindNode(revertedDoc!.Roots, "nested.tag");
            Assert.NotNull(revertedTagNode);
            Assert.NotEqual("tx-vertical-slice", revertedTagNode!.RawValue);

            // Redo restores it
            Assert.True(workbench.RedoStagedEdit());
        }

        // Commit Transactional In-Place (WAL journal + SHA-256 guard + backup + pre-commit round-trip check)
        workbench.CommitMode = StructuredEditCommitMode.TransactionalInPlace;
        workbench.ConfirmInPlaceTransaction = true;
        Assert.True(await workbench.ExecuteCommitAsync());
        Assert.Equal(TransactionStatus.Committed, workbench.LastTransactionStatus);
        Assert.True(workbench.VerificationPassed, workbench.VerificationSummary);
        Assert.Equal(2, workbench.EditedObjectsVerified);
        Assert.True(File.Exists(workbench.LastJournalPath));

        // Reopen modified bundle from disk in brand-new AssetsManager and verify both objects
        using (var reopened = CreateIsolatedAssetsManager())
        {
            reopened.LoadFiles(workingBundle);
            var sf = reopened.assetsFileList.Single();
            var tr = sf.Objects.OfType<Transform>().Single(t => t.m_PathID == transformPathId);
            Assert.Equal(11.5f, tr.m_LocalPosition.X);
            Assert.Equal(-2.75f, tr.m_LocalPosition.Y);
            Assert.Equal(4.25f, tr.m_LocalPosition.Z);
            Assert.Equal(2f, tr.m_LocalScale.X);

            var mb = sf.Objects.OfType<MonoBehaviour>().Single(m => m.m_PathID == monoPathId);
            var parsed = mb.ToType();
            Assert.NotNull(parsed);
            var nestedDict = Assert.IsAssignableFrom<IDictionary>(parsed!["nested"]);
            Assert.Equal(404, Convert.ToInt32(nestedDict["id"], CultureInfo.InvariantCulture));
            Assert.Equal("tx-vertical-slice", Convert.ToString(nestedDict["tag"], CultureInfo.InvariantCulture));
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static AssetsManager CreateIsolatedAssetsManager() => new()
    {
        AutoLoadExternalDependencies = false,
        AutoLoadCatalogDependencies = false,
        ReportInputFailures = true,
        LazyLoading = false
    };

    private static string CopyFixtureToTemp(string relativeFixturePath, string tempRoot, string fileName)
    {
        string source = UnityFixtureCorpus.File(relativeFixturePath);
        string dest = Path.Combine(tempRoot, fileName);
        File.Copy(source, dest, overwrite: true);
        return dest;
    }

    private static MonoBehaviour FindRichMonoBehaviour(SerializedFile sf)
    {
        return sf.Objects.OfType<MonoBehaviour>()
            .OrderByDescending(static mb => mb.serializedType?.m_Type?.m_Nodes.Count ?? 0)
            .First(static mb => mb.serializedType?.m_Type is { m_Nodes.Count: > 20 });
    }

    private static int FindTopLevelNodeIndex(List<TypeTreeNode> nodes, int[] nextSibling, string fieldName)
    {
        for (int i = 1; i < nodes.Count; i = nextSibling[i])
        {
            if (string.Equals(nodes[i].m_Name, fieldName, StringComparison.Ordinal))
            {
                return i;
            }
        }
        throw new InvalidOperationException($"Top-level TypeTree field '{fieldName}' not found.");
    }

    private static string FormatPPtrFromDict(object? val)
    {
        var dict = Assert.IsAssignableFrom<IDictionary>(val);
        int fileId = Convert.ToInt32(dict["m_FileID"], CultureInfo.InvariantCulture);
        long pathId = Convert.ToInt64(dict["m_PathID"], CultureInfo.InvariantCulture);
        return string.Create(CultureInfo.InvariantCulture, $"fileID={fileId},pathID={pathId}");
    }

    private static string MutateAnimationCurveJson(string originalJson)
    {
        using var doc = JsonDocument.Parse(originalJson);
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name == "m_PreInfinity")
                {
                    w.WriteNumber("m_PreInfinity", 4);
                }
                else
                {
                    prop.WriteTo(w);
                }
            }
            w.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string MutateGradientJson(string originalJson)
    {
        using var doc = JsonDocument.Parse(originalJson);
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name == "ctime1")
                {
                    w.WriteNumber("ctime1", 12345);
                }
                else
                {
                    prop.WriteTo(w);
                }
            }
            w.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    private static StructuredInspectorNodeViewModel? FindNodeVm(
        IReadOnlyList<StructuredInspectorNodeViewModel> roots,
        string canonicalPath)
    {
        var stack = new Stack<StructuredInspectorNodeViewModel>(roots);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (string.Equals(cur.CanonicalFieldPath, canonicalPath, StringComparison.Ordinal))
            {
                return cur;
            }
            foreach (var child in cur.Children)
            {
                stack.Push(child);
            }
        }
        return null;
    }

    private static StructuredInspectorNode? FindNode(
        IReadOnlyList<StructuredInspectorNode> roots,
        string canonicalPath)
    {
        var stack = new Stack<StructuredInspectorNode>(roots);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (string.Equals(cur.CanonicalFieldPath, canonicalPath, StringComparison.Ordinal))
            {
                return cur;
            }
            foreach (var child in cur.Children)
            {
                stack.Push(child);
            }
        }
        return null;
    }

    private sealed class TempTestDir : IDisposable
    {
        public TempTestDir(string prefix)
        {
            Root = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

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
