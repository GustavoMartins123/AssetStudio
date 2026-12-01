#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

public sealed class CoreLayerBoundaryTests
{
    private static readonly string[] CoreLayers =
    {
        "AssetStudio.Models",
        "AssetStudio.Indexing",
        "AssetStudio.Analysis",
        "AssetStudio.Scripting",
        "AssetStudio.ProjectStorage",
        "AssetStudio.Modding",
        "AssetStudio.UseCases",
    };

    private static readonly Regex UiImportRegex = new(@"^\s*using\s+(global::)?(Avalonia|OpenTK|FFmpegVideoPlayer|AssetStudio\.Avalonia)\b", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex ProjectReferenceRegex = new(@"<ProjectReference\s+Include=""[^""]*?([\w.]+)\.csproj""", RegexOptions.Compiled);
    private static readonly Regex PackageReferenceRegex = new(@"<PackageReference\s+Include=""([^""]+)""", RegexOptions.Compiled);

    [Fact]
    public void CoreProjects_HaveNoUserInterfaceReferences()
    {
        var root = LocateRepositoryRoot();
        foreach (var layer in CoreLayers)
        {
            var dir = Path.Combine(root, layer);
            var csproj = File.ReadAllText(Path.Combine(dir, layer + ".csproj"));
            foreach (Match m in PackageReferenceRegex.Matches(csproj))
            {
                var package = m.Groups[1].Value;
                Assert.False(
                    package.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase)
                    || package.StartsWith("OpenTK", StringComparison.OrdinalIgnoreCase)
                    || package.StartsWith("FFmpegVideoPlayer", StringComparison.OrdinalIgnoreCase),
                    $"{layer} must not reference UI package {package}.");
            }

            foreach (Match m in ProjectReferenceRegex.Matches(csproj))
            {
                Assert.NotEqual("AssetStudio.Avalonia", m.Groups[1].Value);
            }
            foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                if (IsBuildOutput(file))
                {
                    continue;
                }

                var text = File.ReadAllText(file);
                Assert.False(UiImportRegex.IsMatch(text), $"{Path.GetRelativePath(root, file)} must not import UI namespaces.");
                Assert.DoesNotContain("namespace AssetStudio.Avalonia", text, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void CoreProjects_OnlyReferenceLowerLayers()
    {
        var root = LocateRepositoryRoot();
        for (int i = 0; i < CoreLayers.Length; i++)
        {
            var csproj = File.ReadAllText(Path.Combine(root, CoreLayers[i], CoreLayers[i] + ".csproj"));
            var allowed = new HashSet<string>(CoreLayers.Take(i), StringComparer.Ordinal) { "AssetStudio", "AssetStudioUtility" };
            foreach (Match m in ProjectReferenceRegex.Matches(csproj))
            {
                Assert.True(allowed.Contains(m.Groups[1].Value), $"{CoreLayers[i]} must not reference {m.Groups[1].Value}.");
            }
        }
    }

    [Fact]
    public void GuiAndCli_ShareTheSameEditUseCases()
    {
        var root = LocateRepositoryRoot();
        Assert.Contains("AssetStudio.UseCases", File.ReadAllText(Path.Combine(root, "AssetStudio.CLI", "AssetStudio.CLI.csproj")), StringComparison.Ordinal);
        Assert.Contains("AssetStudio.UseCases", File.ReadAllText(Path.Combine(root, "AssetStudio.Avalonia", "AssetStudio.Avalonia.csproj")), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(root, "AssetStudio.Avalonia", "Services", "GuiFeatureBridgeService.cs")));

        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "AssetStudio.CLI"), "*.cs", SearchOption.AllDirectories)
                     .Concat(Directory.EnumerateFiles(Path.Combine(root, "AssetStudio.Avalonia"), "*.cs", SearchOption.AllDirectories)))
        {
            if (IsBuildOutput(file))
            {
                continue;
            }

            var text = File.ReadAllText(file);
            Assert.DoesNotContain("GuiFeatureBridgeService", text, StringComparison.Ordinal);
            Assert.DoesNotContain(".assetstudio-edit-", text, StringComparison.Ordinal);
            Assert.DoesNotContain("TextAssetEditor.WriteEditedCopy(", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Texture2DEditor.WriteBundleEditedCopy(", text, StringComparison.Ordinal);
            Assert.DoesNotContain("MaterialEditor.WriteBundleEditedCopy(", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EditedCopyEngine_StagesBackupCommitsAndRecordsHistoryInExactOutputDirectory()
    {
        var temp = CreateTempDirectory();
        try
        {
            var source = Path.Combine(temp, "plain.assets");
            File.WriteAllBytes(source, Enumerable.Range(0, 512).Select(static i => (byte)(i * 7)).ToArray());
            var ledger = Path.Combine(temp, "ledger.json");
            var store = new ModHistoryStore(ledger);
            var output = Path.Combine(temp, "out");

            var target = new EditedCopyTarget
            {
                SourceFilePath = source,
                ExactOutputDirectory = output,
                TreatAsBundle = false,
                PathId = 42,
                HistoryStore = store,
                AssetName = "Sample"
            };

            var plan = EditedCopyEngine.Prepare(target, "TextAsset", "edited");
            var outcome = EditedCopyEngine.Execute(plan, stage =>
            {
                File.WriteAllText(stage.StagedEdited, "edited");
                return 7;
            });
            EditedCopyEngine.RecordHistory(outcome, "TextAsset", "summary");

            Assert.Equal(7, outcome.EditResult);
            Assert.Equal(Path.Combine(output, "plain.assets"), outcome.EditedFilePath);
            Assert.Equal("edited", File.ReadAllText(outcome.EditedFilePath));
            Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(outcome.BackupFilePath));
            Assert.Empty(Directory.EnumerateDirectories(temp, ".assetstudio-*"));
            Assert.Null(outcome.CatalogUpdate);

            var edit = Assert.Single(store.LoadSnapshot().AssetEdits);
            Assert.Equal("Sample", edit.AssetName);
            Assert.Equal(42, edit.PathId);
            Assert.Equal(outcome.EditedFilePath, edit.OutputFilePath);

            Assert.Throws<IOException>(() => EditedCopyEngine.Prepare(target, "TextAsset", "edited"));
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    [Fact]
    public void EditedCopyEngine_AllocatesUniqueFoldersUnderRootAndCleansStagingOnFailure()
    {
        var temp = CreateTempDirectory();
        try
        {
            var source = Path.Combine(temp, "plain.assets");
            File.WriteAllBytes(source, new byte[64]);
            var root = Path.Combine(temp, "edits");
            var target = new EditedCopyTarget
            {
                SourceFilePath = source,
                DestinationRootDirectory = root,
                PathId = 5,
                HistoryStore = new ModHistoryStore(Path.Combine(temp, "ledger.json"))
            };

            var first = EditedCopyEngine.Execute(EditedCopyEngine.Prepare(target, "Mesh", "edited_mesh"), stage =>
            {
                File.Copy(stage.StagedBackup, stage.StagedEdited);
                return 0;
            });
            var second = EditedCopyEngine.Execute(EditedCopyEngine.Prepare(target, "Mesh", "edited_mesh"), stage =>
            {
                File.Copy(stage.StagedBackup, stage.StagedEdited);
                return 0;
            });

            Assert.Equal(Path.Combine(root, "edited_mesh_plain_5"), first.OutputDirectory);
            Assert.Equal(Path.Combine(root, "edited_mesh_plain_5_1"), second.OutputDirectory);
            Assert.False(first.IsUnityFsBundle);
            Assert.Null(first.SerializedEntryName);

            var failing = EditedCopyEngine.Prepare(target, "Mesh", "edited_mesh");
            Assert.Throws<InvalidDataException>(() => EditedCopyEngine.Execute<int>(failing, static _ => throw new InvalidDataException("boom")));
            Assert.False(Directory.Exists(failing.OutputDirectory));
            Assert.Empty(Directory.EnumerateDirectories(root, ".assetstudio-*"));
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    [Fact]
    public void EditPatchFiles_MergeKeepsOverridesAndCombinesLists()
    {
        var baseSpec = new MaterialEditSpec
        {
            Floats = new Dictionary<string, float> { ["_Glossiness"] = 0.2f, ["_Metallic"] = 0.1f },
            RemoveProperties = new[] { "_A" },
            CustomRenderQueue = 2000
        };
        var overrides = new MaterialEditSpec
        {
            Floats = new Dictionary<string, float> { ["_Glossiness"] = 0.9f },
            RemoveProperties = new[] { "_B" },
            DoubleSidedGI = true
        };

        var merged = EditPatchFiles.MergeMaterialSpecs(baseSpec, overrides);

        Assert.Equal(0.9f, merged.Floats!["_Glossiness"]);
        Assert.Equal(0.1f, merged.Floats["_Metallic"]);
        Assert.Equal(new[] { "_A", "_B" }, merged.RemoveProperties!.OrderBy(static x => x).ToArray());
        Assert.Equal(2000, merged.CustomRenderQueue);
        Assert.True(merged.DoubleSidedGI);
        Assert.True(EditPatchFiles.TryParseColor("1,0.5,0,1", out var color));
        Assert.Equal(0.5f, color.G);
        Assert.False(EditPatchFiles.TryParseColor("1,0.5", out _));
    }

    private static bool IsBuildOutput(string path) =>
        path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
        || path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);

    private static string CreateTempDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "assetstudio-core-layer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static string LocateRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "AssetStudio.Avalonia", "AssetStudio.Avalonia.csproj")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException($"Unable to locate repository root from '{AppContext.BaseDirectory}'.");
    }
}
