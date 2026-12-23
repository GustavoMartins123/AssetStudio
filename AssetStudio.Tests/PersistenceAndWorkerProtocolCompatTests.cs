#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AssetStudio.Avalonia.Services;
using AssetStudio.BatchExport;
using AssetStudio.CLI;
using AssetStudio.Editing;
using AssetStudio.Extensions;
using AssetStudio.ExternalMiddleware;
using AssetStudio.Updates;
using Xunit;

namespace AssetStudio.Tests;

public sealed class PersistenceAndWorkerProtocolCompatTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly UTF8Encoding Utf8WithBom = new(encoderShouldEmitUTF8Identifier: true);

    [Fact]
    public void WorkspaceProductivityStore_LoadsLegacyUnversionedAndV4Documents_WithPresetsAndTabs()
    {
        WithTempDirectory(root =>
        {
            string legacyPath = Path.Combine(root, "legacy-workspace.json");
            const string legacyJson = """
                {
                  "bookmarks": [
                    {
                      "projectKey": "sample-proj",
                      "uniqueId": "asset-1",
                      "name": "HeroTex",
                      "typeName": "Texture2D",
                      "pathId": 42
                    }
                  ],
                  "projectLayouts": [
                    {
                      "projectKey": "sample-proj",
                      "activeActivity": 1,
                      "presets": [
                        {
                          "activity": 1,
                          "leftTab": 2,
                          "rightTab": 1,
                          "leftPaneWidthRatio": 0.42,
                          "rightSplitRatio": 0.61,
                          "preferredSearchFilter": "hero"
                        }
                      ]
                    }
                  ],
                  "projectTabs": [
                    {
                      "projectKey": "sample-proj",
                      "activeTabId": "tab-alpha",
                      "tabs": [
                        {
                          "tabId": "tab-alpha",
                          "contentKind": 1,
                          "title": "HeroTex",
                          "assetUniqueId": "asset-1",
                          "pathId": 42,
                          "isPinned": true,
                          "isActive": true
                        }
                      ]
                    }
                  ]
                }
                """;
            File.WriteAllText(legacyPath, legacyJson, Utf8NoBom);

            var legacyStore = new WorkspaceProductivityStore(legacyPath);
            AssetBookmarkEntry legacyBookmark = Assert.Single(legacyStore.GetBookmarks("sample-proj"));
            Assert.Equal("HeroTex", legacyBookmark.Name);
            Assert.Equal(WorkspaceActivityKind.Editing, legacyStore.GetActiveWorkspaceActivity("sample-proj"));
            WorkspaceLayoutPreset legacyPreset = legacyStore.GetWorkspaceLayoutPreset("sample-proj", WorkspaceActivityKind.Editing);
            Assert.Equal(WorkspaceLeftTab.AssetClasses, legacyPreset.LeftTab);
            Assert.Equal(WorkspaceRightTab.Dump, legacyPreset.RightTab);
            Assert.Equal(0.42, legacyPreset.LeftPaneWidthRatio, precision: 4);
            Assert.Equal("hero", legacyPreset.PreferredSearchFilter);

            ProjectWorkspaceTabsState legacyTabs = legacyStore.GetProjectWorkspaceTabsState("sample-proj");
            Assert.Equal("tab-alpha", legacyTabs.ActiveTabId);
            WorkspaceTabContext legacyTab = Assert.Single(legacyTabs.Tabs);
            Assert.Equal("HeroTex", legacyTab.Title);
            Assert.True(legacyTab.IsPinned);
            Assert.Empty(Directory.GetFiles(root, "*.bak"));

            string v4Path = Path.Combine(root, "v4-workspace.json");
            const string v4Json = """
                {
                  "schemaVersion": 4,
                  "projectLayouts": [
                    {
                      "projectKey": "proj-v4",
                      "activeActivity": 2,
                      "presets": [
                        {
                          "activity": 2,
                          "leftTab": 1,
                          "rightTab": 2,
                          "leftPaneWidthRatio": 0.55,
                          "rightSplitRatio": 0.45
                        }
                      ]
                    }
                  ],
                  "projectTabs": [
                    {
                      "projectKey": "proj-v4",
                      "activeTabId": "tab-v4",
                      "tabs": [
                        {
                          "tabId": "tab-v4",
                          "contentKind": 1,
                          "title": "MeshItem",
                          "assetUniqueId": "mesh-9",
                          "pathId": 99
                        }
                      ]
                    }
                  ]
                }
                """;
            File.WriteAllText(v4Path, v4Json, Utf8NoBom);

            var v4Store = new WorkspaceProductivityStore(v4Path);
            Assert.Equal(WorkspaceActivityKind.Comparison, v4Store.GetActiveWorkspaceActivity("proj-v4"));
            WorkspaceLayoutPreset v4Preset = v4Store.GetWorkspaceLayoutPreset("proj-v4", WorkspaceActivityKind.Comparison);
            Assert.Equal(WorkspaceLeftTab.AssetList, v4Preset.LeftTab);
            Assert.Equal(WorkspaceRightTab.References, v4Preset.RightTab);
            WorkspaceTabContext v4Tab = Assert.Single(v4Store.GetProjectWorkspaceTabsState("proj-v4").Tabs);
            Assert.Equal("tab-v4", v4Tab.TabId);
            Assert.Equal(99L, v4Tab.PathId);
            Assert.Empty(Directory.GetFiles(root, "*.bak"));
        });
    }

    [Fact]
    public void WorkspaceProductivityStore_FutureAndCorruptFiles_PreserveSingleBackupWithoutDuplicates()
    {
        WithTempDirectory(root =>
        {
            string futurePath = Path.Combine(root, "future-workspace.json");
            const string futureJson = """{"schemaVersion": 99, "bookmarks": [{"projectKey":"p","uniqueId":"u"}]}""";
            File.WriteAllText(futurePath, futureJson, Utf8NoBom);

            var futureStore = new WorkspaceProductivityStore(futurePath);
            Assert.Empty(futureStore.GetBookmarks("p"));
            futureStore.Reload();
            futureStore.Reload();

            string futureBackup = $"{futurePath}.future-v99.bak";
            Assert.True(File.Exists(futureBackup));
            Assert.Equal(futureJson, File.ReadAllText(futureBackup, Utf8NoBom));
            string[] futureBackups = Directory.GetFiles(root, "future-workspace.json.future-v99*.bak");
            Assert.Single(futureBackups);

            string corruptPath = Path.Combine(root, "corrupt-workspace.json");
            const string corruptA = "{ not valid json A";
            File.WriteAllText(corruptPath, corruptA, Utf8NoBom);

            var corruptStore = new WorkspaceProductivityStore(corruptPath);
            Assert.Empty(corruptStore.GetBookmarks("p"));
            corruptStore.Reload();
            corruptStore.Reload();

            string primaryCorruptBackup = $"{corruptPath}.corrupt.bak";
            Assert.True(File.Exists(primaryCorruptBackup));
            Assert.Equal(corruptA, File.ReadAllText(primaryCorruptBackup, Utf8NoBom));
            Assert.Single(Directory.GetFiles(root, "corrupt-workspace.json.corrupt*.bak"));

            const string corruptB = "{ not valid json B";
            File.WriteAllText(corruptPath, corruptB, Utf8NoBom);
            corruptStore.Reload();
            corruptStore.Reload();

            string[] allCorruptBackups = Directory.GetFiles(root, "corrupt-workspace.json.corrupt*.bak");
            Assert.Equal(2, allCorruptBackups.Length);
            Assert.Contains(allCorruptBackups, p => File.ReadAllText(p, Utf8NoBom) == corruptB);
        });
    }

    [Fact]
    public void SessionRecoveryService_LoadsLegacyUnversionedAndV1Checkpoints()
    {
        WithTempDirectory(root =>
        {
            string legacyPath = Path.Combine(root, "session-recovery-legacy.json");
            const string legacyJson = """
                {
                  "sessionId": "legacy-sess-1",
                  "projectKey": "proj-a",
                  "projectName": "Sample Project",
                  "isCleanShutdown": false,
                  "activeActivity": 1,
                  "selectedLeftTab": 1,
                  "selectedRightTab": 2,
                  "openLoadPaths": ["assets/main.bundle"],
                  "activeSearchQuery": "shader"
                }
                """;
            File.WriteAllText(legacyPath, legacyJson, Utf8NoBom);

            using (var service = new SessionRecoveryService(legacyPath))
            {
                SessionRecoveryState? recovered = service.DetectPendingRecovery();
                Assert.NotNull(recovered);
                Assert.Equal(1, recovered.SchemaVersion);
                Assert.Equal("legacy-sess-1", recovered.SessionId);
                Assert.Equal("Sample Project", recovered.ProjectName);
                Assert.Equal(WorkspaceActivityKind.Editing, recovered.ActiveActivity);
                Assert.Equal(WorkspaceRightTab.References, recovered.SelectedRightTab);
                Assert.Equal("shader", recovered.ActiveSearchQuery);
                Assert.Single(recovered.OpenLoadPaths);
            }

            string v1Path = Path.Combine(root, "session-recovery-v1.json");
            const string v1Json = """
                {
                  "schemaVersion": 1,
                  "sessionId": "v1-sess-2",
                  "projectKey": "proj-b",
                  "projectRootPath": "sample-root",
                  "isCleanShutdown": false
                }
                """;
            File.WriteAllText(v1Path, v1Json, Utf8NoBom);

            using (var service = new SessionRecoveryService(v1Path))
            {
                SessionRecoveryState? recovered = service.DetectPendingRecovery();
                Assert.NotNull(recovered);
                Assert.Equal(1, recovered.SchemaVersion);
                Assert.Equal("v1-sess-2", recovered.SessionId);
                Assert.Equal("sample-root", recovered.ProjectRootPath);
            }

            Assert.Empty(Directory.GetFiles(root, "*.bak"));
        });
    }

    [Fact]
    public void SessionRecoveryService_FutureAndCorruptCheckpoints_PreserveBackupsAndReturnNull()
    {
        WithTempDirectory(root =>
        {
            string futurePath = Path.Combine(root, "session-future.json");
            const string futureJson = """{"schemaVersion": 99, "sessionId": "future-1", "projectName": "Future"}""";
            File.WriteAllText(futurePath, futureJson, Utf8NoBom);

            using (var service = new SessionRecoveryService(futurePath))
            {
                Assert.Null(service.DetectPendingRecovery());
                Assert.Null(service.DetectPendingRecovery());
            }

            string futureBackup = $"{futurePath}.future-v99.bak";
            Assert.True(File.Exists(futureBackup));
            Assert.Equal(futureJson, File.ReadAllText(futureBackup, Utf8NoBom));
            Assert.Single(Directory.GetFiles(root, "session-future.json.future-v99*.bak"));

            string corruptPath = Path.Combine(root, "session-corrupt.json");
            const string corruptJson = "{ broken-checkpoint";
            File.WriteAllText(corruptPath, corruptJson, Utf8NoBom);

            using (var service = new SessionRecoveryService(corruptPath))
            {
                Assert.Null(service.DetectPendingRecovery());
                Assert.Null(service.DetectPendingRecovery());
            }

            string corruptBackup = $"{corruptPath}.corrupt.bak";
            Assert.True(File.Exists(corruptBackup));
            Assert.Equal(corruptJson, File.ReadAllText(corruptBackup, Utf8NoBom));
            Assert.Single(Directory.GetFiles(root, "session-corrupt.json.corrupt*.bak"));
        });
    }

    [Fact]
    public void MultiSessionRecoverySnapshot_NormalizesLegacyZero_AndFlagsFutureVersion()
    {
        var legacy = new MultiSessionRecoverySnapshot { SchemaVersion = 0 };
        MultiSessionRecoverySnapshot normalizedLegacy = legacy.Normalize();
        Assert.Equal(1, normalizedLegacy.SchemaVersion);
        Assert.True(normalizedLegacy.HasCompatibleSchemaVersion());
        Assert.False(normalizedLegacy.IsFutureSchemaVersion);

        var future = new MultiSessionRecoverySnapshot { SchemaVersion = 99 };
        MultiSessionRecoverySnapshot normalizedFuture = future.Normalize();
        Assert.Equal(99, normalizedFuture.SchemaVersion);
        Assert.True(normalizedFuture.IsFutureSchemaVersion);
        Assert.False(normalizedFuture.HasCompatibleSchemaVersion());
    }

    [Fact]
    public void AppSettings_LegacyPascalCaseJsonWithExportOptions_RoundTripsWithExactPropertyNames()
    {
        const string legacyJson = """
            {
              "LoadFolderPath": "sample-load",
              "ExportFolderPath": "sample-export",
              "DisplayInfo": false,
              "EnablePreview": true,
              "SelectedTheme": "Dark",
              "PreferredCulture": "en-US",
              "ExportOptions": {
                "AssetGrouping": 1,
                "ConvertTexture": true,
                "ConvertTextureFormat": 4,
                "WebpQuality": 82,
                "WebpLossless": true,
                "ConvertAudio": false,
                "ExportAnimationsSplit": true,
                "CombineMeshes": true,
                "BoneSize": 12.5,
                "ScaleFactor": 2.0,
                "ModelFormat": 2,
                "FbxVersion": 5,
                "FbxFormat": 1,
                "ExportUnityMeta": false,
                "ExportUnityAnimClips": true
              }
            }
            """;

        AppSettings? parsed = JsonSerializer.Deserialize<AppSettings>(legacyJson);
        Assert.NotNull(parsed);
        Assert.Equal("sample-load", parsed.LoadFolderPath);
        Assert.Equal("sample-export", parsed.ExportFolderPath);
        Assert.False(parsed.DisplayInfo);
        Assert.True(parsed.CombineMeshes);
        Assert.Equal(AssetGroupOption.Container, parsed.ExportOptions.AssetGrouping);
        Assert.Equal(ImageFormat.Webp, parsed.ExportOptions.ConvertTextureFormat);
        Assert.Equal(82, parsed.ExportOptions.WebpQuality);
        Assert.True(parsed.ExportOptions.WebpLossless);
        Assert.True(parsed.ExportOptions.ExportAnimationsSplit);
        Assert.Equal(12.5m, parsed.ExportOptions.BoneSize);
        Assert.Equal(2.0m, parsed.ExportOptions.ScaleFactor);
        Assert.Equal(ModelExportFormat.Gltf, parsed.ExportOptions.ModelFormat);

        string roundTrippedJson = JsonSerializer.Serialize(parsed);
        using (JsonDocument doc = JsonDocument.Parse(roundTrippedJson))
        {
            JsonElement root = doc.RootElement;
            Assert.True(root.TryGetProperty("LoadFolderPath", out _));
            Assert.True(root.TryGetProperty("ExportFolderPath", out _));
            Assert.True(root.TryGetProperty("DisplayInfo", out _));
            Assert.True(root.TryGetProperty("ExportOptions", out JsonElement exportOptions));
            Assert.False(root.TryGetProperty("loadFolderPath", out _));
            Assert.False(root.TryGetProperty("CombineMeshes", out _));

            Assert.True(exportOptions.TryGetProperty("AssetGrouping", out _));
            Assert.True(exportOptions.TryGetProperty("ConvertTextureFormat", out _));
            Assert.True(exportOptions.TryGetProperty("WebpQuality", out _));
            Assert.True(exportOptions.TryGetProperty("WebpLossless", out _));
            Assert.True(exportOptions.TryGetProperty("ExportAnimationsSplit", out _));
            Assert.True(exportOptions.TryGetProperty("CombineMeshes", out _));
            Assert.True(exportOptions.TryGetProperty("BoneSize", out _));
            Assert.True(exportOptions.TryGetProperty("ScaleFactor", out _));
            Assert.True(exportOptions.TryGetProperty("ModelFormat", out _));
            Assert.True(exportOptions.TryGetProperty("ExportUnityMeta", out _));
            Assert.True(exportOptions.TryGetProperty("ExportUnityAnimClips", out _));
            Assert.False(exportOptions.TryGetProperty("exportOptions", out _));
            Assert.False(exportOptions.TryGetProperty("SplitAnimations", out _));
        }

        AppSettings? reparsed = JsonSerializer.Deserialize<AppSettings>(roundTrippedJson);
        Assert.NotNull(reparsed);
        Assert.Equal(parsed.LoadFolderPath, reparsed.LoadFolderPath);
        Assert.Equal(parsed.ExportOptions.ConvertTextureFormat, reparsed.ExportOptions.ConvertTextureFormat);
        Assert.Equal(parsed.ExportOptions.WebpQuality, reparsed.ExportOptions.WebpQuality);
        Assert.Equal(parsed.ExportOptions.ModelFormat, reparsed.ExportOptions.ModelFormat);
        Assert.Equal(parsed.ExportOptions.CombineMeshes, reparsed.ExportOptions.CombineMeshes);

        Assert.Null(JsonSerializer.Deserialize<AppSettings>("null"));

        WithTempDirectory(root =>
        {
            string settingsPath = Path.Combine(root, "avalonia-settings.json");
            const string corruptJson = "{ corrupt-settings";
            File.WriteAllText(settingsPath, corruptJson, Utf8NoBom);

            string? firstBackup = WorkspaceProductivityStore.TryPreserveBackupFile(settingsPath, "corrupt");
            string? secondBackup = WorkspaceProductivityStore.TryPreserveBackupFile(settingsPath, "corrupt");

            Assert.Equal($"{settingsPath}.corrupt.bak", firstBackup);
            Assert.Equal(firstBackup, secondBackup);
            Assert.Equal(corruptJson, File.ReadAllText(firstBackup!, Utf8NoBom));
            Assert.Single(Directory.GetFiles(root, "avalonia-settings.json.corrupt*.bak"));
        });
    }

    [Fact]
    public void ModHistoryStore_LoadsLegacyUnversionedZeroAndV1Ledgers()
    {
        WithTempDirectory(root =>
        {
            string[] fixtures =
            {
                """
                {
                  "assetEdits": [
                    {
                      "id": "edit-omitted",
                      "timestampUtc": "2026-01-02T03:04:05Z",
                      "assetType": "TextAsset",
                      "assetName": "config",
                      "pathId": 10,
                      "summary": "Updated value"
                    }
                  ]
                }
                """,
                """
                {
                  "schemaVersion": 0,
                  "assetEdits": [
                    {
                      "id": "edit-zero",
                      "timestampUtc": "2026-01-02T03:04:05Z",
                      "assetType": "Texture2D",
                      "assetName": "banner",
                      "pathId": 20,
                      "summary": "Replaced pixels"
                    }
                  ]
                }
                """,
                """
                {
                  "schemaVersion": 1,
                  "assetEdits": [
                    {
                      "id": "edit-v1",
                      "timestampUtc": "2026-01-02T03:04:05Z",
                      "assetType": "Mesh",
                      "assetName": "crate",
                      "pathId": 30,
                      "summary": "Reimported mesh"
                    }
                  ]
                }
                """
            };

            string[] expectedIds = { "edit-omitted", "edit-zero", "edit-v1" };
            for (int i = 0; i < fixtures.Length; i++)
            {
                string path = Path.Combine(root, $"history-{i}.json");
                File.WriteAllText(path, fixtures[i], Utf8NoBom);

                var store = new ModHistoryStore(path);
                ModHistoryDocument doc = store.LoadSnapshot();
                Assert.Equal(ModHistoryDocument.CurrentSchemaVersion, doc.SchemaVersion);
                ModAssetEditHistoryEntry edit = Assert.Single(doc.AssetEdits);
                Assert.Equal(expectedIds[i], edit.Id);
            }

            Assert.Empty(Directory.GetFiles(root, "*.bak"));
        });
    }

    [Fact]
    public void ModHistoryStore_EmptyAndUtf8BomFiles_ReturnEmptyLedgerWithoutBackups()
    {
        WithTempDirectory(root =>
        {
            string emptyPath = Path.Combine(root, "empty.json");
            File.WriteAllBytes(emptyPath, Array.Empty<byte>());

            string bomOnlyPath = Path.Combine(root, "bom-only.json");
            File.WriteAllBytes(bomOnlyPath, new byte[] { 0xEF, 0xBB, 0xBF });

            string bomWhitespacePath = Path.Combine(root, "bom-whitespace.json");
            File.WriteAllText(bomWhitespacePath, "  \r\n\t ", Utf8WithBom);

            foreach (string path in new[] { emptyPath, bomOnlyPath, bomWhitespacePath })
            {
                var store = new ModHistoryStore(path);
                ModHistoryDocument doc = store.LoadSnapshot();
                Assert.Equal(ModHistoryDocument.CurrentSchemaVersion, doc.SchemaVersion);
                Assert.Empty(doc.AssetEdits);
                Assert.Empty(doc.ModInstalls);
            }

            Assert.Empty(Directory.GetFiles(root, "*.bak"));
        });
    }

    [Fact]
    public void ModHistoryStore_FutureAndCorruptFiles_PreserveSingleBackupWithoutDuplicates()
    {
        WithTempDirectory(root =>
        {
            string futurePath = Path.Combine(root, "future-history.json");
            const string futureJson = """{"schemaVersion": 99, "assetEdits": []}""";
            File.WriteAllText(futurePath, futureJson, Utf8NoBom);

            var futureStore = new ModHistoryStore(futurePath);
            Assert.Empty(futureStore.LoadSnapshot().AssetEdits);
            Assert.Empty(futureStore.LoadSnapshot().AssetEdits);

            string futureBackup = $"{futurePath}.future-v99.bak";
            Assert.True(File.Exists(futureBackup));
            Assert.Equal(futureJson, File.ReadAllText(futureBackup, Utf8NoBom));
            Assert.Single(Directory.GetFiles(root, "future-history.json.future-v99*.bak"));

            string corruptPath = Path.Combine(root, "corrupt-history.json");
            const string corruptA = "{ invalid ledger A";
            File.WriteAllText(corruptPath, corruptA, Utf8NoBom);

            var corruptStore = new ModHistoryStore(corruptPath);
            Assert.Empty(corruptStore.LoadSnapshot().AssetEdits);
            Assert.Empty(corruptStore.LoadSnapshot().AssetEdits);

            string primaryBackup = $"{corruptPath}.corrupt.bak";
            Assert.True(File.Exists(primaryBackup));
            Assert.Equal(corruptA, File.ReadAllText(primaryBackup, Utf8NoBom));
            Assert.Single(Directory.GetFiles(root, "corrupt-history.json.corrupt*.bak"));

            const string corruptB = "{ invalid ledger B";
            File.WriteAllText(corruptPath, corruptB, Utf8NoBom);
            Assert.Empty(corruptStore.LoadSnapshot().AssetEdits);
            Assert.Empty(corruptStore.LoadSnapshot().AssetEdits);

            string[] allCorruptBackups = Directory.GetFiles(root, "corrupt-history.json.corrupt*.bak");
            Assert.Equal(2, allCorruptBackups.Length);
            Assert.Contains(allCorruptBackups, p => File.ReadAllText(p, Utf8NoBom) == corruptB);
        });
    }

    [Fact]
    public void PluginHostConfiguration_LoadsLegacyUnversionedConfig_AndIgnoresEmptyFileWithoutBackup()
    {
        WithTempDirectory(root =>
        {
            string legacyPath = Path.Combine(root, "plugins-config-legacy.json");
            const string legacyJson = """
                {
                  "additionalPluginDirectories": ["custom-plugins"],
                  "disabledPluginIds": ["ext.alpha"],
                  "trustedInProcessConsents": {
                    "ext.beta": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
                  },
                  "capabilityPins": {
                    "Analyzer:generic-asset": "ext.gamma"
                  }
                }
                """;
            File.WriteAllText(legacyPath, legacyJson, Utf8NoBom);

            using (var manager = CreateIsolatedPluginManager(legacyPath))
            {
                PluginHostConfiguration config = manager.GetConfigurationSnapshot();
                Assert.Equal(PluginHostConfiguration.CurrentSchemaVersion, config.SchemaVersion);
                Assert.Contains("custom-plugins", config.AdditionalPluginDirectories);
                Assert.Contains("ext.alpha", config.DisabledPluginIds);
                Assert.Equal(
                    "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                    config.TrustedInProcessConsents["ext.beta"]);
                Assert.Equal("ext.gamma", config.CapabilityPins["Analyzer:generic-asset"]);
                Assert.Empty(manager.Diagnostics.Snapshot());
            }

            string emptyPath = Path.Combine(root, "plugins-config-empty.json");
            File.WriteAllText(emptyPath, "   \r\n  ", Utf8NoBom);

            using (var manager = CreateIsolatedPluginManager(emptyPath))
            {
                PluginHostConfiguration config = manager.GetConfigurationSnapshot();
                Assert.Equal(PluginHostConfiguration.CurrentSchemaVersion, config.SchemaVersion);
                Assert.Empty(config.DisabledPluginIds);
                Assert.Empty(config.TrustedInProcessConsents);
                Assert.Empty(config.CapabilityPins);
                Assert.Empty(manager.Diagnostics.Snapshot());
            }

            Assert.Empty(Directory.GetFiles(root, "*.bak"));
        });
    }

    [Fact]
    public void PluginHostConfiguration_FutureCorruptAndNullFiles_EmitDiagnosticsAndPreserveBackup()
    {
        WithTempDirectory(root =>
        {
            string futurePath = Path.Combine(root, "plugins-config-future.json");
            const string futureJson = """{"schemaVersion": 99, "disabledPluginIds": ["ext.future"]}""";
            File.WriteAllText(futurePath, futureJson, Utf8NoBom);

            using (var manager = CreateIsolatedPluginManager(futurePath))
            {
                PluginHostConfiguration config = manager.GetConfigurationSnapshot();
                Assert.Equal(PluginHostConfiguration.CurrentSchemaVersion, config.SchemaVersion);
                Assert.Empty(config.DisabledPluginIds);
                Assert.Contains(manager.Diagnostics.Snapshot(), d => d.Code == "EXT_CONFIG_FUTURE_VERSION");
            }
            Assert.True(File.Exists($"{futurePath}.bak"));
            Assert.Equal(futureJson, File.ReadAllText($"{futurePath}.bak", Utf8NoBom));

            string corruptPath = Path.Combine(root, "plugins-config-corrupt.json");
            const string corruptJson = "{ broken-plugins-config";
            File.WriteAllText(corruptPath, corruptJson, Utf8NoBom);

            using (var manager = CreateIsolatedPluginManager(corruptPath))
            {
                Assert.Empty(manager.GetConfigurationSnapshot().DisabledPluginIds);
                Assert.Contains(manager.Diagnostics.Snapshot(), d => d.Code == "EXT_CONFIG_LOAD_FAILED");
            }
            Assert.True(File.Exists($"{corruptPath}.bak"));
            Assert.Equal(corruptJson, File.ReadAllText($"{corruptPath}.bak", Utf8NoBom));

            string nullPath = Path.Combine(root, "plugins-config-null.json");
            File.WriteAllText(nullPath, "null", Utf8NoBom);

            using (var manager = CreateIsolatedPluginManager(nullPath))
            {
                Assert.Empty(manager.GetConfigurationSnapshot().DisabledPluginIds);
                Assert.Contains(manager.Diagnostics.Snapshot(), d => d.Code == "EXT_CONFIG_LOAD_FAILED");
            }
            Assert.True(File.Exists($"{nullPath}.bak"));
            Assert.Equal("null", File.ReadAllText($"{nullPath}.bak", Utf8NoBom));
        });
    }

    [Fact]
    public void StagedUpdateManifest_LoadsLegacyZeroOmittedAndV1_WithValidZipPayload()
    {
        WithTempDirectory(root =>
        {
            string[] schemaFragments = { string.Empty, "\"schemaVersion\": 0,", "\"schemaVersion\": 1," };
            for (int i = 0; i < schemaFragments.Length; i++)
            {
                string caseDir = Path.Combine(root, $"case-{i}");
                AppUpdateEnvironment env = CreateStagedUpdateFixture(caseDir, out string payloadDir, out string sha256Hex);
                string manifestJson = $$"""
                    {
                      {{schemaFragments[i]}}
                      "targetVersion": "1.2.0",
                      "previousVersion": "1.0.0",
                      "installKind": {{(int)AppUpdateInstallKind.WindowsPortableZip}},
                      "assetName": "AssetStudio-win-x64-1.2.0.zip",
                      "expectedSha256": "{{sha256Hex}}",
                      "stagedPayloadPath": {{JsonSerializer.Serialize(payloadDir)}},
                      "targetInstallPath": {{JsonSerializer.Serialize(env.InstallDirectory)}},
                      "executableRelativePath": "AssetStudio.Avalonia.exe",
                      "releaseUrl": "https://example.invalid/release/1.2.0",
                      "releaseTitle": "Release 1.2.0",
                      "releaseNotes": "Synthetic test release"
                    }
                    """;
                File.WriteAllText(env.PendingManifestPath, manifestJson, Utf8NoBom);

                StagedUpdateManifest? loaded = AppUpdatePackageManager.TryLoadValidStagedManifest(env);
                Assert.NotNull(loaded);
                Assert.Equal(1, loaded.SchemaVersion);
                Assert.Equal("1.2.0", loaded.TargetVersion);
                Assert.Equal(sha256Hex, loaded.ExpectedSha256);
                Assert.Equal(AppUpdateInstallKind.WindowsPortableZip, loaded.InstallKind);
            }
        });
    }

    [Fact]
    public void StagedUpdateManifest_RejectsFutureSchemaVersion_WithoutDeletingManifest()
    {
        WithTempDirectory(root =>
        {
            AppUpdateEnvironment env = CreateStagedUpdateFixture(root, out string payloadDir, out string sha256Hex);
            string futureManifestJson = $$"""
                {
                  "schemaVersion": 99,
                  "targetVersion": "1.2.0",
                  "previousVersion": "1.0.0",
                  "installKind": {{(int)AppUpdateInstallKind.WindowsPortableZip}},
                  "assetName": "AssetStudio-win-x64-1.2.0.zip",
                  "expectedSha256": "{{sha256Hex}}",
                  "stagedPayloadPath": {{JsonSerializer.Serialize(payloadDir)}},
                  "targetInstallPath": {{JsonSerializer.Serialize(env.InstallDirectory)}},
                  "executableRelativePath": "AssetStudio.Avalonia.exe"
                }
                """;
            File.WriteAllText(env.PendingManifestPath, futureManifestJson, Utf8NoBom);

            StagedUpdateManifest? loaded = AppUpdatePackageManager.TryLoadValidStagedManifest(env);
            Assert.Null(loaded);
            Assert.True(File.Exists(env.PendingManifestPath));
            Assert.Equal(futureManifestJson, File.ReadAllText(env.PendingManifestPath, Utf8NoBom));
        });
    }

    [Fact]
    public void ExternalMiddlewareKeyProfileSet_AcceptsOmittedAndV1_AndRejectsInvalidSchemaVersions()
    {
        const string omittedSchemaJson = """
            {
              "criwareHcaKeys": [
                {
                  "name": "legacy-sample",
                  "pattern": "*.hca",
                  "keyCode": "0x0011223344556677"
                }
              ]
            }
            """;
        Assert.True(ExternalMiddlewareKeyProfileSet.TryLoadFromJson(omittedSchemaJson, out ExternalMiddlewareKeyProfileSet? legacySet, out string? legacyError));
        Assert.Null(legacyError);
        Assert.NotNull(legacySet);
        Assert.Single(legacySet.CriwareHcaKeys);
        Assert.Equal(0x0011223344556677UL, legacySet.CriwareHcaKeys[0].KeyCode);

        const string v1SchemaJson = """
            {
              "schemaVersion": 1,
              "criwareHcaKeys": [
                {
                  "name": "v1-sample",
                  "pattern": "*.awb",
                  "keyCode": "0x0102030405060708"
                }
              ]
            }
            """;
        Assert.True(ExternalMiddlewareKeyProfileSet.TryLoadFromJson(v1SchemaJson, out ExternalMiddlewareKeyProfileSet? v1Set, out string? v1Error));
        Assert.Null(v1Error);
        Assert.NotNull(v1Set);
        Assert.Single(v1Set.CriwareHcaKeys);
        Assert.Equal("v1-sample", v1Set.CriwareHcaKeys[0].Name);

        string[] invalidDocuments =
        {
            """{"schemaVersion": 0, "criwareHcaKeys": []}""",
            """{"schemaVersion": 2, "criwareHcaKeys": []}""",
            """{"schemaVersion": "1", "criwareHcaKeys": []}"""
        };
        foreach (string invalidJson in invalidDocuments)
        {
            Assert.False(ExternalMiddlewareKeyProfileSet.TryLoadFromJson(invalidJson, out ExternalMiddlewareKeyProfileSet? rejectedSet, out string? error));
            Assert.Null(rejectedSet);
            Assert.False(string.IsNullOrWhiteSpace(error));
        }
    }

    [Fact]
    public void PersistedFormatAndCacheVersionConstants_RemainUnchanged()
    {
        FieldInfo? workspaceSchemaField = typeof(WorkspaceProductivityStore).GetField(
            "CurrentSchemaVersion",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(workspaceSchemaField);
        object? workspaceSchemaValue = workspaceSchemaField.GetRawConstantValue();
        Assert.Equal(4, workspaceSchemaValue);

        Assert.Equal(16, SQLiteProjectIndexCache.SemanticSchemaVersion);
        Assert.Equal(2u, MmapProjectIndexSidecar.CurrentFormatVersion);
        Assert.Equal(3, ProjectManagerStore.CurrentSchemaVersion);
        Assert.Equal(2, ExportPreset.CurrentSchemaVersion);
        Assert.Equal(2, ModPatchPackage.CurrentSchemaVersion);
        Assert.True(typeof(ModPatchManifest).IsSealed);
        Assert.Equal(3, PortableBuildSnapshot.CurrentSchemaVersion);
        Assert.Equal(1, ModHistoryDocument.CurrentSchemaVersion);
        Assert.Equal(1, PluginHostConfiguration.CurrentSchemaVersion);
        Assert.Equal(1, MultiSessionRecoverySnapshot.CurrentSchemaVersion);
        Assert.Equal(1, ExtensionWorkerProtocol.CurrentProtocolVersion);
        Assert.Equal(1, ExtensionManifest.CurrentSchemaVersion);
    }

    [Fact]
    public void ExtensionWorkerProtocol_RequestResponseErrorAndResultEnvelopes_RoundTripWithExactCamelCaseKeys()
    {
        JsonSerializerOptions options = ExtensionWorkerProtocol.SerializerOptions;
        using JsonDocument idDoc = JsonDocument.Parse("\"call-42\"");
        JsonElement id = idDoc.RootElement.Clone();

        var request = new ExtensionWorkerRequestEnvelope
        {
            Id = id,
            Method = "analyzer.analyze",
            Params = new ExtensionWorkerRequestParams
            {
                ExtensionId = "ext.sample",
                EntryAssembly = "Sample.dll",
                EntryType = "Sample.Extension",
                PackageRootDirectory = "pkg",
                RequireIntegrityCheck = true,
                TimeoutMs = 5000,
                PayloadJson = "{}"
            }
        };
        string requestJson = JsonSerializer.Serialize(request, options);
        using (JsonDocument reqDoc = JsonDocument.Parse(requestJson))
        {
            JsonElement root = reqDoc.RootElement;
            AssertExactPropertyNames(root, "jsonrpc", "protocolVersion", "id", "method", "params");
            Assert.Equal("2.0", root.GetProperty("jsonrpc").GetString());
            Assert.Equal(1, root.GetProperty("protocolVersion").GetInt32());
            Assert.Equal("call-42", root.GetProperty("id").GetString());
            Assert.Equal("analyzer.analyze", root.GetProperty("method").GetString());
            JsonElement p = root.GetProperty("params");
            Assert.True(p.TryGetProperty("extensionId", out _));
            Assert.True(p.TryGetProperty("entryAssembly", out _));
            Assert.True(p.TryGetProperty("entryType", out _));
            Assert.True(p.TryGetProperty("packageRootDirectory", out _));
            Assert.True(p.TryGetProperty("requireIntegrityCheck", out _));
            Assert.True(p.TryGetProperty("timeoutMs", out _));
            Assert.True(p.TryGetProperty("payloadJson", out _));
            Assert.False(p.TryGetProperty("manifestJson", out _));
        }

        var reqBack = JsonSerializer.Deserialize<ExtensionWorkerRequestEnvelope>(requestJson, options);
        Assert.NotNull(reqBack);
        Assert.Equal("2.0", reqBack.JsonRpc);
        Assert.Equal(1, reqBack.ProtocolVersion);
        Assert.NotNull(reqBack.Params);
        Assert.Equal("ext.sample", reqBack.Params.ExtensionId);

        var diag = new ExtensionDiagnostic("DIAG_CODE", ExtensionDiagnosticSeverity.Warning, "Heads up", "ext.sample", "detail");
        ExtensionWorkerDiagnosticWire diagWire = ExtensionWorkerDiagnosticWire.FromDiagnostic(diag);
        string diagJson = JsonSerializer.Serialize(diagWire, options);
        using (JsonDocument diagDoc = JsonDocument.Parse(diagJson))
        {
            AssertExactPropertyNames(diagDoc.RootElement, "code", "severity", "message", "sourceExtensionId", "detail");
            Assert.Equal("Warning", diagDoc.RootElement.GetProperty("severity").GetString());
        }
        ExtensionWorkerDiagnosticWire? diagBack = JsonSerializer.Deserialize<ExtensionWorkerDiagnosticWire>(diagJson, options);
        Assert.NotNull(diagBack);
        Assert.Equal(diag, diagBack.ToDiagnostic());
        Assert.Equal("EXT_OOP_DIAG", new ExtensionWorkerDiagnosticWire(null, ExtensionDiagnosticSeverity.Info, null).ToDiagnostic().Code);

        var assetDescriptor = new ExtensionAssetDescriptor(
            "asset-7",
            "item.bin",
            "Binary",
            "custom-bin",
            128,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["unityVersion"] = "6000.0.0f1" });
        ExtensionWorkerAssetWire assetWire = ExtensionWorkerAssetWire.FromDescriptor(assetDescriptor);
        string assetJson = JsonSerializer.Serialize(assetWire, options);
        using (JsonDocument assetDoc = JsonDocument.Parse(assetJson))
        {
            AssertExactPropertyNames(assetDoc.RootElement, "assetId", "name", "assetKind", "formatId", "byteLength", "metadata");
        }
        ExtensionWorkerAssetWire? assetBack = JsonSerializer.Deserialize<ExtensionWorkerAssetWire>(assetJson, options);
        Assert.NotNull(assetBack);
        Assert.Equal("asset-7", assetBack.ToDescriptor().AssetId);
        Assert.Equal("6000.0.0f1", assetBack.ToDescriptor().Metadata!["unityVersion"]);

        var barePing = new ExtensionWorkerBareHealthPingData(123, "1.0.0", "ext.sample");
        var barePingResponse = new ExtensionWorkerResponseEnvelope<ExtensionWorkerResultEnvelope<ExtensionWorkerBareHealthPingData>>
        {
            Id = id,
            Result = new ExtensionWorkerResultEnvelope<ExtensionWorkerBareHealthPingData>
            {
                Status = ExtensionOperationStatus.Succeeded,
                Data = barePing,
                Diagnostics = Array.Empty<ExtensionWorkerDiagnosticWire>(),
                Warnings = Array.Empty<string>()
            }
        };
        string barePingJson = JsonSerializer.Serialize(barePingResponse, options);
        using (JsonDocument bareDoc = JsonDocument.Parse(barePingJson))
        {
            AssertExactPropertyNames(bareDoc.RootElement, "jsonrpc", "protocolVersion", "id", "result");
            JsonElement res = bareDoc.RootElement.GetProperty("result");
            AssertExactPropertyNames(res, "status", "data", "outputPayloadLength", "diagnostics", "warnings");
            Assert.Equal("Succeeded", res.GetProperty("status").GetString());
            AssertExactPropertyNames(res.GetProperty("data"), "pid", "apiVersion", "extensionId");
        }

        var untypedResp = JsonSerializer.Deserialize<ExtensionWorkerResponseEnvelope>(barePingJson, options);
        Assert.NotNull(untypedResp);
        Assert.NotNull(untypedResp.Result);
        var untypedResult = JsonSerializer.Deserialize<ExtensionWorkerResultEnvelope>(untypedResp.Result.Value.GetRawText(), options);
        Assert.NotNull(untypedResult);
        Assert.Equal(ExtensionOperationStatus.Succeeded, untypedResult.Status);
        Assert.NotNull(untypedResult.Data);
        Assert.Equal(123, untypedResult.Data.Value.GetProperty("pid").GetInt32());

        var fullPing = new ExtensionWorkerHealthPingData(
            456,
            "ext.sample",
            "Sample Extension",
            "1.0.0",
            "1.0.0",
            new[]
            {
                new ExtensionCapabilityDescriptor(
                    ExtensionCapabilityKind.Analyzer,
                    new[] { "generic-asset" },
                    new[] { ".bin" },
                    10,
                    ExtensionApiVersion.CurrentApiVersion,
                    IsReadOnly: true,
                    Description: "Inspect")
            });
        string fullPingJson = JsonSerializer.Serialize(fullPing, options);
        using (JsonDocument fullPingDoc = JsonDocument.Parse(fullPingJson))
        {
            AssertExactPropertyNames(
                fullPingDoc.RootElement,
                "pid",
                "extensionId",
                "name",
                "version",
                "targetApiVersion",
                "capabilities");
        }
        ExtensionWorkerHealthPingData? fullPingBack = JsonSerializer.Deserialize<ExtensionWorkerHealthPingData>(fullPingJson, options);
        Assert.NotNull(fullPingBack);
        Assert.Equal("Sample Extension", fullPingBack.Name);
        Assert.Single(fullPingBack.Capabilities);

        var errorResponse = new ExtensionWorkerResponseEnvelope
        {
            ProtocolVersion = ExtensionWorkerProtocol.CurrentProtocolVersion,
            Id = id,
            Error = new ExtensionWorkerErrorObject(
                -32600,
                "Unsupported protocol",
                new ExtensionWorkerErrorData(
                    "EXT_OOP_UNSUPPORTED_PROTOCOL_VERSION",
                    "Failed",
                    "Version 99",
                    new[] { diagWire }))
        };
        string errorJson = JsonSerializer.Serialize(errorResponse, options);
        using (JsonDocument errDoc = JsonDocument.Parse(errorJson))
        {
            AssertExactPropertyNames(errDoc.RootElement, "jsonrpc", "protocolVersion", "id", "error");
            JsonElement err = errDoc.RootElement.GetProperty("error");
            AssertExactPropertyNames(err, "code", "message", "data");
            AssertExactPropertyNames(err.GetProperty("data"), "diagnosticCode", "status", "detail", "diagnostics");
        }
        ExtensionWorkerResponseEnvelope? errBack = JsonSerializer.Deserialize<ExtensionWorkerResponseEnvelope>(errorJson, options);
        Assert.NotNull(errBack);
        Assert.NotNull(errBack.Error);
        Assert.Equal(-32600, errBack.Error.Code);
        Assert.Equal("Unsupported protocol", errBack.Error.Message);
        Assert.NotNull(errBack.Error.Data);
        Assert.Equal("EXT_OOP_UNSUPPORTED_PROTOCOL_VERSION", errBack.Error.Data.DiagnosticCode);
    }

    [Fact]
    public void ExtensionWorkerProtocol_AllNineCapabilityPayloads_RoundTripWithExactCamelCaseKeys()
    {
        JsonSerializerOptions options = ExtensionWorkerProtocol.SerializerOptions;
        var asset = new ExtensionWorkerAssetWire("id-1", "sample.dat", "Binary", "custom-fmt", 16, new Dictionary<string, string> { ["k"] = "v" });

        AssertRoundTripWithKeys(
            new ExtensionWorkerContainerReadRequest("pack.bin"),
            options,
            "sourceName");
        AssertRoundTripWithKeys(
            new ExtensionWorkerContainerContentsWire(
                "custom-arc",
                new[] { new ExtensionWorkerContainerEntryWire("dir/item.bin", 64, 128, "bin") }),
            options,
            "containerFormatId",
            "entries");

        AssertRoundTripWithKeys(
            new ExtensionWorkerCodecInvokeRequest("rle", 61, 64, new Dictionary<string, string> { ["mode"] = "fast" }),
            options,
            "codecId",
            "numericCodecId",
            "expectedOutputLength",
            "parameters");
        AssertRoundTripWithKeys(
            new ExtensionWorkerCodecResultWire("rle", new Dictionary<string, string> { ["ratio"] = "2.0" }, 4, "AQIDBA=="),
            options,
            "codecId",
            "metadata",
            "outputLength",
            "outputBase64");

        AssertRoundTripWithKeys(
            new ExtensionWorkerAssetRequest(asset),
            options,
            "asset");
        AssertRoundTripWithKeys(
            new ExtensionWorkerVariantResultWire("normalized-v1", 3, "AQID"),
            options,
            "normalizedFormatId",
            "outputLength",
            "outputBase64");

        AssertRoundTripWithKeys(
            new ExtensionWorkerDecodedAssetWire("decoded-v1", new Dictionary<string, string> { ["channels"] = "4" }, 2, "AQI="),
            options,
            "decodedFormatId",
            "attributes",
            "outputLength",
            "outputBase64");

        AssertRoundTripWithKeys(
            new ExtensionWorkerExportInvokeRequest(asset, "json", "sample.json", true, "out/sample.json"),
            options,
            "asset",
            "targetFormatId",
            "suggestedFileName",
            "writeToScopedOutput",
            "outputRelativePath");
        AssertRoundTripWithKeys(
            new ExtensionWorkerExportResultWire("out/sample.json", "application/json", "scoped/out/sample.json", 2, "e30="),
            options,
            "relativeFileName",
            "mimeType",
            "writtenPath",
            "outputLength",
            "outputBase64");

        AssertRoundTripWithKeys(
            new ExtensionWorkerPreviewResultWire("image/png", 64, 32, 1, "AA=="),
            options,
            "mediaType",
            "width",
            "height",
            "outputLength",
            "outputBase64");

        var materialRequest = new ExtensionWorkerMaterialInvokeRequest(
            "SampleMat",
            "Standard",
            new Dictionary<string, float> { ["_Metallic"] = 0.75f },
            new Dictionary<string, string> { ["_BaseMap"] = "albedo.png" });
        string materialReqJson = AssertRoundTripWithKeys(
            materialRequest,
            options,
            "materialName",
            "shaderName",
            "floatProperties",
            "textureSlots");
        using (JsonDocument doc = JsonDocument.Parse(materialReqJson))
        {
            Assert.True(doc.RootElement.GetProperty("floatProperties").TryGetProperty("_Metallic", out _));
            Assert.True(doc.RootElement.GetProperty("textureSlots").TryGetProperty("_BaseMap", out _));
        }
        AssertRoundTripWithKeys(
            new ExtensionWorkerMaterialResultWire(
                "StandardPBR",
                new Dictionary<string, float> { ["metallic"] = 0.75f },
                new Dictionary<string, string> { ["albedo"] = "albedo.png" }),
            options,
            "shadingModel",
            "resolvedScalars",
            "resolvedTextureBindings");

        AssertRoundTripWithKeys(
            new ExtensionWorkerEditInvokeRequest(asset, "replace-text", new Dictionary<string, string> { ["value"] = "ok" }),
            options,
            "asset",
            "operationKind",
            "arguments");
        AssertRoundTripWithKeys(
            new ExtensionWorkerEditResultWire("Replaced 1 field", 4, "AAAA"),
            options,
            "summary",
            "outputLength",
            "outputBase64");

        AssertRoundTripWithKeys(
            new ExtensionWorkerAnalysisReportWire(
                "id-1",
                "One finding",
                new[]
                {
                    new ExtensionWorkerAnalysisFindingWire(
                        "RULE_01",
                        ExtensionDiagnosticSeverity.Info,
                        "Looks valid",
                        new Dictionary<string, string> { ["kind"] = "binary" })
                }),
            options,
            "assetId",
            "summary",
            "findings");
    }

    [Fact]
    public void ExtensionWorkerProtocol_TryValidateProtocolVersion_EnforcesBackwardAndFutureBounds()
    {
        Assert.True(ExtensionWorkerProtocol.TryValidateProtocolVersion(null, out string? nullError));
        Assert.Null(nullError);

        Assert.True(ExtensionWorkerProtocol.TryValidateProtocolVersion(1, out string? v1Error));
        Assert.Null(v1Error);

        foreach (int invalidVersion in new[] { 0, -1, 2 })
        {
            Assert.False(ExtensionWorkerProtocol.TryValidateProtocolVersion(invalidVersion, out string? error));
            Assert.False(string.IsNullOrWhiteSpace(error));
        }
    }

    [Fact]
    public void ExtensionWorkerProtocol_UnknownJsonProperties_AreIgnoredForForwardCompatibility()
    {
        JsonSerializerOptions options = ExtensionWorkerProtocol.SerializerOptions;

        const string requestJson = """
            {
              "jsonrpc": "2.0",
              "protocolVersion": 1,
              "id": 7,
              "method": "health.ping",
              "futureEnvelopeField": { "nested": true },
              "params": {
                "extensionId": "ext.fwd",
                "entryAssembly": "Fwd.dll",
                "entryType": "Fwd.Ext",
                "timeoutMs": 1000,
                "payloadJson": "{}",
                "futureParamField": "ignored"
              }
            }
            """;
        ExtensionWorkerRequestEnvelope? req = JsonSerializer.Deserialize<ExtensionWorkerRequestEnvelope>(requestJson, options);
        Assert.NotNull(req);
        Assert.Equal("health.ping", req.Method);
        Assert.NotNull(req.Params);
        Assert.Equal("ext.fwd", req.Params.ExtensionId);

        const string responseJson = """
            {
              "jsonrpc": "2.0",
              "id": 7,
              "futureResponseField": 123,
              "result": {
                "status": "Succeeded",
                "outputPayloadLength": 0,
                "futureResultField": ["a", "b"],
                "data": {
                  "assetId": "a1",
                  "summary": "ok",
                  "findings": [],
                  "futureDataField": true
                }
              }
            }
            """;
        var resp = JsonSerializer.Deserialize<ExtensionWorkerResponseEnvelope<ExtensionWorkerResultEnvelope<ExtensionWorkerAnalysisReportWire>>>(
            responseJson,
            options);
        Assert.NotNull(resp);
        Assert.Equal(ExtensionWorkerProtocol.CurrentProtocolVersion, resp.ProtocolVersion);
        Assert.True(ExtensionWorkerProtocol.TryValidateProtocolVersion(resp.ProtocolVersion, out _));
        Assert.NotNull(resp.Result);
        Assert.Equal(ExtensionOperationStatus.Succeeded, resp.Result.Status);
        Assert.NotNull(resp.Result.Data);
        Assert.Equal("a1", resp.Result.Data.AssetId);
        Assert.Equal("ok", resp.Result.Data.Summary);

        ExtensionWorkerResponseEnvelope? untypedResp = JsonSerializer.Deserialize<ExtensionWorkerResponseEnvelope>(
            responseJson,
            options);
        Assert.NotNull(untypedResp);
        Assert.Null(untypedResp.ProtocolVersion);
        Assert.True(ExtensionWorkerProtocol.TryValidateProtocolVersion(untypedResp.ProtocolVersion, out _));
    }

    [Fact]
    public void CliPluginCommands_SummaryAndDetailedDtos_EmitExactCamelCaseKeysIncludingExplicitNulls()
    {
        MethodInfo? toSummary = typeof(CliPluginCommands).GetMethod("ToSummaryDto", BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo? toDetailed = typeof(CliPluginCommands).GetMethod("ToDetailedDto", BindingFlags.NonPublic | BindingFlags.Static);
        FieldInfo? jsonOptionsField = typeof(CliPluginCommands).GetField("PluginJsonOptions", BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(toSummary);
        Assert.NotNull(toDetailed);
        Assert.NotNull(jsonOptionsField);
        var jsonOptions = jsonOptionsField.GetValue(null) as JsonSerializerOptions;
        Assert.NotNull(jsonOptions);

        var sparseEntry = new PluginRuntimeEntry
        {
            PluginId = "ext.sparse",
            Name = "Sparse Plugin",
            Version = "1.0.0",
            Origin = PluginOrigin.ExtensionPackage,
            Status = PluginRuntimeStatus.Disabled,
            IsEnabled = false,
            HasInProcessConsent = false,
            Capabilities = new[]
            {
                new ExtensionCapabilityDescriptor(
                    ExtensionCapabilityKind.Analyzer,
                    new[] { "generic-asset" },
                    new[] { ".bin" },
                    5,
                    ExtensionApiVersion.CurrentApiVersion,
                    IsReadOnly: true)
            },
            RegisteredProviderIds = new[] { "prov-1" },
            RegisteredVariantAdapterIds = new[] { "var-1" },
            RegisteredMiddlewareModuleIds = new[] { "mw-1" }
        };

        object? summaryDto = toSummary.Invoke(null, new object[] { sparseEntry });
        Assert.NotNull(summaryDto);
        string summaryJson = JsonSerializer.Serialize(summaryDto, summaryDto.GetType(), jsonOptions);
        using (JsonDocument summaryDoc = JsonDocument.Parse(summaryJson))
        {
            JsonElement root = summaryDoc.RootElement;
            AssertExactPropertyNames(
                root,
                "pluginId",
                "name",
                "version",
                "origin",
                "status",
                "isEnabled",
                "hasInProcessConsent",
                "isolationMode",
                "riskLevel",
                "capabilities",
                "registeredProviderIds",
                "registeredVariantAdapterIds",
                "registeredMiddlewareModuleIds",
                "packageRootDirectory",
                "effectiveSha256",
                "lastFault");
            Assert.Equal("ExtensionPackage", root.GetProperty("origin").GetString());
            Assert.Equal("Disabled", root.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("isolationMode").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("riskLevel").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("packageRootDirectory").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("effectiveSha256").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("lastFault").ValueKind);
            JsonElement cap = Assert.Single(root.GetProperty("capabilities").EnumerateArray().ToArray());
            AssertExactPropertyNames(cap, "kind", "formatIds", "priority");
            Assert.Equal("Analyzer", cap.GetProperty("kind").GetString());
            Assert.Equal(5, cap.GetProperty("priority").GetInt32());
        }

        object? detailedDto = toDetailed.Invoke(null, new object[] { sparseEntry });
        Assert.NotNull(detailedDto);
        string detailedJson = JsonSerializer.Serialize(detailedDto, detailedDto.GetType(), jsonOptions);
        using (JsonDocument detailedDoc = JsonDocument.Parse(detailedJson))
        {
            JsonElement root = detailedDoc.RootElement;
            AssertExactPropertyNames(
                root,
                "pluginId",
                "name",
                "version",
                "origin",
                "status",
                "isEnabled",
                "hasInProcessConsent",
                "manifest",
                "riskReport",
                "verificationResult",
                "capabilities",
                "registeredProviderIds",
                "registeredVariantAdapterIds",
                "registeredMiddlewareModuleIds",
                "lastFault",
                "packageRootDirectory",
                "entryAssemblyPath",
                "effectiveSha256");
            Assert.Equal(JsonValueKind.Null, root.GetProperty("manifest").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("riskReport").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("verificationResult").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("lastFault").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("packageRootDirectory").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("entryAssemblyPath").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("effectiveSha256").ValueKind);
        }

        var manifest = new ExtensionManifest
        {
            Id = "ext.full",
            Name = "Full Plugin",
            Version = "2.1.0",
            EntryAssembly = "Full.dll",
            EntryType = "Full.Plugin",
            IsolationMode = ExtensionIsolationMode.IsolatedOutOfProcess
        };
        var riskReport = new ExtensionPermissionRiskReport(
            "ext.full",
            "Full Plugin",
            ExtensionIsolationMode.IsolatedOutOfProcess,
            ExtensionRiskLevel.Low,
            Array.Empty<ExtensionPermissionRiskItem>(),
            "Read-only isolated plugin",
            RequiresExplicitUserConsent: false);
        var populatedEntry = new PluginRuntimeEntry
        {
            PluginId = "ext.full",
            Name = "Full Plugin",
            Version = "2.1.0",
            Origin = PluginOrigin.ExtensionPackage,
            Status = PluginRuntimeStatus.OutOfProcessReady,
            IsEnabled = true,
            Manifest = manifest,
            RiskReport = riskReport,
            VerificationResult = new ExtensionPackageVerificationResult(
                IsValid: true,
                IsApiCompatible: true,
                IsIntegrityValid: true,
                Diagnostics: Array.Empty<ExtensionDiagnostic>(),
                RiskReport: riskReport,
                ParsedMinApiVersion: ExtensionApiVersion.CurrentApiVersion,
                ParsedMaxApiVersion: null),
            PackageRootDirectory = "plugins/ext.full",
            EntryAssemblyPath = "plugins/ext.full/Full.dll",
            EffectiveSha256 = new string('a', 64),
            LastFault = new ExtensionDiagnostic("WARN_01", ExtensionDiagnosticSeverity.Warning, "Minor warning")
        };

        object? populatedSummary = toSummary.Invoke(null, new object[] { populatedEntry });
        Assert.NotNull(populatedSummary);
        using (JsonDocument popDoc = JsonDocument.Parse(JsonSerializer.Serialize(populatedSummary, populatedSummary.GetType(), jsonOptions)))
        {
            JsonElement root = popDoc.RootElement;
            Assert.Equal("IsolatedOutOfProcess", root.GetProperty("isolationMode").GetString());
            Assert.Equal("Low", root.GetProperty("riskLevel").GetString());
            Assert.Equal("plugins/ext.full", root.GetProperty("packageRootDirectory").GetString());
            Assert.Equal(new string('a', 64), root.GetProperty("effectiveSha256").GetString());
            Assert.Equal("WARN_01", root.GetProperty("lastFault").GetProperty("code").GetString());
        }
    }

    private static PluginRuntimeManager CreateIsolatedPluginManager(string configurationPath)
    {
        return new PluginRuntimeManager(
            configurationPath: configurationPath,
            middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
            includeDefaultDirectories: false,
            includeLegacyDecryptionDirectories: false);
    }

    private static AppUpdateEnvironment CreateStagedUpdateFixture(
        string root,
        out string payloadDir,
        out string sha256Hex)
    {
        string installDir = Path.Combine(root, "install");
        string updatesRoot = Path.Combine(root, "updates");
        payloadDir = Path.Combine(updatesRoot, "staging", "1.2.0", "payload");
        Directory.CreateDirectory(installDir);
        Directory.CreateDirectory(payloadDir);

        string exePath = Path.Combine(installDir, "AssetStudio.Avalonia.exe");
        string stagedExePath = Path.Combine(payloadDir, "AssetStudio.Avalonia.exe");
        File.WriteAllBytes(exePath, Encoding.ASCII.GetBytes("old-binary"));
        File.WriteAllBytes(stagedExePath, Encoding.ASCII.GetBytes("new-binary"));

        string zipPath = Path.Combine(updatesRoot, "AssetStudio-win-x64-1.2.0.zip");
        using (ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            archive.CreateEntryFromFile(stagedExePath, "AssetStudio.Avalonia.exe");
        }

        sha256Hex = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(zipPath))).ToLowerInvariant();

        return new AppUpdateEnvironment
        {
            ProductKind = AppUpdateProductKind.Avalonia,
            CurrentVersion = new SemanticVersion(1, 0, 0),
            InstallDirectory = installDir,
            ExecutablePath = exePath,
            UpdatesRootDirectory = updatesRoot,
            InstallKind = AppUpdateInstallKind.WindowsPortableZip,
            IsWindows = true,
            IsLinux = false,
            IsMacOS = false,
            ProcessArchitecture = Architecture.X64,
            CurrentProcessId = Environment.ProcessId
        };
    }

    private static string AssertRoundTripWithKeys<T>(
        T value,
        JsonSerializerOptions options,
        params string[] expectedKeys)
    {
        string json = JsonSerializer.Serialize(value, options);
        using (JsonDocument doc = JsonDocument.Parse(json))
        {
            AssertExactPropertyNames(doc.RootElement, expectedKeys);
        }

        T? roundTripped = JsonSerializer.Deserialize<T>(json, options);
        Assert.NotNull(roundTripped);
        string secondJson = JsonSerializer.Serialize(roundTripped, options);
        Assert.Equal(json, secondJson);
        return json;
    }

    private static void AssertExactPropertyNames(JsonElement element, params string[] expectedNames)
    {
        Assert.Equal(JsonValueKind.Object, element.ValueKind);
        string[] actualNames = element.EnumerateObject().Select(static p => p.Name).ToArray();
        Assert.Equal(expectedNames, actualNames);
    }

    private static void WithTempDirectory(Action<string> action)
    {
        string root = Path.Combine(Path.GetTempPath(), $"AssetStudioPersistCompat-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            action(root);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
