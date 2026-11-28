using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AssetStudio.Avalonia.Services.ProjectAnalysis;
using AssetStudio.Avalonia.Services.Scripting;
using Xunit;

namespace AssetStudio.Tests
{
    public partial class Phase2ScriptDecompilerTests
    {
        [Theory]
        [InlineData(27)]
        [InlineData(31)]
        public void Il2CppMetadataReader_DiagnosesMissingTypes_AssemblyNotInBuild_TypeStripped_EditorOnly_AndUnreadable(int version)
        {
            var tempRoot = CreateTempDirectory();
            try
            {
                var metadataPath = Path.Combine(tempRoot, "global-metadata.dat");
                WriteSyntheticIl2CppMetadata(metadataPath, version);
                var reader = new Il2CppMetadataReader();

                // 1) Whole assembly removed from the player build by managed stripping
                var assemblyGone = reader.DiagnoseMissingType(metadataPath, new ScriptLookupRequest
                {
                    AssemblyName = "USD.NET",
                    Namespace = "pxr",
                    ClassName = "SWIGTYPE_p_UsdCollectionMembershipQuery"
                });

                Assert.NotNull(assemblyGone);
                Assert.Equal(Il2CppTypeAvailability.AssemblyNotInBuild, assemblyGone!.Availability);
                Assert.Equal(version, assemblyGone.MetadataVersion);
                Assert.Equal(2, assemblyGone.ImageCount);
                Assert.Equal(9, assemblyGone.TypeCount);
                Assert.Null(assemblyGone.AssemblyImageName);
                Assert.False(assemblyGone.IsEditorOnlySymbol);
                Assert.Empty(assemblyGone.SimilarTypes);

                var assemblyMessage = assemblyGone.FormatMessage("pxr.SWIGTYPE_p_UsdCollectionMembershipQuery", "USD.NET");
                Assert.Contains("Type 'pxr.SWIGTYPE_p_UsdCollectionMembershipQuery' has no code in this build", assemblyMessage, StringComparison.Ordinal);
                Assert.Contains($"assembly 'USD.NET' is not in global-metadata.dat (v{version}, 2 assemblies, 9 types)", assemblyMessage, StringComparison.Ordinal);
                Assert.Contains("managed code stripping", assemblyMessage, StringComparison.Ordinal);
                Assert.DoesNotContain("Managed DLLs", assemblyMessage, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Scripts Folder", assemblyMessage, StringComparison.OrdinalIgnoreCase);

                // 2) Assembly is in the build but the type itself was stripped; closest kept type is suggested
                var typeGone = reader.DiagnoseMissingType(metadataPath, new ScriptLookupRequest
                {
                    AssemblyName = "Assembly-CSharp.dll",
                    Namespace = "Demo.Gameplay",
                    ClassName = "InventoryBaggage"
                });

                Assert.NotNull(typeGone);
                Assert.Equal(Il2CppTypeAvailability.TypeStrippedFromAssembly, typeGone!.Availability);
                Assert.Equal("Assembly-CSharp.dll", typeGone.AssemblyImageName);
                Assert.Equal(3, typeGone.AssemblyTypeCount);
                Assert.False(typeGone.IsEditorOnlySymbol);
                Assert.Equal(new[] { "Demo.Gameplay.InventoryBag`1" }, typeGone.SimilarTypes);

                var typeMessage = typeGone.FormatMessage("Demo.Gameplay.InventoryBaggage", "Assembly-CSharp.dll");
                Assert.Contains($"assembly 'Assembly-CSharp.dll' is in global-metadata.dat (v{version}, 2 assemblies, 9 types) with 3 types, but this type is not one of them", typeMessage, StringComparison.Ordinal);
                Assert.Contains("Similar types kept in the build: Demo.Gameplay.InventoryBag`1.", typeMessage, StringComparison.Ordinal);
                Assert.DoesNotContain("editor-only", typeMessage, StringComparison.Ordinal);

                // Only genuinely close names are suggested: no substring or bigram noise
                var noise = reader.DiagnoseMissingType(metadataPath, new ScriptLookupRequest
                {
                    AssemblyName = "Assembly-CSharp.dll",
                    Namespace = "Demo.Gameplay",
                    ClassName = "XXActorStateYYMuchLongerSuffix"
                });
                Assert.Empty(noise!.SimilarTypes);

                var close = reader.DiagnoseMissingType(metadataPath, new ScriptLookupRequest
                {
                    AssemblyName = "Assembly-CSharp.dll",
                    Namespace = "Demo.Gameplay",
                    ClassName = "ActorStateExtra"
                });
                Assert.Equal(new[] { "Demo.Gameplay.ActorState" }, close!.SimilarTypes);

                // Obfuscated assemblies soften the verdict: the type may have been renamed instead of stripped
                Assert.False(typeGone.NamesLookObfuscated);
                var obfuscated = new Il2CppTypeLookupDiagnosis
                {
                    Availability = Il2CppTypeAvailability.TypeStrippedFromAssembly,
                    MetadataVersion = 31,
                    ImageCount = 40,
                    TypeCount = 12000,
                    AssemblyImageName = "Game.dll",
                    AssemblyTypeCount = 900,
                    NamesLookObfuscated = true
                };
                Assert.Contains(
                    "assembly 'Game.dll' is in global-metadata.dat (v31, 40 assemblies, 12,000 types) with 900 types, but this type is not one of them. " +
                    "Managed code stripping removed it from the player build, or it was renamed: a significant share of the type names in this assembly look obfuscated, so it may exist under a different name.",
                    obfuscated.FormatMessage("A.B", null),
                    StringComparison.Ordinal);

                // 3) Editor-only namespace explains itself
                var editorOnly = reader.DiagnoseMissingType(metadataPath, new ScriptLookupRequest
                {
                    AssemblyName = "Assembly-CSharp.dll",
                    Namespace = "Demo.Gameplay.Editor",
                    ClassName = "ActionMapsView"
                });

                Assert.NotNull(editorOnly);
                Assert.Equal(Il2CppTypeAvailability.TypeStrippedFromAssembly, editorOnly!.Availability);
                Assert.True(editorOnly.IsEditorOnlySymbol);
                Assert.Empty(editorOnly.SimilarTypes);
                Assert.Contains("(editor-only code is never shipped)", editorOnly.FormatMessage("Demo.Gameplay.Editor.ActionMapsView", null), StringComparison.Ordinal);

                // 4) Requests without an assembly name cannot blame a whole assembly
                var noAssembly = reader.DiagnoseMissingType(metadataPath, new ScriptLookupRequest { Namespace = "Demo.Gameplay", ClassName = "MissingThing" });
                Assert.Equal(Il2CppTypeAvailability.TypeStrippedFromAssembly, noAssembly!.Availability);
                Assert.Null(noAssembly.AssemblyImageName);
                Assert.Contains("it is not among the types compiled into global-metadata.dat", noAssembly.FormatMessage("MissingThing", string.Empty), StringComparison.Ordinal);

                // 5) Unreadable metadata is reported as such instead of claiming the type was stripped
                var corruptPath = Path.Combine(tempRoot, "corrupt.dat");
                File.WriteAllBytes(corruptPath, Enumerable.Repeat((byte)0xA5, 512).ToArray());
                var unreadable = reader.DiagnoseMissingType(corruptPath, new ScriptLookupRequest { ClassName = "AnyType" });
                Assert.NotNull(unreadable);
                Assert.Equal(Il2CppTypeAvailability.MetadataUnreadable, unreadable!.Availability);
                Assert.Contains("magic mismatch", unreadable.FormatMessage("AnyType", null), StringComparison.Ordinal);

                // 6) Nothing to diagnose without a class name or file
                Assert.Null(reader.DiagnoseMissingType(metadataPath, new ScriptLookupRequest { ClassName = string.Empty }));
                Assert.Null(reader.DiagnoseMissingType(Path.Combine(tempRoot, "absent.dat"), new ScriptLookupRequest { ClassName = "AnyType" }));
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }

        [Fact]
        public void ScriptViewerService_ReportsStrippedIl2CppTypes_InsteadOfGenericNotFoundHint()
        {
            var tempRoot = CreateTempDirectory();
            try
            {
                var gameRoot = Path.Combine(tempRoot, "StrippedIl2CppProject");
                var metadataDir = Path.Combine(gameRoot, "StrippedIl2CppProject_Data", "il2cpp_data", "Metadata");
                Directory.CreateDirectory(metadataDir);
                WriteSyntheticIl2CppMetadata(Path.Combine(metadataDir, "global-metadata.dat"), version: 31);

                using var viewer = new ScriptViewerService();

                var assemblyGone = viewer.ResolveScript(new ScriptLookupRequest
                {
                    AssemblyName = "USD.NET",
                    Namespace = "pxr",
                    ClassName = "SWIGTYPE_p_UsdCollectionMembershipQuery",
                    ProjectRoot = gameRoot,
                    ScriptingBackend = UnityScriptingBackend.Il2Cpp
                });

                Assert.False(assemblyGone.Success);
                Assert.Equal(ScriptSourceKind.Unavailable, assemblyGone.SourceKind);
                Assert.Equal("Not in build", assemblyGone.BackendBadge);
                Assert.Equal("USD.NET • Stripped from build", assemblyGone.SummaryText);
                Assert.Equal("pxr.SWIGTYPE_p_UsdCollectionMembershipQuery", assemblyGone.Title);
                Assert.Contains("assembly 'USD.NET' is not in global-metadata.dat", assemblyGone.DiagnosticMessage, StringComparison.Ordinal);
                Assert.DoesNotContain("Scripts Folder", assemblyGone.DiagnosticMessage, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("// No code for this type exists in the game build (see Status above).", assemblyGone.SourceCode, StringComparison.Ordinal);
                Assert.Contains("class SWIGTYPE_p_UsdCollectionMembershipQuery", assemblyGone.SourceCode, StringComparison.Ordinal);
                Assert.DoesNotContain("Script source is not available", assemblyGone.SourceCode, StringComparison.Ordinal);

                var typeGone = viewer.ResolveScript(new ScriptLookupRequest
                {
                    AssemblyName = "Assembly-CSharp.dll",
                    Namespace = "Demo.Gameplay",
                    ClassName = "InventoryBaggage",
                    ProjectRoot = gameRoot,
                    ScriptingBackend = UnityScriptingBackend.Il2Cpp
                });

                Assert.False(typeGone.Success);
                Assert.Equal("Not in build", typeGone.BackendBadge);
                Assert.Contains("but this type is not one of them", typeGone.DiagnosticMessage, StringComparison.Ordinal);
                Assert.Contains("Similar types kept in the build: Demo.Gameplay.InventoryBag`1", typeGone.DiagnosticMessage, StringComparison.Ordinal);

                // Mono projects keep the generic guidance even if a stray global-metadata.dat sits next to the build
                var monoMissing = viewer.ResolveScript(new ScriptLookupRequest
                {
                    AssemblyName = "Assembly-CSharp.dll",
                    Namespace = "Demo.Gameplay",
                    ClassName = "InventoryBaggage",
                    ProjectRoot = gameRoot,
                    ScriptingBackend = UnityScriptingBackend.Mono
                });

                Assert.False(monoMissing.Success);
                Assert.Equal("Unavailable", monoMissing.BackendBadge);
                Assert.Contains("was not found in available sources", monoMissing.DiagnosticMessage, StringComparison.Ordinal);
                Assert.Contains("Scripts Folder", monoMissing.DiagnosticMessage, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }

        [Theory]
        [InlineData(27)]
        [InlineData(31)]
        public void Il2CppMetadataReader_ExpandsNestedTypesInline_SkipsCompilerGenerated_AndStopsAtDepthLimit(int version)
        {
            var tempRoot = CreateTempDirectory();
            try
            {
                var metadataPath = Path.Combine(tempRoot, "global-metadata.dat");
                WriteSyntheticIl2CppMetadataWithNestedTypes(metadataPath, version);

                var reader = new Il2CppMetadataReader();
                var result = reader.TryExtractType(metadataPath, new ScriptLookupRequest
                {
                    AssemblyName = "Assembly-CSharp.dll",
                    Namespace = "Demo.Gameplay",
                    ClassName = "LightsBuilder"
                });

                Assert.NotNull(result);
                Assert.True(result!.Success, result.DiagnosticMessage);
                var source = result.SourceCode.Replace("\r\n", "\n", StringComparison.Ordinal);

                // Header states why there are no method bodies and where the native code lives
                Assert.Contains("// Note: IL2CPP builds contain no C# method bodies. The members below are reconstructed from metadata;\n//       their native code cannot be located because the IL2CPP binary was not found next to global-metadata.dat.\n", source, StringComparison.Ordinal);

                // Existing member rendering is unchanged (type stays indented inside its namespace block)
                Assert.Contains("namespace Demo.Gameplay\n{\n    public class LightsBuilder\n    {\n        // Fields (1)\n", source, StringComparison.Ordinal);
                Assert.Contains("int m_Capacity; // Token: 0x04000001", source, StringComparison.Ordinal);
                Assert.Contains("public void Reset(); // Token: 0x06000001", source, StringComparison.Ordinal);

                // Nested types become real declarations nested at the right indent, recursively
                Assert.Contains(
                    "        // Nested Types (3)\n" +
                    "        public enum ShadowMapFlags\n" +
                    "        {\n" +
                    "            None,\n" +
                    "            Cascade\n" +
                    "\n" +
                    "            // Nested Types (1)\n" +
                    "            public enum Depth2Kind\n" +
                    "            {\n" +
                    "                A\n" +
                    "\n" +
                    "                // Nested Types (1)\n" +
                    "                public enum Depth3Kind\n" +
                    "                {\n" +
                    "                    // Nested Types (1)\n" +
                    "                    // Not expanded (1): Depth4Kind\n" +
                    "                }\n" +
                    "            }\n" +
                    "        }\n" +
                    "\n" +
                    "        private struct ProcessJob\n" +
                    "        {\n" +
                    "            // Fields (1)\n",
                    source,
                    StringComparison.Ordinal);
                Assert.Contains("int m_Count; // Token: 0x04000005", source, StringComparison.Ordinal);
                Assert.Contains("            // Methods (1)\n            public void Execute(); // Token: 0x06000002\n        }\n", source, StringComparison.Ordinal);

                // Compiler-generated closures stay summarized, and the class still closes inside its namespace
                Assert.Contains("        // Not expanded (1): <>c\n    }\n}", source, StringComparison.Ordinal);
                Assert.DoesNotContain("class <>c", source, StringComparison.Ordinal);

                Assert.Contains(" • 1F / 0P / 1M • 4 nested types", result.SummaryText, StringComparison.Ordinal);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }

        [Fact]
        public void Il2CppMetadataReader_CapsNestedTypeExpansion_AndKeepsRemainingNamesListed()
        {
            var tempRoot = CreateTempDirectory();
            try
            {
                var metadataPath = Path.Combine(tempRoot, "global-metadata.dat");
                WriteSyntheticIl2CppMetadataWithNestedTypes(metadataPath, version: 31, siblingCount: 70);

                var reader = new Il2CppMetadataReader();
                var result = reader.TryExtractType(metadataPath, new ScriptLookupRequest
                {
                    AssemblyName = "Assembly-CSharp.dll",
                    Namespace = "Demo.Gameplay",
                    ClassName = "LightsBuilder"
                });

                Assert.NotNull(result);
                Assert.True(result!.Success, result.DiagnosticMessage);
                var source = result.SourceCode.Replace("\r\n", "\n", StringComparison.Ordinal);

                Assert.Contains("        // Nested Types (73)\n", source, StringComparison.Ordinal);
                Assert.Contains("private struct Sibling59\n", source, StringComparison.Ordinal);
                Assert.DoesNotContain("struct Sibling60", source, StringComparison.Ordinal);
                Assert.Contains("64 nested types", result.SummaryText, StringComparison.Ordinal);
                Assert.Contains("// Not expanded (11): <>c, Sibling60, Sibling61, Sibling62, Sibling63, Sibling64, Sibling65, Sibling66, Sibling67, Sibling68, Sibling69\n", source, StringComparison.Ordinal);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }

        /// <summary>
        /// Classic v27+ metadata for <c>Demo.Gameplay.LightsBuilder</c> with nested
        /// <c>ShadowMapFlags</c> (enum, itself nesting Depth2Kind → Depth3Kind → Depth4Kind),
        /// <c>ProcessJob</c> (struct) and the compiler-generated <c>&lt;&gt;c</c> closure.
        /// </summary>
        private static void WriteSyntheticIl2CppMetadataWithNestedTypes(string path, int version, int siblingCount = 0)
        {
            var stringPool = new MemoryStream();
            var stringOffsets = new Dictionary<string, int>(StringComparer.Ordinal);
            int AddStr(string s)
            {
                if (stringOffsets.TryGetValue(s, out var existing))
                {
                    return existing;
                }
                var offset = (int)stringPool.Position;
                var utf8 = Encoding.UTF8.GetBytes(s);
                stringPool.Write(utf8, 0, utf8.Length);
                stringPool.WriteByte(0);
                stringOffsets[s] = offset;
                return offset;
            }

            var sEmpty = AddStr(string.Empty);
            var sModule = AddStr("<Module>");
            var sMscorlibDll = AddStr("mscorlib.dll");
            var sGameDll = AddStr("Assembly-CSharp.dll");
            var sSystem = AddStr("System");
            var sObject = AddStr("Object");
            var sVoid = AddStr("Void");
            var sInt32 = AddStr("Int32");
            var sString = AddStr("String");
            var sEnum = AddStr("Enum");
            var sDemoNs = AddStr("Demo.Gameplay");
            var sLightsBuilder = AddStr("LightsBuilder");
            var sShadowMapFlags = AddStr("ShadowMapFlags");
            var sProcessJob = AddStr("ProcessJob");
            var sClosure = AddStr("<>c");
            var sDepth2Kind = AddStr("Depth2Kind");
            var sDepth3Kind = AddStr("Depth3Kind");
            var sDepth4Kind = AddStr("Depth4Kind");
            var siblingNames = Enumerable.Range(0, siblingCount).Select(i => AddStr($"Sibling{i:D2}")).ToArray();

            var sCapacity = AddStr("m_Capacity");
            var sValueField = AddStr("value__");
            var sNone = AddStr("None");
            var sCascade = AddStr("Cascade");
            var sCount = AddStr("m_Count");
            var sA = AddStr("A");
            var sReset = AddStr("Reset");
            var sExecute = AddStr("Execute");
            var sCtor = AddStr(".ctor");

            const int TyObject = 101;
            const int TyVoid = 102;
            const int TyInt32 = 103;
            const int TyString = 104;
            const int TyEnum = 105;
            const int TyLightsBuilder = 106;
            const int TyShadowMapFlags = 107;
            const int TyProcessJob = 108;
            const int TyClosure = 109;
            const int TyDepth2Kind = 110;
            const int TyDepth3Kind = 111;
            const int TyDepth4Kind = 112;

            // TypeDefs: 0..<Module>, 1..Object, 2..Void, 3..Int32, 4..String, 5..Enum (mscorlib),
            // 6..LightsBuilder, 7..ShadowMapFlags, 8..ProcessJob, 9..<>c, 10..Depth2Kind, 11..Depth3Kind, 12..Depth4Kind, 13+..siblings
            const int TdLightsBuilder = 6;
            const int TdShadowMapFlags = 7;
            const int TdProcessJob = 8;
            const int TdClosure = 9;
            const int TdDepth2Kind = 10;
            const int TdDepth3Kind = 11;
            const int TdDepth4Kind = 12;
            const int FirstSiblingTd = 13;
            var totalTypes = FirstSiblingTd + siblingCount;

            const int tdSize = 88;
            var methodSize = version >= 31 ? 36 : 32;
            const int fieldSize = 12;
            const int imgSize = 40;
            const int pairCount = 31;
            var headerSize = 8 + pairCount * 8;

            var fieldsMs = new MemoryStream();
            void WriteField(int nameIdx, int typeIdx, uint token)
            {
                var buf = new byte[fieldSize];
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), nameIdx);
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), typeIdx);
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(fieldSize - 4, 4), token);
                fieldsMs.Write(buf);
            }

            WriteField(sCapacity, TyInt32, 0x04000001);            // 0 LightsBuilder.m_Capacity
            WriteField(sValueField, TyInt32, 0x04000002);          // 1 ShadowMapFlags.value__
            WriteField(sNone, TyShadowMapFlags, 0x04000003);       // 2 ShadowMapFlags.None
            WriteField(sCascade, TyShadowMapFlags, 0x04000004);    // 3 ShadowMapFlags.Cascade
            WriteField(sCount, TyInt32, 0x04000005);               // 4 ProcessJob.m_Count
            WriteField(sValueField, TyInt32, 0x04000006);          // 5 Depth2Kind.value__
            WriteField(sA, TyDepth2Kind, 0x04000007);              // 6 Depth2Kind.A
            WriteField(sValueField, TyInt32, 0x04000008);          // 7 Depth3Kind.value__
            WriteField(sValueField, TyInt32, 0x04000009);          // 8 Depth4Kind.value__

            var methodsMs = new MemoryStream();
            void WriteMethod(int nameIdx, int declaringTd, int retType, uint token, ushort flags)
            {
                var buf = new byte[methodSize];
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), nameIdx);
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), declaringTd);
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), retType);
                if (methodSize == 36)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), 0x08000000);
                    BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(16, 4), -1);
                    BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(20, 4), -1);
                }
                else
                {
                    BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(12, 4), -1);
                    BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(16, 4), -1);
                }
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(methodSize - 12, 4), token);
                BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(methodSize - 8, 2), flags);
                BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(methodSize - 2, 2), 0);
                methodsMs.Write(buf);
            }

            WriteMethod(sReset, TdLightsBuilder, TyVoid, 0x06000001, 0x0086);    // public hidebysig
            WriteMethod(sExecute, TdProcessJob, TyVoid, 0x06000002, 0x0086);
            WriteMethod(sCtor, TdClosure, TyVoid, 0x06000003, 0x1886);          // public hidebysig specialname rtspecialname

            // NestedTypes entries: LightsBuilder -> [ShadowMapFlags, ProcessJob, <>c, siblings...], then the depth chain
            var nestedEntries = new List<int> { TdShadowMapFlags, TdProcessJob, TdClosure };
            nestedEntries.AddRange(Enumerable.Range(FirstSiblingTd, siblingCount));
            var nestedChainStart = nestedEntries.Count;
            nestedEntries.Add(TdDepth2Kind);
            nestedEntries.Add(TdDepth3Kind);
            nestedEntries.Add(TdDepth4Kind);

            var tdMs = new MemoryStream();
            void WriteTypeDef(
                int nameIdx, int nsIdx, int byvalIdx, int declaringByvalIdx, int parentIdx, int elementIdx,
                uint flags, int fStart, int mStart, int nestedStart,
                ushort mCount, ushort fCount, ushort nestedCount, uint bitfield, int tdIndex)
            {
                var buf = new byte[tdSize];
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), nameIdx);
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), nsIdx);
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), byvalIdx);
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(12, 4), declaringByvalIdx);
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(16, 4), parentIdx);
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(20, 4), elementIdx);
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(24, 4), -1);
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28, 4), flags);
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(32, 4), fStart);
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(36, 4), mStart);
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(40, 4), -1);
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(44, 4), -1);
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(48, 4), nestedStart);
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(52, 4), -1);

                BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(tdSize - 24, 2), mCount);
                BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(tdSize - 22, 2), 0);
                BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(tdSize - 20, 2), fCount);
                BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(tdSize - 16, 2), nestedCount);
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(tdSize - 8, 4), bitfield);
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(tdSize - 4, 4), 0x02000000u | (uint)(tdIndex + 1));
                tdMs.Write(buf);
            }

            WriteTypeDef(sModule, sEmpty, 100, -1, -1, 100, 0, -1, -1, -1, 0, 0, 0, 0, 0);
            WriteTypeDef(sObject, sSystem, TyObject, -1, -1, TyObject, 1, -1, -1, -1, 0, 0, 0, 0, 1);
            WriteTypeDef(sVoid, sSystem, TyVoid, -1, TyObject, TyVoid, 1, -1, -1, -1, 0, 0, 0, 1, 2);
            WriteTypeDef(sInt32, sSystem, TyInt32, -1, TyObject, TyInt32, 1, -1, -1, -1, 0, 0, 0, 1, 3);
            WriteTypeDef(sString, sSystem, TyString, -1, TyObject, TyString, 0x101, -1, -1, -1, 0, 0, 0, 0, 4);
            WriteTypeDef(sEnum, sSystem, TyEnum, -1, TyObject, TyEnum, 0x81, -1, -1, -1, 0, 0, 0, 0, 5);
            WriteTypeDef(sLightsBuilder, sDemoNs, TyLightsBuilder, -1, TyObject, TyLightsBuilder, 1, 0, 0, 0, 1, 1, (ushort)(3 + siblingCount), 0, TdLightsBuilder);
            WriteTypeDef(sShadowMapFlags, sEmpty, TyShadowMapFlags, TyLightsBuilder, TyEnum, TyInt32, 2, 1, -1, nestedChainStart, 0, 3, 1, 0x3, TdShadowMapFlags);
            WriteTypeDef(sProcessJob, sEmpty, TyProcessJob, TyLightsBuilder, -1, TyProcessJob, 3, 4, 1, -1, 1, 1, 0, 0x1, TdProcessJob);
            WriteTypeDef(sClosure, sEmpty, TyClosure, TyLightsBuilder, TyObject, TyClosure, 3, -1, 2, -1, 1, 0, 0, 0, TdClosure);
            WriteTypeDef(sDepth2Kind, sEmpty, TyDepth2Kind, TyShadowMapFlags, TyEnum, TyInt32, 2, 5, -1, nestedChainStart + 1, 0, 2, 1, 0x3, TdDepth2Kind);
            WriteTypeDef(sDepth3Kind, sEmpty, TyDepth3Kind, TyDepth2Kind, TyEnum, TyInt32, 2, 7, -1, nestedChainStart + 2, 0, 1, 1, 0x3, TdDepth3Kind);
            WriteTypeDef(sDepth4Kind, sEmpty, TyDepth4Kind, TyDepth3Kind, TyEnum, TyInt32, 2, 8, -1, -1, 0, 1, 0, 0x3, TdDepth4Kind);
            for (var s = 0; s < siblingCount; s++)
            {
                var byval = TyDepth4Kind + 1 + s;
                WriteTypeDef(siblingNames[s], sEmpty, byval, TyLightsBuilder, TyObject, byval, 3, -1, -1, -1, 0, 0, 0, 0x1, FirstSiblingTd + s);
            }

            var imgMs = new MemoryStream();
            void WriteImg(int nameIdx, int typeStart, int typeCount)
            {
                var buf = new byte[imgSize];
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), nameIdx);
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), typeStart);
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(12, 4), typeCount);
                imgMs.Write(buf);
            }

            WriteImg(sMscorlibDll, 0, 6);
            WriteImg(sGameDll, 6, totalTypes - 6);

            var nestedMs = new MemoryStream();
            foreach (var entry in nestedEntries)
            {
                var buf = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(buf, entry);
                nestedMs.Write(buf);
            }

            var sections = new byte[pairCount][];
            for (var i = 0; i < pairCount; i++) sections[i] = Array.Empty<byte>();
            sections[2] = stringPool.ToArray();
            sections[5] = methodsMs.ToArray();
            sections[11] = fieldsMs.ToArray();
            sections[15] = nestedMs.ToArray();
            sections[19] = tdMs.ToArray();
            sections[20] = imgMs.ToArray();

            using var outMs = new MemoryStream();
            var header = new byte[headerSize];
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), Il2CppMetadataReader.MetadataSanity);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4, 4), version);

            var cursor = headerSize;
            for (var i = 0; i < pairCount; i++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8 + i * 8, 4), cursor);
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12 + i * 8, 4), sections[i].Length);
                cursor += sections[i].Length;
            }

            outMs.Write(header);
            for (var i = 0; i < pairCount; i++)
            {
                if (sections[i].Length > 0)
                {
                    outMs.Write(sections[i]);
                }
            }

            File.WriteAllBytes(path, outMs.ToArray());
        }
    }
}
