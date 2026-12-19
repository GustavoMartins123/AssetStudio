using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AssetStudio.Scripting;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class Il2CppUnity60007And7000Tests
    {
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(4)]
        public void Il2CppMetadataReader_V112_ReadsTypesMembersAttributesGenericsNestedEnumsAndGeneratedMethods(int typeIndexWidth)
        {
            var tempRoot = CreateTempDirectory();
            try
            {
                var fixture = BuildSyntheticV112Fixture(typeIndexWidth: typeIndexWidth);
                var metadataPath = Path.Combine(tempRoot, "global-metadata.dat");
                File.WriteAllBytes(metadataPath, fixture.MetadataBytes);

                var reader = new Il2CppMetadataReader();
                var inspection = reader.InspectMetadata(metadataPath);
                Assert.True(inspection.Success, inspection.DiagnosticMessage);
                Assert.Equal(Il2CppMetadataReader.Unity6000_7Version, inspection.MetadataVersion);
                Assert.True(inspection.IsCompactLayout);
                Assert.Equal(3, inspection.ImageCount);
                Assert.Equal(fixture.TotalTypes, inspection.TypeCount);

                var catalog = reader.TryReadCatalog(metadataPath);
                Assert.NotNull(catalog);
                Assert.Equal(112, catalog!.Version);
                Assert.Equal(3, catalog.Images.Count);

                var bagResult = reader.TryExtractType(
                    metadataPath,
                    new ScriptLookupRequest
                    {
                        AssemblyName = "Gameplay.Core.dll",
                        Namespace = "Sample.Next",
                        ClassName = "InventoryBag`1"
                    });

                Assert.NotNull(bagResult);
                Assert.True(bagResult!.Success);
                Assert.Equal("IL2CPP (metadata v112)", bagResult.BackendBadge);
                Assert.Equal("Gameplay.Core.dll", bagResult.AssemblyName);
                Assert.Contains("// Source: IL2CPP Metadata v112", bagResult.SourceCode, StringComparison.Ordinal);
                Assert.Contains("Token: 0x02000004", bagResult.SourceCode, StringComparison.Ordinal);
                Assert.Contains("[Serializable]", bagResult.SourceCode, StringComparison.Ordinal);
                Assert.Contains("[Tag]", bagResult.SourceCode, StringComparison.Ordinal);
                Assert.Contains("public class InventoryBag<TItem> : IResettable", bagResult.SourceCode, StringComparison.Ordinal);
                Assert.Contains("MaxSlots = 128; // Token: 0x04000005", bagResult.SourceCode, StringComparison.Ordinal);
                Assert.Contains("Capacity; // Token: 0x04000006", bagResult.SourceCode, StringComparison.Ordinal);
                Assert.Contains("public string OwnerName { get; set; } // Token: 0x17000001", bagResult.SourceCode, StringComparison.Ordinal);
                Assert.Contains("public event", bagResult.SourceCode, StringComparison.Ordinal);
                Assert.Contains("OnCountChanged; // Token: 0x14000001", bagResult.SourceCode, StringComparison.Ordinal);
                Assert.Contains("public virtual bool TryAdd<TTag>(int slotIndex,", bagResult.SourceCode, StringComparison.Ordinal);
                Assert.Contains("tag,", bagResult.SourceCode, StringComparison.Ordinal);
                Assert.Contains("marker);", bagResult.SourceCode, StringComparison.Ordinal);
                Assert.Contains("// Token: 0x06000006", bagResult.SourceCode, StringComparison.Ordinal);
                Assert.Contains("public struct NestedSlot", bagResult.SourceCode, StringComparison.Ordinal);

                var enumResult = reader.TryExtractType(
                    metadataPath,
                    new ScriptLookupRequest
                    {
                        AssemblyName = "Gameplay.Core.dll",
                        Namespace = "Sample.Next",
                        ClassName = "ActorState"
                    });

                Assert.NotNull(enumResult);
                Assert.True(enumResult!.Success);
                Assert.Contains("public enum ActorState : byte", enumResult.SourceCode, StringComparison.Ordinal);
                Assert.Contains("Idle = 0,", enumResult.SourceCode, StringComparison.Ordinal);
                Assert.Contains("Moving = 1,", enumResult.SourceCode, StringComparison.Ordinal);
                Assert.Contains("Attacking = 250", enumResult.SourceCode, StringComparison.Ordinal);

                var mixedGenResult = reader.TryExtractType(
                    metadataPath,
                    new ScriptLookupRequest
                    {
                        AssemblyName = "Gameplay.Core.dll",
                        Namespace = "Sample.Next",
                        ClassName = "HybridActor"
                    });

                Assert.NotNull(mixedGenResult);
                Assert.True(mixedGenResult!.Success);
                Assert.Contains("public void Tick(); // Token: 0x06000008", mixedGenResult.SourceCode, StringComparison.Ordinal);
                Assert.Contains("public int GetGeneratedId(int arg0); // Token: 0x06000091", mixedGenResult.SourceCode, StringComparison.Ordinal);

                var genOnlyResult = reader.TryExtractType(
                    metadataPath,
                    new ScriptLookupRequest
                    {
                        AssemblyName = "__Generated",
                        Namespace = string.Empty,
                        ClassName = "IActivationFactory"
                    });

                Assert.NotNull(genOnlyResult);
                Assert.True(genOnlyResult!.Success);
                Assert.Contains("object ActivateInstance(); // Token: 0x06000001", genOnlyResult.SourceCode, StringComparison.Ordinal);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Il2CppMetadataReader_V112_Handles60007And7000ParameterIndexWidthAt255Boundary(bool unity7000PlusOneParameterWidth)
        {
            var tempRoot = CreateTempDirectory();
            try
            {
                var fixture = BuildSyntheticV112Fixture(
                    typeIndexWidth: 2,
                    padParametersToExact255: true,
                    unity7000ParameterWidthRule: unity7000PlusOneParameterWidth);
                var metadataPath = Path.Combine(tempRoot, "global-metadata.dat");
                File.WriteAllBytes(metadataPath, fixture.MetadataBytes);

                var reader = new Il2CppMetadataReader();
                var outcome = reader.InspectMetadata(metadataPath);
                Assert.True(outcome.Success, outcome.DiagnosticMessage);
                Assert.Equal(112, outcome.MetadataVersion);

                var bagResult = reader.TryExtractType(
                    metadataPath,
                    new ScriptLookupRequest
                    {
                        AssemblyName = "Gameplay.Core.dll",
                        Namespace = "Sample.Next",
                        ClassName = "InventoryBag`1"
                    });

                Assert.NotNull(bagResult);
                Assert.True(bagResult!.Success);
                Assert.Contains("public virtual bool TryAdd<TTag>(int slotIndex,", bagResult.SourceCode, StringComparison.Ordinal);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }

        [Fact]
        public void Il2CppBinaryAndMetadata_V112WithPe64FourteenWordRegistration_ResolvesTypesOffsetsInOutRefAndRvas()
        {
            var tempRoot = CreateTempDirectory();
            try
            {
                var fixture = BuildSyntheticV112Fixture(typeIndexWidth: 1);
                var metadataPath = Path.Combine(tempRoot, "global-metadata.dat");
                var binaryPath = Path.Combine(tempRoot, "GameAssembly.dll");
                File.WriteAllBytes(metadataPath, fixture.MetadataBytes);
                WriteSyntheticV112Pe64Binary(binaryPath, fixture);

                var reader = new Il2CppMetadataReader();
                var result = reader.TryExtractType(
                    metadataPath,
                    new ScriptLookupRequest
                    {
                        AssemblyName = "Gameplay.Core.dll",
                        Namespace = "Sample.Next",
                        ClassName = "InventoryBag`1",
                        GameAssemblyPath = binaryPath
                    });

                Assert.NotNull(result);
                Assert.True(result!.Success);
                Assert.Equal("IL2CPP (metadata v112 + binary)", result.BackendBadge);
                Assert.DoesNotContain("/* field */", result.SourceCode, StringComparison.Ordinal);
                Assert.DoesNotContain("/* param */", result.SourceCode, StringComparison.Ordinal);
                Assert.Contains("private const int MaxSlots = 128; // Token: 0x04000005", result.SourceCode, StringComparison.Ordinal);
                Assert.Contains("public int Capacity; // Offset: 0x20 | Token: 0x04000006", result.SourceCode, StringComparison.Ordinal);
                Assert.Contains("private List<string> m_labels; // Offset: 0x28 | Token: 0x04000007", result.SourceCode, StringComparison.Ordinal);
                Assert.Contains("private TItem m_activeItem; // Offset: 0x30 | Token: 0x04000008", result.SourceCode, StringComparison.Ordinal);
                Assert.Contains("public virtual bool TryAdd<TTag>(int slotIndex, TItem item, out int prevCount, ref float weight, in string tag, TTag marker);", result.SourceCode, StringComparison.Ordinal);
                Assert.Contains("// RVA: 0x000010A0 | Offset: 0x000004A0 | VA: 0x1800010A0", result.SourceCode, StringComparison.Ordinal);
                Assert.Contains(result.MethodSymbols, m => m.MethodName == "TryAdd" && m.Address == 0x10A0);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }

        [Fact]
        public void Il2CppMetadataAuditService_V112_ClassifiesPlaintextAndRecoversRepeatingXorMasks()
        {
            var tempRoot = CreateTempDirectory();
            try
            {
                var fixture = BuildSyntheticV112Fixture(typeIndexWidth: 2);
                var plainPath = Path.Combine(tempRoot, "global-metadata.dat");
                File.WriteAllBytes(plainPath, fixture.MetadataBytes);

                var auditService = new Il2CppMetadataAuditService();
                var plainReport = auditService.Audit(plainPath);
                Assert.Equal(Il2CppMetadataProtectionKind.CompactUnity6, plainReport.ProtectionKind);
                Assert.Equal(112, plainReport.DetectedMetadataVersion);
                Assert.Equal(Il2CppSymbolObfuscationKind.Clean, plainReport.SymbolObfuscationKind);
                Assert.Equal(3, plainReport.AssemblyCount);
                Assert.Equal(fixture.TotalTypes, plainReport.TypeCount);

                var keys = new byte[][]
                {
                    new byte[] { 0x5A, 0xA5, 0x3C, 0xC3 },
                    new byte[] { 0x19, 0x42, 0x8E, 0xF1, 0x77, 0x04, 0xBC, 0x2D },
                    new byte[] { 0x3A, 0x7F, 0x11, 0xC4, 0x55, 0x9E, 0x02, 0xB8, 0x4D, 0x61, 0xE7, 0x29, 0x83, 0x15, 0xF0, 0x6C }
                };

                for (var k = 0; k < keys.Length; k++)
                {
                    var key = keys[k];
                    var masked = (byte[])fixture.MetadataBytes.Clone();
                    for (var i = 0; i < masked.Length; i++)
                    {
                        masked[i] ^= key[i % key.Length];
                    }

                    var xorPath = Path.Combine(tempRoot, $"global-metadata-xor-{key.Length}.dat");
                    File.WriteAllBytes(xorPath, masked);

                    var xorReport = new Il2CppMetadataAuditService().Audit(xorPath);
                    Assert.Equal(Il2CppMetadataProtectionKind.SimpleXorRecoverable, xorReport.ProtectionKind);
                    Assert.True(xorReport.RecoveredXorAppliesToWholeFile);
                    Assert.Equal(112, xorReport.DetectedMetadataVersion);
                    Assert.Equal(112, xorReport.RecoveredMetadataVersion);
                    Assert.Equal(key, xorReport.RecoveredXorKeyBytes);
                    Assert.Equal(fixture.TotalTypes, xorReport.TypeCount);
                }
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }

        [Fact]
        public void Il2CppDumpScriptService_V112ReconstructedStubs_IndexesTypeAndExtractsRvas()
        {
            var tempRoot = CreateTempDirectory();
            try
            {
                var fixture = BuildSyntheticV112Fixture(typeIndexWidth: 1);
                var metadataPath = Path.Combine(tempRoot, "global-metadata.dat");
                var binaryPath = Path.Combine(tempRoot, "GameAssembly.dll");
                File.WriteAllBytes(metadataPath, fixture.MetadataBytes);
                WriteSyntheticV112Pe64Binary(binaryPath, fixture);

                var reader = new Il2CppMetadataReader();
                var extracted = reader.TryExtractType(
                    metadataPath,
                    new ScriptLookupRequest
                    {
                        AssemblyName = "Gameplay.Core.dll",
                        Namespace = "Sample.Next",
                        ClassName = "InventoryBag`1",
                        GameAssemblyPath = binaryPath
                    });

                Assert.NotNull(extracted);
                Assert.True(extracted!.Success);

                var dumpContent = "// Namespace: Sample.Next\n" + extracted.SourceCode
                    .Replace(" | Offset: ", " Offset: ", StringComparison.Ordinal)
                    .Replace(" | VA: ", " VA: ", StringComparison.Ordinal);
                var dumpPath = Path.Combine(tempRoot, "dump.cs");
                File.WriteAllText(dumpPath, dumpContent, Encoding.UTF8);

                var dumpService = new Il2CppDumpScriptService();
                var fromDump = dumpService.TryExtractFromDumpCs(
                    dumpPath,
                    new ScriptLookupRequest
                    {
                        Namespace = "Sample.Next",
                        ClassName = "InventoryBag`1"
                    });

                Assert.NotNull(fromDump);
                Assert.True(fromDump!.Success);
                Assert.Equal(ScriptSourceKind.Il2CppDumpCs, fromDump.SourceKind);
                Assert.Contains("public class InventoryBag<TItem>", fromDump.SourceCode, StringComparison.Ordinal);
                Assert.Contains(fromDump.MethodSymbols, m => m.MethodName == "TryAdd" && m.Address == 0x10A0);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }

        [Theory]
        [InlineData(113)]
        [InlineData(200)]
        public void Il2CppMetadataReader_RejectsUnsupportedFutureCompactVersions(int futureVersion)
        {
            var tempRoot = CreateTempDirectory();
            try
            {
                var fixture = BuildSyntheticV112Fixture(typeIndexWidth: 2);
                var bytes = (byte[])fixture.MetadataBytes.Clone();
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4, 4), futureVersion);

                var path = Path.Combine(tempRoot, $"future-v{futureVersion}.dat");
                File.WriteAllBytes(path, bytes);

                var outcome = new Il2CppMetadataReader().InspectMetadata(path);
                Assert.False(outcome.Success);
                Assert.Contains($"v{futureVersion}", outcome.DiagnosticMessage, StringComparison.Ordinal);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }

        [Fact]
        public void Il2CppMetadataReader_V112_FailsClosedOnCorruptHeaderBoundsAndSectionCounts()
        {
            var tempRoot = CreateTempDirectory();
            try
            {
                var baseline = BuildSyntheticV112Fixture(typeIndexWidth: 2).MetadataBytes;

                void AssertRejected(string name, byte[] mutated)
                {
                    var path = Path.Combine(tempRoot, name);
                    File.WriteAllBytes(path, mutated);
                    var outcome = new Il2CppMetadataReader().InspectMetadata(path);
                    Assert.False(outcome.Success, $"Expected rejection for {name}");
                }

                // 1. Mismatched section count (32 sections stamped as v112)
                var wrongSectionCount = (byte[])baseline.Clone();
                BinaryPrimitives.WriteInt32LittleEndian(wrongSectionCount.AsSpan(8, 4), 8 + 32 * 12);
                AssertRejected("wrong-section-count.dat", wrongSectionCount);

                // 2. Huge claimed section count in header size
                var hugeHeader = (byte[])baseline.Clone();
                BinaryPrimitives.WriteInt32LittleEndian(hugeHeader.AsSpan(8, 4), 8 + 50000 * 12);
                AssertRejected("huge-section-count.dat", hugeHeader);

                // 3. Negative section offset
                var negativeOffset = (byte[])baseline.Clone();
                BinaryPrimitives.WriteInt32LittleEndian(negativeOffset.AsSpan(8 + 6 * 12, 4), -16);
                AssertRejected("negative-offset.dat", negativeOffset);

                // 4. Overflowing section offset + size
                var overflowSize = (byte[])baseline.Clone();
                BinaryPrimitives.WriteInt32LittleEndian(overflowSize.AsSpan(8 + 6 * 12 + 4, 4), int.MaxValue);
                AssertRejected("overflow-size.dat", overflowSize);

                // 5. Non-zero row count with zero size
                var zeroSizeWithRows = (byte[])baseline.Clone();
                BinaryPrimitives.WriteInt32LittleEndian(zeroSizeWithRows.AsSpan(8 + 5 * 12 + 4, 4), 0);
                BinaryPrimitives.WriteInt32LittleEndian(zeroSizeWithRows.AsSpan(8 + 5 * 12 + 8, 4), 100);
                AssertRejected("zero-size-nonzero-rows.dat", zeroSizeWithRows);

                // 6. Empty methodSigs while methods are present
                var emptyMethodSigs = (byte[])baseline.Clone();
                BinaryPrimitives.WriteInt32LittleEndian(emptyMethodSigs.AsSpan(8 + 5 * 12 + 4, 4), 0);
                BinaryPrimitives.WriteInt32LittleEndian(emptyMethodSigs.AsSpan(8 + 5 * 12 + 8, 4), 0);
                AssertRejected("empty-methodsigs.dat", emptyMethodSigs);

                // 7. Truncated file
                var truncated = baseline.AsSpan(0, 600).ToArray();
                AssertRejected("truncated.dat", truncated);

                // 8. Oversized generatedMethodTokens count exceeding total methods
                var oversizedGenTokens = (byte[])baseline.Clone();
                var methodsCount = BinaryPrimitives.ReadInt32LittleEndian(oversizedGenTokens.AsSpan(8 + 6 * 12 + 8, 4));
                BinaryPrimitives.WriteInt32LittleEndian(oversizedGenTokens.AsSpan(8 + 44 * 12 + 8, 4), methodsCount + 10);
                AssertRejected("oversized-gen-tokens.dat", oversizedGenTokens);

                // 9. Image fieldStart exceeding fields.count
                var badImageMemberStart = (byte[])baseline.Clone();
                var imagesOff = BinaryPrimitives.ReadInt32LittleEndian(badImageMemberStart.AsSpan(8 + 23 * 12, 4));
                var imagesSz = BinaryPrimitives.ReadInt32LittleEndian(badImageMemberStart.AsSpan(8 + 23 * 12 + 4, 4));
                var imagesCnt = BinaryPrimitives.ReadInt32LittleEndian(badImageMemberStart.AsSpan(8 + 23 * 12 + 8, 4));
                var imageRowSize = imagesSz / imagesCnt;
                // fieldStart sits 12 bytes before methodStart (width 1) at end of row
                BinaryPrimitives.WriteInt32LittleEndian(badImageMemberStart.AsSpan(imagesOff + imageRowSize - 13, 4), 999999);
                AssertRejected("bad-image-field-start.dat", badImageMemberStart);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }

        [Fact]
        public void Il2CppMetadataReader_V112_CorruptMethodSigAndGeneratedMethodInfo_FailClosedWithoutCrashOrOom()
        {
            var tempRoot = CreateTempDirectory();
            try
            {
                var fixture = BuildSyntheticV112Fixture(typeIndexWidth: 2);
                var bytes = (byte[])fixture.MetadataBytes.Clone();

                // Overwrite the methodSig bytes for HybridActor.Tick with an explosive compressed param count (0xF0 + uint.MaxValue)
                var methodSigsOff = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8 + 5 * 12, 4));
                var sigPos = methodSigsOff + fixture.HybridTickSigOffset;
                bytes[sigPos + 2] = 0xF0;
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(sigPos + 3, 4), 0x0FFFFFFFu);

                // Point IActivationFactory's generatedMethodStart out of bounds
                var genInfoOff = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8 + 43 * 12, 4));
                var genInfoCnt = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8 + 43 * 12 + 8, 4));
                for (var i = 0; i < genInfoCnt; i++)
                {
                    var rowOff = genInfoOff + i * 12;
                    if (BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(rowOff, 4)) == fixture.ActivationFactoryTypeDef)
                    {
                        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(rowOff + 4, 4), 999999);
                        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(rowOff + 8, 4), 50000u);
                    }
                }

                var path = Path.Combine(tempRoot, "corrupt-sigs.dat");
                File.WriteAllBytes(path, bytes);

                var reader = new Il2CppMetadataReader();
                Assert.True(reader.InspectMetadata(path).Success);

                var hybrid = reader.TryExtractType(
                    path,
                    new ScriptLookupRequest
                    {
                        AssemblyName = "Gameplay.Core.dll",
                        Namespace = "Sample.Next",
                        ClassName = "HybridActor"
                    });
                Assert.NotNull(hybrid);
                Assert.True(hybrid!.Success);
                Assert.Contains("Tick()", hybrid.SourceCode, StringComparison.Ordinal);

                var genOnly = reader.TryExtractType(
                    path,
                    new ScriptLookupRequest
                    {
                        AssemblyName = "__Generated",
                        ClassName = "IActivationFactory"
                    });
                Assert.NotNull(genOnly);
                Assert.True(genOnly!.Success);
                Assert.DoesNotContain("ActivateInstance", genOnly.SourceCode, StringComparison.Ordinal);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }

        private sealed class SyntheticV112Fixture
        {
            public required byte[] MetadataBytes { get; init; }
            public required int TotalTypes { get; init; }
            public required int TotalBinaryTypes { get; init; }
            public required int HybridTickSigOffset { get; init; }
            public required int ActivationFactoryTypeDef { get; init; }

            public required int TdObject { get; init; }
            public required int TdVoid { get; init; }
            public required int TdBool { get; init; }
            public required int TdByte { get; init; }
            public required int TdInt32 { get; init; }
            public required int TdSingle { get; init; }
            public required int TdString { get; init; }
            public required int TdList1 { get; init; }
            public required int TdIsReadOnlyAttr { get; init; }
            public required int TdTagAttr { get; init; }
            public required int TdIResettable { get; init; }
            public required int TdInventoryBag { get; init; }

            public required int TyConstPrivateInt { get; init; }
            public required int TyPublicInt { get; init; }
            public required int TyPrivateListString { get; init; }
            public required int TyPrivateVarTItem { get; init; }
            public required int TyActionInt { get; init; }
            public required int TyOutIntParam { get; init; }
            public required int TyRefFloatParam { get; init; }
            public required int TyInStringParam { get; init; }
            public required int TyMvarTTag { get; init; }
        }

        private static SyntheticV112Fixture BuildSyntheticV112Fixture(
            int typeIndexWidth,
            bool padParametersToExact255 = false,
            bool unity7000ParameterWidthRule = false)
        {
            const int sectionCount = 45;
            const uint MethodDefUsageV112 = 2;

            var strings = new MemoryStream();
            var stringCache = new Dictionary<string, int>(StringComparer.Ordinal);
            int AddString(string value)
            {
                if (stringCache.TryGetValue(value, out var existing))
                {
                    return existing;
                }

                var offset = (int)strings.Position;
                var utf8 = Encoding.UTF8.GetBytes(value);
                strings.Write(utf8, 0, utf8.Length);
                strings.WriteByte(0);
                stringCache[value] = offset;
                return offset;
            }

            AddString(string.Empty);

            // TypeDef indices (16 types across 3 images)
            // Image 0: mscorlib.dll (0..9)
            const int TdModuleCore = 0;
            const int TdObject = 1;
            const int TdVoid = 2;
            const int TdBool = 3;
            const int TdByte = 4;
            const int TdInt32 = 5;
            const int TdSingle = 6;
            const int TdString = 7;
            const int TdList1 = 8;
            const int TdIsReadOnlyAttr = 9;
            // Image 1: Gameplay.Core.dll (10..15)
            const int TdTagAttr = 10;
            const int TdActorState = 11;
            const int TdIResettable = 12;
            const int TdInventoryBag = 13;
            const int TdNestedSlot = 14;
            const int TdHybridActor = 15;
            // Image 2: __Generated (16)
            const int TdActivationFactory = 16;
            const int TotalTypes = 17;

            // Binary Il2CppType indices (0..16 are byval types matching TypeDefs; 17..25 are field/param variants)
            const int TyConstPrivateInt = 17;
            const int TyPublicInt = 18;
            const int TyPrivateListString = 19;
            const int TyPrivateVarTItem = 20;
            const int TyActionInt = 21;
            const int TyOutIntParam = 22;
            const int TyRefFloatParam = 23;
            const int TyInStringParam = 24;
            const int TyMvarTTag = 25;
            const int TotalBinaryTypes = 26;

            static int WidthFor(int count) => count <= byte.MaxValue ? 1 : count <= ushort.MaxValue ? 2 : 4;
            static void WriteIndex(MemoryStream ms, int value, int width)
            {
                Span<byte> buf = stackalloc byte[4];
                if (width == 1)
                {
                    ms.WriteByte(value < 0 ? byte.MaxValue : checked((byte)value));
                }
                else if (width == 2)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(buf, value < 0 ? ushort.MaxValue : checked((ushort)value));
                    ms.Write(buf.Slice(0, 2));
                }
                else
                {
                    BinaryPrimitives.WriteInt32LittleEndian(buf, value);
                    ms.Write(buf);
                }
            }

            static void WriteInt32(MemoryStream ms, int value)
            {
                Span<byte> buf = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(buf, value);
                ms.Write(buf);
            }

            static void WriteUInt32(MemoryStream ms, uint value)
            {
                Span<byte> buf = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
                ms.Write(buf);
            }

            static void WriteUInt16(MemoryStream ms, ushort value)
            {
                Span<byte> buf = stackalloc byte[2];
                BinaryPrimitives.WriteUInt16LittleEndian(buf, value);
                ms.Write(buf);
            }

            static void WriteCompressedUInt32(MemoryStream ms, uint value)
            {
                if (value < 0x80)
                {
                    ms.WriteByte((byte)value);
                }
                else if (value < 0x4000)
                {
                    ms.WriteByte((byte)((value >> 8) | 0x80));
                    ms.WriteByte((byte)(value & 0xFF));
                }
                else
                {
                    ms.WriteByte(0xF0);
                    WriteUInt32(ms, value);
                }
            }

            static void WriteCompressedInt32(MemoryStream ms, int value)
            {
                uint encoded = value < 0 ? (uint)((-value - 1) << 1) | 1u : (uint)(value << 1);
                WriteCompressedUInt32(ms, encoded);
            }

            // Parameters (v112: 4-byte nameIndex only)
            var paramNames = new List<string>
            {
                "label",     // 0 (TagAttribute..ctor)
                "value",     // 1 (set_OwnerName)
                "value",     // 2 (add_OnCountChanged)
                "value",     // 3 (remove_OnCountChanged)
                "slotIndex", // 4 (TryAdd p0)
                "item",      // 5 (TryAdd p1)
                "prevCount", // 6 (TryAdd p2)
                "weight",    // 7 (TryAdd p3)
                "tag",       // 8 (TryAdd p4 -> in string)
                "marker"     // 9 (TryAdd p5)
            };
            if (padParametersToExact255)
            {
                while (paramNames.Count < 255)
                {
                    paramNames.Add($"pad{paramNames.Count}");
                }
            }

            // Generic containers & generic parameters
            // Container 0: List`1 -> T (gp 0)
            // Container 1: InventoryBag`1 -> TItem (gp 1)
            // Container 2: TryAdd<TTag> -> TTag (gp 2)
            const int GcList = 0;
            const int GcInventoryBag = 1;
            const int GcTryAdd = 2;
            const int TotalGenericContainers = 3;
            const int TotalGenericParams = 3;

            // Fields:
            // CoreLib: 0 fields (fieldStart=0)
            // Gameplay.Core (fieldStart=0):
            //   ActorState: 0=value__, 1=Idle, 2=Moving, 3=Attacking
            //   InventoryBag`1: 4=MaxSlots, 5=Capacity, 6=m_labels, 7=m_activeItem
            //   NestedSlot: 8=Index
            // __Generated (fieldStart=9): 0 fields
            const int TotalFields = 9;

            // Properties:
            // Gameplay.Core (propertyStart=0): 0=OwnerName (get=0, set=1)
            const int TotalProperties = 1;

            // Events:
            // Gameplay.Core (eventStart=0): 0=OnCountChanged (add=2, remove=3)
            const int TotalEvents = 1;

            // Methods:
            // CoreLib (methodStart=0):
            //   0: IsReadOnlyAttribute..ctor
            // Gameplay.Core (methodStart=1):
            //   1: TagAttribute..ctor            (token 0x06000001)
            //   2: IResettable.ResetState        (token 0x06000002)
            //   3: InventoryBag.get_OwnerName    (token 0x06000003)
            //   4: InventoryBag.set_OwnerName    (token 0x06000004)
            //   5: InventoryBag.add_OnCountChanged    (token 0x06000005)
            //   6: InventoryBag.remove_OnCountChanged (token 0x06000006 -> wait: TryAdd will be index 6 in Gameplay? Let's count carefully!)
            // Wait: let's keep methodStart for InventoryBag at 3:
            //   3: get_OwnerName     (local 0, token 0x06000003)
            //   4: set_OwnerName     (local 1, token 0x06000004)
            //   5: add_OnCountChanged    (local 2, token 0x06000005)
            //   6: remove_OnCountChanged (local 3, token 0x06000006)
            //   7: TryAdd            (local 4, token 0x06000007) -> let's put IResettable AFTER or check tokens!
            // Let's make Gameplay.Core methods clean and exact:
            //   0: IsReadOnlyAttribute..ctor (CoreLib, methodStart=0)
            //   1: TagAttribute..ctor        (Gameplay, methodStart=1, token 0x06000001)
            //   2: InventoryBag.get_OwnerName         (local 0, token 0x06000002)
            //   3: InventoryBag.set_OwnerName         (local 1, token 0x06000003)
            //   4: InventoryBag.add_OnCountChanged    (local 2, token 0x06000004)
            //   5: InventoryBag.remove_OnCountChanged (local 3, token 0x06000005)
            //   6: InventoryBag.TryAdd                (local 4, token 0x06000006)
            //   7: IResettable.ResetState             (local 0, token 0x06000007)
            //   8: HybridActor.Tick                   (local 0, token 0x06000008)
            // Generated methods tail (generatedMethodsStart = 9, 2 generated methods):
            //   9: HybridActor.GetGeneratedId         (generated token 0x06000091)
            //  10: IActivationFactory.ActivateInstance (generated token 0x06000001)
            const int MethodIsReadOnlyCtor = 0;
            const int MethodTagAttrCtor = 1;
            const int TotalMethods = 11;
            const int GeneratedMethodsStart = 9;

            // DefaultValueData blob (for ActorState enum + MaxSlots const)
            var defaultData = new MemoryStream();
            var dvZeroByte = (int)defaultData.Position;
            defaultData.WriteByte(0);
            var dvOneByte = (int)defaultData.Position;
            defaultData.WriteByte(1);
            var dv250Byte = (int)defaultData.Position;
            defaultData.WriteByte(250);
            var dv128Int = (int)defaultData.Position;
            WriteCompressedInt32(defaultData, 128);
            var defaultDataBytes = defaultData.ToArray();

            var wType = typeIndexWidth;
            var wTd = WidthFor(TotalTypes);
            var wGc = WidthFor(TotalGenericContainers);
            var wParam = WidthFor(unity7000ParameterWidthRule ? paramNames.Count + 1 : paramNames.Count);
            var wGp = WidthFor(TotalGenericParams);
            var wIface = WidthFor(1);
            var wEvt = WidthFor(TotalEvents);
            var wProp = WidthFor(TotalProperties);
            var wNested = WidthFor(1);
            var wField = WidthFor(TotalFields);
            var wDvd = WidthFor(defaultDataBytes.Length);
            var wMethod = WidthFor(TotalMethods);

            // StringLiterals (section 0) & StringLiteralData (section 1)
            var strLitData = new MemoryStream();
            var strLitOffsets = new MemoryStream();
            var litBytes = Encoding.UTF8.GetBytes("UnityNextV112");
            WriteInt32(strLitOffsets, (int)strLitData.Position);
            strLitData.Write(litBytes, 0, litBytes.Length);
            WriteInt32(strLitOffsets, (int)strLitData.Position); // sentinel end offset

            // MethodSigs (section 5)
            var methodSigs = new MemoryStream();
            var sigCount = 0;
            int WriteSig(int returnTypeIdx, params int[] paramTypes)
            {
                var off = (int)methodSigs.Position;
                WriteIndex(methodSigs, returnTypeIdx, wType);
                WriteCompressedUInt32(methodSigs, (uint)paramTypes.Length);
                for (var i = 0; i < paramTypes.Length; i++)
                {
                    WriteIndex(methodSigs, paramTypes[i], wType);
                }
                sigCount++;
                return off;
            }

            var sigVoid0 = WriteSig(TdVoid);
            var sigVoidStr = WriteSig(TdVoid, TdString);
            var sigStr0 = WriteSig(TdString);
            var sigVoidActionInt = WriteSig(TdVoid, TyActionInt);
            var sigTryAdd = WriteSig(TdBool, TdInt32, TyPrivateVarTItem, TyOutIntParam, TyRefFloatParam, TyInStringParam, TyMvarTTag);
            var sigHybridTick = WriteSig(TdVoid);
            var sigIntFromInt = WriteSig(TdInt32, TdInt32);
            var sigObj0 = WriteSig(TdObject);

            // Methods (section 6)
            var methods = new MemoryStream();
            void WriteMethod(string name, int declaringTd, int paramStart, int gcIdx, ushort flags, int sigOffset)
            {
                WriteInt32(methods, AddString(name));
                WriteIndex(methods, declaringTd, wTd);
                WriteIndex(methods, paramStart, wParam);
                WriteIndex(methods, gcIdx, wGc);
                WriteUInt16(methods, flags);
                WriteUInt16(methods, 0); // iflags
                WriteUInt16(methods, ushort.MaxValue); // slot
                WriteInt32(methods, sigOffset);
            }

            WriteMethod(".ctor", TdIsReadOnlyAttr, -1, -1, 0x1886, sigVoid0);               // 0
            WriteMethod(".ctor", TdTagAttr, 0, -1, 0x1886, sigVoidStr);                     // 1
            WriteMethod("get_OwnerName", TdInventoryBag, -1, -1, 0x0886, sigStr0);          // 2
            WriteMethod("set_OwnerName", TdInventoryBag, 1, -1, 0x0886, sigVoidStr);        // 3
            WriteMethod("add_OnCountChanged", TdInventoryBag, 2, -1, 0x0886, sigVoidActionInt);    // 4
            WriteMethod("remove_OnCountChanged", TdInventoryBag, 3, -1, 0x0886, sigVoidActionInt); // 5
            WriteMethod("TryAdd", TdInventoryBag, 4, GcTryAdd, 0x01C6, sigTryAdd);          // 6 (public virtual newslot)
            WriteMethod("ResetState", TdIResettable, -1, -1, 0x05C6, sigVoid0);             // 7
            WriteMethod("Tick", TdHybridActor, -1, -1, 0x0086, sigHybridTick);              // 8
            WriteMethod("GetGeneratedId", TdHybridActor, -1, -1, 0x0086, sigIntFromInt);    // 9 (generated, paramStart=-1)
            WriteMethod("ActivateInstance", TdActivationFactory, -1, -1, 0x05C6, sigObj0);  // 10 (generated, paramStart=-1)

            // Events (section 3): nameIndex(4), typeIndex(wType), add(wMethod), remove(wMethod), raise(wMethod)
            var events = new MemoryStream();
            WriteInt32(events, AddString("OnCountChanged"));
            WriteIndex(events, TyActionInt, wType);
            WriteIndex(events, 2, wMethod); // local index 2 = add_OnCountChanged
            WriteIndex(events, 3, wMethod); // local index 3 = remove_OnCountChanged
            WriteIndex(events, -1, wMethod);

            // Properties (section 4): nameIndex(4), get(wMethod), set(wMethod), attrs(4)
            var properties = new MemoryStream();
            WriteInt32(properties, AddString("OwnerName"));
            WriteIndex(properties, 0, wMethod); // local index 0 = get_OwnerName
            WriteIndex(properties, 1, wMethod); // local index 1 = set_OwnerName
            WriteUInt32(properties, 0);

            // FieldDefaultValues (section 8): sorted by fieldIndex
            var fieldDefaults = new MemoryStream();
            void WriteFieldDefault(int fieldIdx, int typeIdx, int dataIdx)
            {
                WriteIndex(fieldDefaults, fieldIdx, wField);
                WriteIndex(fieldDefaults, typeIdx, wType);
                WriteIndex(fieldDefaults, dataIdx, wDvd);
            }

            WriteFieldDefault(1, TdByte, dvZeroByte);  // Idle = 0
            WriteFieldDefault(2, TdByte, dvOneByte);   // Moving = 1
            WriteFieldDefault(3, TdByte, dv250Byte);   // Attacking = 250
            WriteFieldDefault(4, TdInt32, dv128Int);   // MaxSlots = 128

            // Parameters (section 11): 4-byte nameIndex
            var parameters = new MemoryStream();
            for (var i = 0; i < paramNames.Count; i++)
            {
                WriteInt32(parameters, AddString(paramNames[i]));
            }

            // Fields (section 12): nameIndex(4), typeIndex(wType)
            var fields = new MemoryStream();
            void WriteField(string name, int typeIdx)
            {
                WriteInt32(fields, AddString(name));
                WriteIndex(fields, typeIdx, wType);
            }

            WriteField("value__", TdByte);               // 0
            WriteField("Idle", TdActorState);            // 1
            WriteField("Moving", TdActorState);          // 2
            WriteField("Attacking", TdActorState);       // 3
            WriteField("MaxSlots", TyConstPrivateInt);   // 4 (token 0x04000005)
            WriteField("Capacity", TyPublicInt);         // 5 (token 0x04000006)
            WriteField("m_labels", TyPrivateListString); // 6 (token 0x04000007)
            WriteField("m_activeItem", TyPrivateVarTItem); // 7 (token 0x04000008)
            WriteField("Index", TyPublicInt);            // 8 (token 0x04000009)

            // GenericParameters (section 13): ownerIndex(wGc), nameIndex(4), constraintsStart(4), constraintsCount(2), num(2), flags(2)
            // Note: MetadataDeserialization.cpp reads: ownerIndex(wGc), nameIndex(4), constraintsStart(4), constraintsCount(2), num(2), flags(2) = wGc + 14?
            // Wait: constraintsStart is int32 (4), constraintsCount is int16 (2), num is uint16 (2), flags is uint16 (2) -> 4+4+2+2+2 = 14? NO:
            // In MetadataDeserialization.cpp: GenericParameterConstraintIndex is int32_t (4) or int16_t (2)? In real 6000.7.1f1: stride=14 with wGc=2 => 12 fixed bytes (nameIndex 4 + constraintsStart 2 + constraintsCount 2 + num 2 + flags 2 = 12).
            var genericParams = new MemoryStream();
            void WriteGenericParam(int ownerGc, string name, ushort num)
            {
                WriteIndex(genericParams, ownerGc, wGc);
                WriteInt32(genericParams, AddString(name));
                WriteUInt16(genericParams, 0); // constraintsStart (int16)
                WriteUInt16(genericParams, 0); // constraintsCount (int16)
                WriteUInt16(genericParams, num);
                WriteUInt16(genericParams, 0); // flags
            }

            WriteGenericParam(GcList, "T", 0);
            WriteGenericParam(GcInventoryBag, "TItem", 0);
            WriteGenericParam(GcTryAdd, "TTag", 0);

            // GenericContainers (section 15): ownerIndex(4), type_argc(2), is_method(1), genericParameterStart(wGp)
            var genericContainers = new MemoryStream();
            void WriteGenericContainer(int ownerIdx, ushort argc, byte isMethod, int gpStart)
            {
                WriteInt32(genericContainers, ownerIdx);
                WriteUInt16(genericContainers, argc);
                genericContainers.WriteByte(isMethod);
                WriteIndex(genericContainers, gpStart, wGp);
            }

            WriteGenericContainer(TdList1, 1, 0, 0);
            WriteGenericContainer(TdInventoryBag, 1, 0, 1);
            WriteGenericContainer(6, 1, 1, 2); // TryAdd method index = 6

            // NestedTypes (section 16): 4-byte TypeDefinitionIndex array
            var nestedTypes = new MemoryStream();
            WriteInt32(nestedTypes, TdNestedSlot);

            // Interfaces (section 17): TypeIndex (wType)
            var interfaces = new MemoryStream();
            WriteIndex(interfaces, TdIResettable, wType);

            // InterfaceOffsets (section 19): TypeIndex (wType) + int32 offset
            var interfaceOffsets = new MemoryStream();
            WriteIndex(interfaceOffsets, TdIResettable, wType);
            WriteInt32(interfaceOffsets, 0);

            // TypeDefinitions (section 20): tokenless v112 layout
            var typeDefs = new MemoryStream();
            void WriteTypeDef(
                string name,
                string ns,
                int byvalIdx,
                int declaringIdx,
                int parentIdx,
                int gcIdx,
                uint flags,
                int fieldStart,
                int methodStart,
                int eventStart,
                int propStart,
                int nestedStart,
                int ifaceStart,
                ushort methodCnt,
                ushort propCnt,
                ushort fieldCnt,
                ushort eventCnt,
                ushort nestedCnt,
                ushort ifaceCnt,
                uint bitfield)
            {
                WriteInt32(typeDefs, AddString(name));
                WriteInt32(typeDefs, AddString(ns));
                WriteIndex(typeDefs, byvalIdx, wType);
                WriteIndex(typeDefs, declaringIdx, wType);
                WriteIndex(typeDefs, parentIdx, wType);
                WriteIndex(typeDefs, gcIdx, wGc);
                WriteUInt32(typeDefs, flags);
                WriteIndex(typeDefs, fieldStart, wField);
                WriteIndex(typeDefs, methodStart, wMethod);
                WriteIndex(typeDefs, eventStart, wEvt);
                WriteIndex(typeDefs, propStart, wProp);
                WriteIndex(typeDefs, nestedStart, wNested);
                WriteIndex(typeDefs, ifaceStart, wIface);
                WriteInt32(typeDefs, -1); // vtableStart
                WriteIndex(typeDefs, -1, wIface); // interfaceOffsetsStart
                WriteUInt16(typeDefs, methodCnt);
                WriteUInt16(typeDefs, propCnt);
                WriteUInt16(typeDefs, fieldCnt);
                WriteUInt16(typeDefs, eventCnt);
                WriteUInt16(typeDefs, nestedCnt);
                WriteUInt16(typeDefs, 0); // vtable_count
                WriteUInt16(typeDefs, ifaceCnt);
                WriteUInt16(typeDefs, 0); // interface_offsets_count
                WriteUInt32(typeDefs, bitfield);
            }

            WriteTypeDef("<Module>", "", TdModuleCore, -1, -1, -1, 0x00000000, -1, -1, -1, -1, -1, -1, 0, 0, 0, 0, 0, 0, 0);
            WriteTypeDef("Object", "System", TdObject, -1, -1, -1, 0x00000001, -1, -1, -1, -1, -1, -1, 0, 0, 0, 0, 0, 0, 0);
            WriteTypeDef("Void", "System", TdVoid, -1, TdObject, -1, 0x00000101, -1, -1, -1, -1, -1, -1, 0, 0, 0, 0, 0, 0, 0x1);
            WriteTypeDef("Boolean", "System", TdBool, -1, TdObject, -1, 0x00000101, -1, -1, -1, -1, -1, -1, 0, 0, 0, 0, 0, 0, 0x1);
            WriteTypeDef("Byte", "System", TdByte, -1, TdObject, -1, 0x00000101, -1, -1, -1, -1, -1, -1, 0, 0, 0, 0, 0, 0, 0x1);
            WriteTypeDef("Int32", "System", TdInt32, -1, TdObject, -1, 0x00000101, -1, -1, -1, -1, -1, -1, 0, 0, 0, 0, 0, 0, 0x1);
            WriteTypeDef("Single", "System", TdSingle, -1, TdObject, -1, 0x00000101, -1, -1, -1, -1, -1, -1, 0, 0, 0, 0, 0, 0, 0x1);
            WriteTypeDef("String", "System", TdString, -1, TdObject, -1, 0x00000101, -1, -1, -1, -1, -1, -1, 0, 0, 0, 0, 0, 0, 0);
            WriteTypeDef("List`1", "System.Collections.Generic", TdList1, -1, TdObject, GcList, 0x00000001, -1, -1, -1, -1, -1, -1, 0, 0, 0, 0, 0, 0, 0);
            WriteTypeDef("IsReadOnlyAttribute", "System.Runtime.CompilerServices", TdIsReadOnlyAttr, -1, TdObject, -1, 0x00000101, -1, MethodIsReadOnlyCtor, -1, -1, -1, -1, 1, 0, 0, 0, 0, 0, 0);

            WriteTypeDef("TagAttribute", "Sample.Next", TdTagAttr, -1, TdObject, -1, 0x00000101, -1, MethodTagAttrCtor, -1, -1, -1, -1, 1, 0, 0, 0, 0, 0, 0);
            WriteTypeDef("ActorState", "Sample.Next", TdActorState, -1, TdByte, -1, 0x00000101, 0, -1, -1, -1, -1, -1, 0, 0, 4, 0, 0, 0, 0x3);
            WriteTypeDef("IResettable", "Sample.Next", TdIResettable, -1, -1, -1, 0x000000A1, -1, 7, -1, -1, -1, -1, 1, 0, 0, 0, 0, 0, 0);
            WriteTypeDef("InventoryBag`1", "Sample.Next", TdInventoryBag, -1, TdObject, GcInventoryBag, 0x00002001, 4, 2, 0, 0, 0, 0, 5, 1, 4, 1, 1, 1, 0);
            WriteTypeDef("NestedSlot", "Sample.Next", TdNestedSlot, TdInventoryBag, TdObject, -1, 0x00000102, 8, -1, -1, -1, -1, -1, 0, 0, 1, 0, 0, 0, 0x1);
            WriteTypeDef("HybridActor", "Sample.Next", TdHybridActor, -1, TdObject, -1, 0x00000001, -1, 8, -1, -1, -1, -1, 2, 0, 0, 0, 0, 0, 1u << 19);
            WriteTypeDef("IActivationFactory", "", TdActivationFactory, -1, -1, -1, 0x000000A0, -1, -1, -1, -1, -1, -1, 1, 0, 0, 0, 0, 0, 1u << 19);

            // TypeInlineArrays (section 21) & TypeExplicitSizes (section 22)
            var typeInlineArrays = new MemoryStream();
            WriteIndex(typeInlineArrays, TdNestedSlot, wType);
            WriteInt32(typeInlineArrays, 4);

            var typeExplicitSizes = new MemoryStream();
            WriteIndex(typeExplicitSizes, TdNestedSlot, wType);
            WriteInt32(typeExplicitSizes, 32);

            // AttributeData (section 27) & AttributeDataRanges (section 28)
            // v112 uses usage kind 2 for MethodDef constructors.
            static uint EncodeMethodDefV112(int methodIndex) => (MethodDefUsageV112 << 29) | ((uint)methodIndex << 1) | 1u;

            var attrData = new MemoryStream();
            var attrRanges = new MemoryStream();
            void WriteAttrRange(uint token, params int[] ctorMethodIndices)
            {
                WriteUInt32(attrRanges, token);
                WriteUInt32(attrRanges, (uint)attrData.Position);
                WriteCompressedUInt32(attrData, (uint)ctorMethodIndices.Length);
                for (var i = 0; i < ctorMethodIndices.Length; i++)
                {
                    WriteUInt32(attrData, EncodeMethodDefV112(ctorMethodIndices[i]));
                }
            }

            // Gameplay.Core custom attributes (sorted by token):
            // 0x02000004 (InventoryBag`1: td 13 - typeStart 10 + 1 = 4) -> [Tag]
            // 0x04000006 (Capacity: field 5 - fieldStart 0 + 1 = 6) -> [Tag]
            // 0x08000009 (TryAdd param 4 'tag': paramStart 4 + 4 + 1 = 9) -> [IsReadOnlyAttribute]
            WriteAttrRange(0x02000004u, MethodTagAttrCtor);
            WriteAttrRange(0x04000006u, MethodTagAttrCtor);
            WriteAttrRange(0x08000009u, MethodIsReadOnlyCtor);
            // Sentinel range entry for end offset
            WriteUInt32(attrRanges, 0u);
            WriteUInt32(attrRanges, (uint)attrData.Position);

            // Images (section 23): v112 expanded layout (56 + 3*wTd + 2*wMethod)
            var images = new MemoryStream();
            void WriteImage(
                string name,
                int assemblyIdx,
                int typeStart,
                int typeCount,
                int caStart,
                int caCount,
                int fieldStart,
                int propStart,
                int eventStart,
                int methodStart)
            {
                WriteInt32(images, AddString(name));
                WriteInt32(images, assemblyIdx);
                WriteIndex(images, typeStart, wTd);
                WriteInt32(images, typeCount);
                WriteIndex(images, -1, wTd); // exportedTypeStart
                WriteInt32(images, 0);       // exportedTypeCount
                WriteIndex(images, -1, wMethod); // entryPointIndex
                WriteUInt32(images, 0x00000001u); // token
                WriteInt32(images, caStart);
                WriteInt32(images, caCount);
                WriteUInt32(images, 0); // invokerIndicesStart
                WriteUInt32(images, 0); // rgctxRangesStart
                WriteUInt32(images, 0); // rgctxRangesCount
                WriteIndex(images, 0, wTd); // staticConstructorStart
                WriteUInt32(images, 0); // staticConstructorCount
                WriteInt32(images, fieldStart);
                WriteInt32(images, propStart);
                WriteInt32(images, eventStart);
                WriteIndex(images, methodStart, wMethod);
            }

            WriteImage("mscorlib.dll", 0, 0, 10, 0, 0, 0, 0, 0, 0);
            WriteImage("Gameplay.Core.dll", 1, 10, 6, 0, 3, 0, 0, 0, 1);
            WriteImage("__Generated", 2, 16, 1, 3, 0, TotalFields, TotalProperties, TotalEvents, GeneratedMethodsStart);

            // GeneratedMethodTypeInfos (section 43, 12-byte rows sorted by typeIndex) & GeneratedMethodTokens (section 44, 4-byte rows)
            var genTypeInfos = new MemoryStream();
            WriteInt32(genTypeInfos, TdHybridActor);
            WriteInt32(genTypeInfos, 9);
            WriteUInt32(genTypeInfos, 1u);
            WriteInt32(genTypeInfos, TdActivationFactory);
            WriteInt32(genTypeInfos, 10);
            WriteUInt32(genTypeInfos, 1u);

            var genTokens = new MemoryStream();
            WriteUInt32(genTokens, 0x06000091u);
            WriteUInt32(genTokens, 0x06000001u);

            // Assemble all 45 sections
            var sections = new (byte[] Data, int Count)[sectionCount];
            for (var i = 0; i < sectionCount; i++)
            {
                sections[i] = (Array.Empty<byte>(), 0);
            }

            sections[0] = (strLitOffsets.ToArray(), 2);
            sections[1] = (strLitData.ToArray(), 1);
            sections[2] = (strings.ToArray(), stringCache.Count);
            sections[3] = (events.ToArray(), TotalEvents);
            sections[4] = (properties.ToArray(), TotalProperties);
            sections[5] = (methodSigs.ToArray(), sigCount);
            sections[6] = (methods.ToArray(), TotalMethods);
            sections[8] = (fieldDefaults.ToArray(), 4);
            sections[9] = (defaultDataBytes, defaultDataBytes.Length);
            sections[11] = (parameters.ToArray(), paramNames.Count);
            sections[12] = (fields.ToArray(), TotalFields);
            sections[13] = (genericParams.ToArray(), TotalGenericParams);
            sections[15] = (genericContainers.ToArray(), TotalGenericContainers);
            sections[16] = (nestedTypes.ToArray(), 1);
            sections[17] = (interfaces.ToArray(), 1);
            sections[19] = (interfaceOffsets.ToArray(), 1);
            sections[20] = (typeDefs.ToArray(), TotalTypes);
            sections[21] = (typeInlineArrays.ToArray(), 1);
            sections[22] = (typeExplicitSizes.ToArray(), 1);
            sections[23] = (images.ToArray(), 3);
            sections[27] = (attrData.ToArray(), (int)attrData.Length);
            sections[28] = (attrRanges.ToArray(), 4);
            sections[43] = (genTypeInfos.ToArray(), 2);
            sections[44] = (genTokens.ToArray(), 2);

            var headerSize = 8 + sectionCount * 12;
            var totalLength = headerSize;
            for (var i = 0; i < sectionCount; i++)
            {
                totalLength = (totalLength + 3) & ~3;
                totalLength += sections[i].Data.Length;
            }

            var output = new byte[totalLength];
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(0, 4), Il2CppMetadataReader.MetadataSanity);
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(4, 4), Il2CppMetadataReader.Unity6000_7Version);

            var cursor = headerSize;
            for (var i = 0; i < sectionCount; i++)
            {
                cursor = (cursor + 3) & ~3;
                var (data, count) = sections[i];
                BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(8 + i * 12, 4), cursor);
                BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(12 + i * 12, 4), data.Length);
                BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(16 + i * 12, 4), count);
                if (data.Length > 0)
                {
                    Buffer.BlockCopy(data, 0, output, cursor, data.Length);
                    cursor += data.Length;
                }
            }

            return new SyntheticV112Fixture
            {
                MetadataBytes = output,
                TotalTypes = TotalTypes,
                TotalBinaryTypes = TotalBinaryTypes,
                HybridTickSigOffset = sigHybridTick,
                ActivationFactoryTypeDef = TdActivationFactory,
                TdObject = TdObject,
                TdVoid = TdVoid,
                TdBool = TdBool,
                TdByte = TdByte,
                TdInt32 = TdInt32,
                TdSingle = TdSingle,
                TdString = TdString,
                TdList1 = TdList1,
                TdIsReadOnlyAttr = TdIsReadOnlyAttr,
                TdTagAttr = TdTagAttr,
                TdIResettable = TdIResettable,
                TdInventoryBag = TdInventoryBag,
                TyConstPrivateInt = TyConstPrivateInt,
                TyPublicInt = TyPublicInt,
                TyPrivateListString = TyPrivateListString,
                TyPrivateVarTItem = TyPrivateVarTItem,
                TyActionInt = TyActionInt,
                TyOutIntParam = TyOutIntParam,
                TyRefFloatParam = TyRefFloatParam,
                TyInStringParam = TyInStringParam,
                TyMvarTTag = TyMvarTTag
            };
        }

        private static void WriteSyntheticV112Pe64Binary(string binaryPath, SyntheticV112Fixture f)
        {
            const int ptrSize = 8;
            const ulong imageBase = 0x180000000UL;
            const uint textRva = 0x1000;
            const uint dataRva = 0x2000;
            var dataBuf = new byte[0x4000];
            var cursor = 0x40;

            int Alloc(int size, int align = 8)
            {
                cursor = (cursor + align - 1) & ~(align - 1);
                var off = cursor;
                cursor += size;
                return off;
            }

            ulong DataVa(int offset) => imageBase + dataRva + (ulong)offset;

            void WritePtr(int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(dataBuf.AsSpan(offset, 8), value);
            void WriteCount(int offset, int value) => BinaryPrimitives.WriteUInt64LittleEndian(dataBuf.AsSpan(offset, 8), (ulong)(uint)value);

            ulong WriteIl2CppType(ulong data, ushort attrs, byte typeEnum, bool byref = false, bool valuetype = false)
            {
                var off = Alloc(16, 8);
                WritePtr(off, data);
                uint bits = attrs | ((uint)typeEnum << 16);
                if (byref) bits |= 1u << 29;
                if (valuetype) bits |= 1u << 31;
                BinaryPrimitives.WriteUInt32LittleEndian(dataBuf.AsSpan(off + 8, 4), bits);
                return DataVa(off);
            }

            ulong WriteGenericClass(int genericDefTd, params ulong[] argTypeVas)
            {
                var argvOff = Alloc(argTypeVas.Length * ptrSize, ptrSize);
                for (var i = 0; i < argTypeVas.Length; i++)
                {
                    WritePtr(argvOff + i * ptrSize, argTypeVas[i]);
                }

                var instOff = Alloc(2 * ptrSize, ptrSize);
                WriteCount(instOff, argTypeVas.Length);
                WritePtr(instOff + ptrSize, DataVa(argvOff));

                var defTypeVa = WriteIl2CppType((ulong)genericDefTd, 0, 0x12);
                var gcOff = Alloc(4 * ptrSize, ptrSize);
                WritePtr(gcOff, defTypeVa);
                WritePtr(gcOff + ptrSize, DataVa(instOff));
                return DataVa(gcOff);
            }

            var typeVas = new ulong[f.TotalBinaryTypes];
            for (var i = 0; i < f.TotalTypes; i++)
            {
                typeVas[i] = WriteIl2CppType((ulong)i, 0, 0x12);
            }
            typeVas[f.TdObject] = WriteIl2CppType((ulong)f.TdObject, 0, 0x1C);
            typeVas[f.TdVoid] = WriteIl2CppType((ulong)f.TdVoid, 0, 0x01, valuetype: true);
            typeVas[f.TdBool] = WriteIl2CppType((ulong)f.TdBool, 0, 0x02, valuetype: true);
            typeVas[f.TdByte] = WriteIl2CppType((ulong)f.TdByte, 0, 0x05, valuetype: true);
            typeVas[f.TdInt32] = WriteIl2CppType((ulong)f.TdInt32, 0, 0x08, valuetype: true);
            typeVas[f.TdSingle] = WriteIl2CppType((ulong)f.TdSingle, 0, 0x0C, valuetype: true);
            typeVas[f.TdString] = WriteIl2CppType((ulong)f.TdString, 0, 0x0E);

            var gcListStr = WriteGenericClass(f.TdList1, typeVas[f.TdString]);

            typeVas[f.TyConstPrivateInt] = WriteIl2CppType((ulong)f.TdInt32, 0x8051, 0x08, valuetype: true);
            typeVas[f.TyPublicInt] = WriteIl2CppType((ulong)f.TdInt32, 0x0006, 0x08, valuetype: true);
            typeVas[f.TyPrivateListString] = WriteIl2CppType(gcListStr, 0x0001, 0x15);
            typeVas[f.TyPrivateVarTItem] = WriteIl2CppType(1, 0x0001, 0x13); // VAR gp 1 = TItem
            typeVas[f.TyActionInt] = WriteIl2CppType((ulong)f.TdObject, 0x0000, 0x12);
            typeVas[f.TyOutIntParam] = WriteIl2CppType((ulong)f.TdInt32, 0x0002, 0x08, byref: true, valuetype: true);
            typeVas[f.TyRefFloatParam] = WriteIl2CppType((ulong)f.TdSingle, 0x0000, 0x0C, byref: true, valuetype: true);
            typeVas[f.TyInStringParam] = WriteIl2CppType((ulong)f.TdString, 0x0001, 0x0E, byref: true);
            typeVas[f.TyMvarTTag] = WriteIl2CppType(2, 0x0000, 0x1E); // MVAR gp 2 = TTag

            var typesTableOff = Alloc(f.TotalBinaryTypes * ptrSize, ptrSize);
            for (var i = 0; i < f.TotalBinaryTypes; i++)
            {
                WritePtr(typesTableOff + i * ptrSize, typeVas[i]);
            }

            // Field offsets for InventoryBag`1 (4 fields: MaxSlots const=0, Capacity=0x20, m_labels=0x28, m_activeItem=0x30)
            var bagOffsets = new[] { 0, 0x20, 0x28, 0x30 };
            var bagFoOff = Alloc(bagOffsets.Length * 4, 4);
            for (var i = 0; i < bagOffsets.Length; i++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(dataBuf.AsSpan(bagFoOff + i * 4, 4), bagOffsets[i]);
            }

            var fieldOffsetsTableOff = Alloc(f.TotalTypes * ptrSize, ptrSize);
            WritePtr(fieldOffsetsTableOff + f.TdInventoryBag * ptrSize, DataVa(bagFoOff));

            var tdSizesTableOff = Alloc(f.TotalTypes * ptrSize, ptrSize);

            // Unity 6000.7 / 7000.0 (v112) 14-word Il2CppMetadataRegistration
            var metaRegOff = Alloc(14 * ptrSize, ptrSize);
            WriteCount(metaRegOff + 4 * ptrSize, f.TotalBinaryTypes);
            WritePtr(metaRegOff + 5 * ptrSize, DataVa(typesTableOff));
            WriteCount(metaRegOff + 6 * ptrSize, f.TotalTypes);
            WritePtr(metaRegOff + 7 * ptrSize, DataVa(fieldOffsetsTableOff));
            WriteCount(metaRegOff + 8 * ptrSize, f.TotalTypes);
            WritePtr(metaRegOff + 9 * ptrSize, DataVa(tdSizesTableOff));

            // CodeGenModules for mscorlib.dll, Gameplay.Core.dll, __Generated
            ulong WriteCString(string text)
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                var off = Alloc(bytes.Length + 1, 4);
                Buffer.BlockCopy(bytes, 0, dataBuf, off, bytes.Length);
                dataBuf[off + bytes.Length] = 0;
                return DataVa(off);
            }

            // Gameplay.Core.dll has 8 non-generated methods (tokens 0x06000001..0x06000008); TryAdd is token 0x06000006 (index 5)
            var gameMethodRvas = new ulong[] { 0x1010, 0x1020, 0x1040, 0x1060, 0x1080, 0x10A0, 0x10C0, 0x10E0 };
            var gameMethodPtrsOff = Alloc(gameMethodRvas.Length * ptrSize, ptrSize);
            for (var i = 0; i < gameMethodRvas.Length; i++)
            {
                WritePtr(gameMethodPtrsOff + i * ptrSize, imageBase + gameMethodRvas[i]);
            }

            var mod0Off = Alloc(4 * ptrSize, ptrSize);
            WritePtr(mod0Off, WriteCString("mscorlib.dll"));
            WriteCount(mod0Off + ptrSize, 0);

            var mod1Off = Alloc(4 * ptrSize, ptrSize);
            WritePtr(mod1Off, WriteCString("Gameplay.Core.dll"));
            WriteCount(mod1Off + ptrSize, gameMethodRvas.Length);
            WritePtr(mod1Off + 2 * ptrSize, DataVa(gameMethodPtrsOff));

            var mod2Off = Alloc(4 * ptrSize, ptrSize);
            WritePtr(mod2Off, WriteCString("__Generated"));
            WriteCount(mod2Off + ptrSize, 0);

            var modsArrayOff = Alloc(3 * ptrSize, ptrSize);
            WritePtr(modsArrayOff, DataVa(mod0Off));
            WritePtr(modsArrayOff + ptrSize, DataVa(mod1Off));
            WritePtr(modsArrayOff + 2 * ptrSize, DataVa(mod2Off));

            var codeRegTailOff = Alloc(2 * ptrSize, ptrSize);
            WriteCount(codeRegTailOff, 3);
            WritePtr(codeRegTailOff + ptrSize, DataVa(modsArrayOff));

            WriteMinimalPe64(binaryPath, imageBase, textRva, dataRva, dataBuf);
        }

        private static void WriteMinimalPe64(string path, ulong imageBase, uint textRva, uint dataRva, byte[] dataSection)
        {
            const uint fileAlign = 0x200;
            const uint sectionAlign = 0x1000;
            const uint textFileOff = 0x400;
            const uint textSize = 0x400;
            const uint dataFileOff = textFileOff + textSize;
            var dataSize = (uint)((dataSection.Length + fileAlign - 1) & ~(fileAlign - 1));
            var totalBytes = new byte[dataFileOff + dataSize];

            totalBytes[0] = (byte)'M';
            totalBytes[1] = (byte)'Z';
            const int peOffset = 0x80;
            BinaryPrimitives.WriteInt32LittleEndian(totalBytes.AsSpan(0x3C, 4), peOffset);

            totalBytes[peOffset] = (byte)'P';
            totalBytes[peOffset + 1] = (byte)'E';

            const ushort optHeaderSize = 0xF0;
            BinaryPrimitives.WriteUInt16LittleEndian(totalBytes.AsSpan(peOffset + 4, 2), 0x8664);
            BinaryPrimitives.WriteUInt16LittleEndian(totalBytes.AsSpan(peOffset + 6, 2), 2);
            BinaryPrimitives.WriteUInt16LittleEndian(totalBytes.AsSpan(peOffset + 20, 2), optHeaderSize);
            BinaryPrimitives.WriteUInt16LittleEndian(totalBytes.AsSpan(peOffset + 22, 2), 0x2022);

            var optOff = peOffset + 24;
            BinaryPrimitives.WriteUInt16LittleEndian(totalBytes.AsSpan(optOff, 2), 0x020B);
            BinaryPrimitives.WriteUInt64LittleEndian(totalBytes.AsSpan(optOff + 24, 8), imageBase);
            BinaryPrimitives.WriteUInt32LittleEndian(totalBytes.AsSpan(optOff + 32, 4), sectionAlign);
            BinaryPrimitives.WriteUInt32LittleEndian(totalBytes.AsSpan(optOff + 36, 4), fileAlign);
            var sizeOfImage = dataRva + ((dataSize + sectionAlign - 1) & ~(sectionAlign - 1));
            BinaryPrimitives.WriteUInt32LittleEndian(totalBytes.AsSpan(optOff + 56, 4), sizeOfImage);
            BinaryPrimitives.WriteUInt32LittleEndian(totalBytes.AsSpan(optOff + 60, 4), textFileOff);
            BinaryPrimitives.WriteUInt32LittleEndian(totalBytes.AsSpan(optOff + 108, 4), 16);

            void WriteSectionHeader(int idx, string name, uint virtSize, uint virtAddr, uint rawSize, uint rawPtr, uint chars)
            {
                var off = optOff + optHeaderSize + idx * 40;
                Encoding.ASCII.GetBytes(name).CopyTo(totalBytes, off);
                BinaryPrimitives.WriteUInt32LittleEndian(totalBytes.AsSpan(off + 8, 4), virtSize);
                BinaryPrimitives.WriteUInt32LittleEndian(totalBytes.AsSpan(off + 12, 4), virtAddr);
                BinaryPrimitives.WriteUInt32LittleEndian(totalBytes.AsSpan(off + 16, 4), rawSize);
                BinaryPrimitives.WriteUInt32LittleEndian(totalBytes.AsSpan(off + 20, 4), rawPtr);
                BinaryPrimitives.WriteUInt32LittleEndian(totalBytes.AsSpan(off + 36, 4), chars);
            }

            WriteSectionHeader(0, ".text", textSize, textRva, textSize, textFileOff, 0x60000020);
            WriteSectionHeader(1, ".data", (uint)dataSection.Length, dataRva, dataSize, dataFileOff, 0xC0000040);

            Array.Fill(totalBytes, (byte)0xC3, (int)textFileOff, (int)textSize);
            Buffer.BlockCopy(dataSection, 0, totalBytes, (int)dataFileOff, dataSection.Length);
            File.WriteAllBytes(path, totalBytes);
        }

        private static string CreateTempDirectory()
        {
            var dir = Path.Combine(Path.GetTempPath(), "assetstudio-il2cpp-v112-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
