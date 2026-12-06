#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AssetStudio.ExternalMiddleware;
using AssetStudio.ExternalMiddleware.Auxiliary;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class ExternalAuxiliaryFormatsTests
    {
        [Fact]
        public void CreateDefault_AutoDiscoversExternalAuxiliaryModuleWithHonestLicenseMatrix()
        {
            var startupDiagnostics = new List<ExternalDiagnostic>();
            var registry = ExternalMiddlewareRegistry.CreateDefault(startupDiagnostics: startupDiagnostics);

            Assert.Empty(startupDiagnostics);

            var matrix = registry.GetCapabilityAndLicenseMatrix();
            var entry = matrix.SingleOrDefault(m =>
                m.ModuleId.Equals(AuxiliaryDataModule.DefaultModuleId, StringComparison.OrdinalIgnoreCase));

            Assert.NotNull(entry);
            Assert.Equal("MIT", entry!.LicenseInfo.LicenseSpdx);
            Assert.True(entry.LicenseInfo.Redistributable);
            Assert.False(entry.LicenseInfo.RequiresExternalSdk);
            Assert.False(entry.LicenseInfo.UsesNativeCode);
            Assert.True(entry.HasDetector);
            Assert.True(entry.HasContainerReader);
            Assert.True(entry.HasExporter);
            Assert.False(entry.HasAudioDecoder);
            Assert.False(entry.HasPreviewer);

            Assert.Contains(".mo", entry.SupportedExtensions);
            Assert.Contains(".po", entry.SupportedExtensions);
            Assert.Contains(".arb", entry.SupportedExtensions);
            Assert.Contains(".csv", entry.SupportedExtensions);
            Assert.Contains(".tsv", entry.SupportedExtensions);
            Assert.Contains(".json", entry.SupportedExtensions);
            Assert.Contains(".skel", entry.SupportedExtensions);
            Assert.Contains(".moc3", entry.SupportedExtensions);
        }

        [Fact]
        public void Localization_GettextMoLittleEndian_ParsesHeaderContextAndEntries()
        {
            byte[] moBytes = BuildGettextMoFixture(
                bigEndian: false,
                entries: new[]
                {
                    ("", "Language: pt_BR\nContent-Type: text/plain; charset=UTF-8\n"),
                    ("menu\u0004start", "Iniciar"),
                    ("quit", "Sair")
                });

            var result = AuxiliaryDataModule.InspectBytes(moBytes, "ui_pt_BR.mo");

            Assert.Equal(AuxiliaryFormatKind.LocalizationTable, result.FormatKind);
            Assert.Equal(AuxiliaryDataModule.LocalizationMoFormatId, result.FormatId);
            Assert.NotNull(result.Localization);
            Assert.Equal("pt_BR", result.Localization!.Locale);
            Assert.Equal(2, result.Localization.EntryCount);
            Assert.Equal("little-endian", result.Localization.Metadata["endianness"]);

            var startEntry = result.Localization.Entries.Single(e => e.Key == "start");
            Assert.Equal("menu", startEntry.Context);
            Assert.Equal("Iniciar", startEntry.Value);
            Assert.Equal("pt_BR", startEntry.Locale);

            var quitEntry = result.Localization.Entries.Single(e => e.Key == "quit");
            Assert.Null(quitEntry.Context);
            Assert.Equal("Sair", quitEntry.Value);

            string exportedJson = LocalizationTableParser.ExportToJson(result.Localization);
            Assert.Contains("\"locale\": \"pt_BR\"", exportedJson);
            Assert.DoesNotContain("\r\n", exportedJson);
        }

        [Fact]
        public void Localization_GettextMoBigEndian_ParsesHeaderAndEntries()
        {
            byte[] moBytes = BuildGettextMoFixture(
                bigEndian: true,
                entries: new[]
                {
                    ("", "Language: ja\nContent-Type: text/plain; charset=UTF-8\n"),
                    ("greeting", "こんにちは"),
                    ("dialog\u0004confirm", "確認")
                });

            var result = AuxiliaryDataModule.InspectBytes(moBytes, "ui_ja.mo");

            Assert.Equal(AuxiliaryFormatKind.LocalizationTable, result.FormatKind);
            Assert.NotNull(result.Localization);
            Assert.Equal("ja", result.Localization!.Locale);
            Assert.Equal("big-endian", result.Localization.Metadata["endianness"]);
            Assert.Equal(2, result.Localization.EntryCount);
            Assert.Equal("こんにちは", result.Localization.Entries.Single(e => e.Key == "greeting").Value);
            Assert.Equal("dialog", result.Localization.Entries.Single(e => e.Key == "confirm").Context);
        }

        [Fact]
        public void Localization_GettextPo_ParsesContextMultilineAndEscapes()
        {
            string poText =
                "# Sample catalog\n" +
                "msgid \"\"\n" +
                "msgstr \"\"\n" +
                "\"Language: fr\\n\"\n" +
                "\"Content-Type: text/plain; charset=UTF-8\\n\"\n\n" +
                "msgctxt \"hud\"\n" +
                "msgid \"hp_label\"\n" +
                "msgstr \"Points de vie\"\n\n" +
                "msgid \"welcome_msg\"\n" +
                "msgstr \"Bonjour\\n\"\n" +
                "\"le monde\"\n";

            byte[] bytes = Encoding.UTF8.GetBytes(poText);
            var result = AuxiliaryDataModule.InspectBytes(bytes, "messages_fr.po");

            Assert.Equal(AuxiliaryFormatKind.LocalizationTable, result.FormatKind);
            Assert.Equal(AuxiliaryDataModule.LocalizationPoFormatId, result.FormatId);
            Assert.NotNull(result.Localization);
            Assert.Equal("fr", result.Localization!.Locale);
            Assert.Equal(2, result.Localization.EntryCount);

            var hp = result.Localization.Entries.Single(e => e.Key == "hp_label");
            Assert.Equal("hud", hp.Context);
            Assert.Equal("Points de vie", hp.Value);
            Assert.Equal("fr", hp.Locale);

            var welcome = result.Localization.Entries.Single(e => e.Key == "welcome_msg");
            Assert.Equal("Bonjour\nle monde", welcome.Value);
        }

        [Fact]
        public void Localization_CsvAndTsvTables_ParseQuotedFieldsAndMultipleLocales()
        {
            string csv =
                "Key,en,pt-BR,Context\r\n" +
                "btn_play,\"Play, Now\",\"Jogar \"\"Agora\"\"\",main_menu\r\n" +
                "btn_exit,Exit,Sair,main_menu\r\n";

            var csvResult = AuxiliaryDataModule.InspectBytes(Encoding.UTF8.GetBytes(csv), "strings.csv");
            Assert.Equal(AuxiliaryFormatKind.LocalizationTable, csvResult.FormatKind);
            Assert.Equal(AuxiliaryDataModule.LocalizationCsvFormatId, csvResult.FormatId);
            Assert.NotNull(csvResult.Localization);
            Assert.Equal(4, csvResult.Localization!.EntryCount);
            Assert.Contains(csvResult.Localization.Entries, e => e.Key == "btn_play" && e.Locale == "en" && e.Value == "Play, Now" && e.Context == "main_menu");
            Assert.Contains(csvResult.Localization.Entries, e => e.Key == "btn_play" && e.Locale == "pt-BR" && e.Value == "Jogar \"Agora\"");

            string tsv =
                "Key\tLocale\tValue\tContext\n" +
                "title\ten\tAdventure\theader\n" +
                "title\tes\tAventura\theader\n";

            var tsvResult = AuxiliaryDataModule.InspectBytes(Encoding.UTF8.GetBytes(tsv), "strings.tsv");
            Assert.Equal(AuxiliaryFormatKind.LocalizationTable, tsvResult.FormatKind);
            Assert.Equal(AuxiliaryDataModule.LocalizationTsvFormatId, tsvResult.FormatId);
            Assert.Equal(2, tsvResult.Localization!.EntryCount);
            Assert.Contains(tsvResult.Localization.Entries, e => e.Key == "title" && e.Locale == "es" && e.Value == "Aventura" && e.Context == "header");
        }

        [Fact]
        public void Localization_ArbAndJsonCatalogs_ParseLocaleAndContextMetadata()
        {
            string arb =
                "{\n" +
                "  \"@@locale\": \"en_US\",\n" +
                "  \"appTitle\": \"Sample Studio\",\n" +
                "  \"@appTitle\": { \"description\": \"Main window title\" },\n" +
                "  \"saveButton\": \"Save\"\n" +
                "}\n";

            var arbResult = AuxiliaryDataModule.InspectBytes(Encoding.UTF8.GetBytes(arb), "app_en.arb");
            Assert.Equal(AuxiliaryFormatKind.LocalizationTable, arbResult.FormatKind);
            Assert.Equal(AuxiliaryDataModule.LocalizationArbFormatId, arbResult.FormatId);
            Assert.Equal("en_US", arbResult.Localization!.Locale);
            Assert.Equal(2, arbResult.Localization.EntryCount);
            Assert.Equal("Main window title", arbResult.Localization.Entries.Single(e => e.Key == "appTitle").Context);

            string jsonLoc = "{ \"play\": \"Jugar\", \"pause\": \"Pausa\" }";
            var jsonResult = AuxiliaryDataModule.InspectBytes(Encoding.UTF8.GetBytes(jsonLoc), "strings_es.json");
            Assert.Equal(AuxiliaryFormatKind.LocalizationTable, jsonResult.FormatKind);
            Assert.Equal(AuxiliaryDataModule.LocalizationJsonFormatId, jsonResult.FormatId);
            Assert.Equal("es", jsonResult.Localization!.Locale);
            Assert.Equal(2, jsonResult.Localization.EntryCount);
        }

        [Fact]
        public void Format2D_SpineJsonAndBinary_InspectsMetadataAndPreservesBinaryIntact()
        {
            string spineJson =
                "{\n" +
                "  \"skeleton\": { \"hash\": \"abc123\", \"spine\": \"4.1.24\", \"width\": 256, \"height\": 512, \"images\": \"./images/\" },\n" +
                "  \"bones\": [ { \"name\": \"root\" }, { \"name\": \"torso\", \"parent\": \"root\" }, { \"name\": \"head\", \"parent\": \"torso\" } ],\n" +
                "  \"slots\": [ { \"name\": \"body\", \"bone\": \"torso\" }, { \"name\": \"face\", \"bone\": \"head\" } ],\n" +
                "  \"skins\": [ { \"name\": \"default\", \"attachments\": {} }, { \"name\": \"alt\", \"attachments\": {} } ],\n" +
                "  \"animations\": { \"idle\": {}, \"walk\": {}, \"jump\": {} }\n" +
                "}\n";

            var jsonResult = AuxiliaryDataModule.InspectBytes(Encoding.UTF8.GetBytes(spineJson), "hero.skel.json");
            Assert.Equal(AuxiliaryFormatKind.Spine2D, jsonResult.FormatKind);
            Assert.Equal(AuxiliaryDataModule.SpineJsonFormatId, jsonResult.FormatId);
            Assert.NotNull(jsonResult.Format2D);
            Assert.Equal("4.1.24", jsonResult.Format2D!.RuntimeVersion);
            Assert.Equal(3, jsonResult.Format2D.BoneCount);
            Assert.Equal(2, jsonResult.Format2D.SlotCount);
            Assert.Equal(2, jsonResult.Format2D.SkinCount);
            Assert.Equal(3, jsonResult.Format2D.AnimationCount);
            Assert.Contains("./images/", jsonResult.Format2D.TextureReferences);

            byte[] spine4Bin = BuildSpineBinaryFixture(isVersion4: true, version: "4.1.24", x: -50f, y: 0f, width: 200f, height: 400f);
            var binResult = AuxiliaryDataModule.InspectBytes(spine4Bin, "hero.skel");
            Assert.Equal(AuxiliaryFormatKind.Spine2D, binResult.FormatKind);
            Assert.Equal(AuxiliaryDataModule.SpineBinaryFormatId, binResult.FormatId);
            Assert.NotNull(binResult.Format2D);
            Assert.Equal("4.1.24", binResult.Format2D!.RuntimeVersion);
            Assert.True(binResult.Format2D.IsBinaryContainer);
            Assert.Equal("200", binResult.Format2D.Metadata["boundsWidth"]);
            Assert.Equal("400", binResult.Format2D.Metadata["boundsHeight"]);
            Assert.NotNull(binResult.BinaryPreservation);
            Assert.True(binResult.BinaryPreservation!.RawBytesPreserved);
            Assert.Equal(spine4Bin, binResult.BinaryPreservation.RawBytes.ToArray());
            Assert.Equal(ComputeSha256(spine4Bin), binResult.BinaryPreservation.Sha256Hex);

            byte[] spine3Bin = BuildSpineBinaryFixture(isVersion4: false, version: "3.8.99", x: -10f, y: 5f, width: 128f, height: 256f);
            var bin3Result = AuxiliaryDataModule.InspectBytes(spine3Bin, "npc.skel");
            Assert.Equal(AuxiliaryFormatKind.Spine2D, bin3Result.FormatKind);
            Assert.Equal("3.8.99", bin3Result.Format2D!.RuntimeVersion);
            Assert.Equal(spine3Bin, bin3Result.BinaryPreservation!.RawBytes.ToArray());
        }

        [Fact]
        public void Format2D_Live2DModel3AndMoc3_InspectsReferencesAndPreservesBinaryIntact()
        {
            string model3Json =
                "{\n" +
                "  \"Version\": 3,\n" +
                "  \"FileReferences\": {\n" +
                "    \"Moc\": \"avatar.moc3\",\n" +
                "    \"Textures\": [ \"textures/texture_00.png\", \"textures/texture_01.png\" ],\n" +
                "    \"Physics\": \"avatar.physics3.json\",\n" +
                "    \"Pose\": \"avatar.pose3.json\",\n" +
                "    \"Expressions\": [ { \"Name\": \"Smile\", \"File\": \"expressions/smile.exp3.json\" } ],\n" +
                "    \"Motions\": {\n" +
                "      \"Idle\": [ { \"File\": \"motions/idle_01.motion3.json\" }, { \"File\": \"motions/idle_02.motion3.json\" } ],\n" +
                "      \"Tap\": [ { \"File\": \"motions/tap_01.motion3.json\" } ]\n" +
                "    }\n" +
                "  }\n" +
                "}\n";

            var model3Result = AuxiliaryDataModule.InspectBytes(Encoding.UTF8.GetBytes(model3Json), "avatar.model3.json");
            Assert.Equal(AuxiliaryFormatKind.Live2DModel3, model3Result.FormatKind);
            Assert.Equal(AuxiliaryDataModule.Live2DModel3FormatId, model3Result.FormatId);
            Assert.Equal("Cubism 3", model3Result.Format2D!.RuntimeVersion);
            Assert.Equal(3, model3Result.Format2D.AnimationCount);
            Assert.Equal(2, model3Result.Format2D.TextureReferences.Count);
            Assert.Contains("avatar.moc3", model3Result.Format2D.CompanionReferences);
            Assert.Contains("avatar.physics3.json", model3Result.Format2D.CompanionReferences);
            Assert.Contains("expressions/smile.exp3.json", model3Result.Format2D.CompanionReferences);
            Assert.Contains("motions/idle_01.motion3.json", model3Result.Format2D.CompanionReferences);

            byte[] moc3Bytes = new byte[64];
            moc3Bytes[0] = (byte)'M';
            moc3Bytes[1] = (byte)'O';
            moc3Bytes[2] = (byte)'C';
            moc3Bytes[3] = (byte)'3';
            moc3Bytes[4] = 4; // Cubism 4.2
            moc3Bytes[5] = 0; // little-endian
            for (int i = 6; i < moc3Bytes.Length; i++)
            {
                moc3Bytes[i] = (byte)(i * 7);
            }

            var moc3Result = AuxiliaryDataModule.InspectBytes(moc3Bytes, "avatar.moc3");
            Assert.Equal(AuxiliaryFormatKind.Live2DModel3, moc3Result.FormatKind);
            Assert.Equal(AuxiliaryDataModule.Live2DMoc3FormatId, moc3Result.FormatId);
            Assert.Equal("Cubism 4.2 (moc3 v4)", moc3Result.Format2D!.RuntimeVersion);
            Assert.True(moc3Result.Format2D.IsBinaryContainer);
            Assert.NotNull(moc3Result.BinaryPreservation);
            Assert.True(moc3Result.BinaryPreservation!.RawBytesPreserved);
            Assert.Equal(moc3Bytes, moc3Result.BinaryPreservation.RawBytes.ToArray());
            Assert.Equal(ComputeSha256(moc3Bytes), moc3Result.BinaryPreservation.Sha256Hex);
            Assert.Equal("MOC3", moc3Result.BinaryPreservation.DetectedMagic);
        }

        [Fact]
        public void Format2D_DragonBonesSkeletonAndAtlas_InspectsCountsAndTextureReferences()
        {
            string skeJson =
                "{\n" +
                "  \"frameRate\": 24,\n" +
                "  \"name\": \"robot\",\n" +
                "  \"version\": \"5.5\",\n" +
                "  \"compatibleVersion\": \"5.5\",\n" +
                "  \"armature\": [\n" +
                "    {\n" +
                "      \"name\": \"main\",\n" +
                "      \"bone\": [ { \"name\": \"root\" }, { \"name\": \"arm\" } ],\n" +
                "      \"slot\": [ { \"name\": \"body\" }, { \"name\": \"weapon\" }, { \"name\": \"shield\" } ],\n" +
                "      \"skin\": [ { \"name\": \"default\", \"slot\": [] } ],\n" +
                "      \"animation\": [ { \"name\": \"idle\" }, { \"name\": \"attack\" } ]\n" +
                "    }\n" +
                "  ]\n" +
                "}\n";

            var skeResult = AuxiliaryDataModule.InspectBytes(Encoding.UTF8.GetBytes(skeJson), "robot_ske.json");
            Assert.Equal(AuxiliaryFormatKind.DragonBones, skeResult.FormatKind);
            Assert.Equal(AuxiliaryDataModule.DragonBonesFormatId, skeResult.FormatId);
            Assert.Equal("5.5", skeResult.Format2D!.RuntimeVersion);
            Assert.Equal(2, skeResult.Format2D.BoneCount);
            Assert.Equal(3, skeResult.Format2D.SlotCount);
            Assert.Equal(1, skeResult.Format2D.SkinCount);
            Assert.Equal(2, skeResult.Format2D.AnimationCount);

            string texJson =
                "{\n" +
                "  \"name\": \"robot\",\n" +
                "  \"imagePath\": \"robot_tex.png\",\n" +
                "  \"width\": 512,\n" +
                "  \"height\": 512,\n" +
                "  \"SubTexture\": [ { \"name\": \"body\" }, { \"name\": \"arm\" } ]\n" +
                "}\n";

            var texResult = AuxiliaryDataModule.InspectBytes(Encoding.UTF8.GetBytes(texJson), "robot_tex.json");
            Assert.Equal(AuxiliaryFormatKind.DragonBones, texResult.FormatKind);
            Assert.Contains("robot_tex.png", texResult.Format2D!.TextureReferences);
            Assert.Equal("2", texResult.Format2D.Metadata["subTextureCount"]);
        }

        [Theory]
        [InlineData("opaque_blob.txt")]
        [InlineData("custom_table.dat")]
        [InlineData("binary_disguised.csv")]
        public void UnknownBinary_WithTextOrDataExtensions_IsNeverMisclassifiedAndPreservesRawBytesAndSha256(string fileName)
        {
            byte[] rawBinary = new byte[]
            {
                0x4B, 0x45, 0x59, 0x2C, 0x56, 0x41, 0x4C, 0x00, // "KEY,VAL\0" -> NUL byte!
                0xFF, 0xFE, 0x01, 0x02, 0x1B, 0x80, 0x99, 0xAA,
                0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x07, 0x10, 0xC3
            };
            string expectedSha256 = ComputeSha256(rawBinary);

            var inspection = AuxiliaryDataModule.InspectBytes(rawBinary, fileName);
            Assert.Equal(AuxiliaryFormatKind.UnknownBinary, inspection.FormatKind);
            Assert.Equal(AuxiliaryDataModule.UnknownBinaryFormatId, inspection.FormatId);
            Assert.Null(inspection.Localization);
            Assert.Null(inspection.Format2D);
            Assert.NotNull(inspection.BinaryPreservation);
            Assert.True(inspection.BinaryPreservation!.RawBytesPreserved);
            Assert.Equal(rawBinary.Length, inspection.BinaryPreservation.SizeBytes);
            Assert.Equal(expectedSha256, inspection.BinaryPreservation.Sha256Hex);
            Assert.Equal(rawBinary, inspection.BinaryPreservation.RawBytes.ToArray());
            Assert.StartsWith("4B 45 59 2C", inspection.BinaryPreservation.HexPreview);
            Assert.NotEmpty(inspection.Diagnostics);

            // End-to-end verification through ExternalMiddlewareRegistry (detect + inspect + export)
            string tempDir = Path.Combine(Path.GetTempPath(), "assetstudio_aux_test_" + Guid.NewGuid().ToString("N"));
            string outDir = Path.Combine(tempDir, "out");
            Directory.CreateDirectory(tempDir);
            try
            {
                string filePath = Path.Combine(tempDir, fileName);
                File.WriteAllBytes(filePath, rawBinary);

                var registry = ExternalMiddlewareRegistry.CreateDefault();
                var readResult = registry.InspectFile(filePath, tempDir);
                Assert.True(readResult.Success);
                Assert.NotNull(readResult.Resource);
                Assert.Equal(AuxiliaryDataModule.DefaultModuleId, readResult.Resource!.ModuleId);
                Assert.Equal(AuxiliaryDataModule.UnknownBinaryFormatId, readResult.Resource.FormatId);
                Assert.Equal("true", readResult.Resource.Metadata["binaryPreserved"]);
                Assert.Equal(expectedSha256, readResult.Resource.Metadata["sha256"]);

                var exportResult = registry.ExportResource(readResult.Resource, outDir);
                Assert.True(exportResult.Success);
                Assert.NotNull(exportResult.MetadataSidecarPath);
                Assert.True(File.Exists(exportResult.MetadataSidecarPath));

                var preservedEntry = Assert.Single(exportResult.Streams);
                Assert.True(preservedEntry.Exported);
                Assert.Equal("raw-binary-preserved", preservedEntry.Codec);
                Assert.NotNull(preservedEntry.OutputPath);
                Assert.True(File.Exists(preservedEntry.OutputPath));

                byte[] exportedBytes = File.ReadAllBytes(preservedEntry.OutputPath!);
                Assert.Equal(rawBinary, exportedBytes);

                using var sidecarDoc = JsonDocument.Parse(File.ReadAllText(exportResult.MetadataSidecarPath!));
                var bp = sidecarDoc.RootElement.GetProperty("inspection").GetProperty("binaryPreservation");
                Assert.Equal(expectedSha256, bp.GetProperty("sha256Hex").GetString());
                Assert.True(bp.GetProperty("rawBytesPreserved").GetBoolean());
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [Fact]
        public void ResourceLimits_EnforcesSizeAndEntryCountBudgetsInO1()
        {
            byte[] moBytes = BuildGettextMoFixture(
                bigEndian: false,
                entries: new[]
                {
                    ("k1", "v1"),
                    ("k2", "v2"),
                    ("k3", "v3"),
                    ("k4", "v4")
                });

            var tightSize = new ExternalResourceLimits { MaxContainerSizeBytes = 16 };
            var sizeEx = Assert.Throws<ExternalResourceLimitException>(() =>
                AuxiliaryDataModule.InspectBytes(moBytes, "oversized.mo", tightSize));
            Assert.Equal(ExternalResourceLimitKind.ContainerSizeBytes, sizeEx.LimitKind);

            var tightEntries = new ExternalResourceLimits { MaxEntryCount = 2 };
            var entryEx = Assert.Throws<ExternalResourceLimitException>(() =>
                AuxiliaryDataModule.InspectBytes(moBytes, "too_many.mo", tightEntries));
            Assert.Equal(ExternalResourceLimitKind.EntryCount, entryEx.LimitKind);

            string csv = "Key,en\nk1,v1\nk2,v2\nk3,v3\n";
            var csvEx = Assert.Throws<ExternalResourceLimitException>(() =>
                AuxiliaryDataModule.InspectBytes(Encoding.UTF8.GetBytes(csv), "too_many.csv", tightEntries));
            Assert.Equal(ExternalResourceLimitKind.EntryCount, csvEx.LimitKind);
        }

        private static string ComputeSha256(byte[] data)
        {
            return Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        }

        private static byte[] BuildGettextMoFixture(bool bigEndian, IReadOnlyList<(string Key, string Value)> entries)
        {
            int count = entries.Count;
            int headerSize = 28;
            int origTableOffset = headerSize;
            int transTableOffset = origTableOffset + (count * 8);
            int stringDataStart = transTableOffset + (count * 8);

            var origBytes = entries.Select(e => Encoding.UTF8.GetBytes(e.Key)).ToArray();
            var transBytes = entries.Select(e => Encoding.UTF8.GetBytes(e.Value)).ToArray();

            int totalSize = stringDataStart;
            for (int i = 0; i < count; i++)
            {
                totalSize += origBytes[i].Length + 1 + transBytes[i].Length + 1;
            }

            byte[] buffer = new byte[totalSize];
            WriteUInt32(buffer.AsSpan(0, 4), LocalizationTableParser.GettextMoMagicLittleEndian, bigEndian);
            WriteUInt32(buffer.AsSpan(4, 4), 0u, bigEndian);
            WriteUInt32(buffer.AsSpan(8, 4), (uint)count, bigEndian);
            WriteUInt32(buffer.AsSpan(12, 4), (uint)origTableOffset, bigEndian);
            WriteUInt32(buffer.AsSpan(16, 4), (uint)transTableOffset, bigEndian);
            WriteUInt32(buffer.AsSpan(20, 4), 0u, bigEndian);
            WriteUInt32(buffer.AsSpan(24, 4), 0u, bigEndian);

            int cursor = stringDataStart;
            for (int i = 0; i < count; i++)
            {
                int descPos = origTableOffset + (i * 8);
                WriteUInt32(buffer.AsSpan(descPos, 4), (uint)origBytes[i].Length, bigEndian);
                WriteUInt32(buffer.AsSpan(descPos + 4, 4), (uint)cursor, bigEndian);
                Buffer.BlockCopy(origBytes[i], 0, buffer, cursor, origBytes[i].Length);
                cursor += origBytes[i].Length + 1;
            }

            for (int i = 0; i < count; i++)
            {
                int descPos = transTableOffset + (i * 8);
                WriteUInt32(buffer.AsSpan(descPos, 4), (uint)transBytes[i].Length, bigEndian);
                WriteUInt32(buffer.AsSpan(descPos + 4, 4), (uint)cursor, bigEndian);
                Buffer.BlockCopy(transBytes[i], 0, buffer, cursor, transBytes[i].Length);
                cursor += transBytes[i].Length + 1;
            }

            return buffer;
        }

        private static byte[] BuildSpineBinaryFixture(bool isVersion4, string version, float x, float y, float width, float height)
        {
            using var ms = new MemoryStream();
            if (isVersion4)
            {
                ms.Write(new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88 });
            }
            else
            {
                WriteSpineVarintString(ms, "hash3x");
            }

            WriteSpineVarintString(ms, version);

            Span<byte> fbuf = stackalloc byte[4];
            BinaryPrimitives.WriteSingleBigEndian(fbuf, x);
            ms.Write(fbuf);
            BinaryPrimitives.WriteSingleBigEndian(fbuf, y);
            ms.Write(fbuf);
            BinaryPrimitives.WriteSingleBigEndian(fbuf, width);
            ms.Write(fbuf);
            BinaryPrimitives.WriteSingleBigEndian(fbuf, height);
            ms.Write(fbuf);

            // Trailing arbitrary binary payload to ensure full preservation
            ms.Write(new byte[] { 0x00, 0xFF, 0x01, 0x02, 0x03, 0x7F });
            return ms.ToArray();
        }

        private static void WriteSpineVarintString(Stream stream, string value)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(value);
            int lenPlusOne = utf8.Length + 1;
            while (lenPlusOne >= 0x80)
            {
                stream.WriteByte((byte)((lenPlusOne & 0x7F) | 0x80));
                lenPlusOne >>= 7;
            }
            stream.WriteByte((byte)lenPlusOne);
            stream.Write(utf8);
        }

        private static void WriteUInt32(Span<byte> dest, uint value, bool bigEndian)
        {
            if (bigEndian)
            {
                BinaryPrimitives.WriteUInt32BigEndian(dest, value);
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(dest, value);
            }
        }
    }
}
