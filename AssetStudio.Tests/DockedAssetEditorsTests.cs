#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

public sealed class DockedAssetEditorsTests
{
    private static readonly Regex AvaloniaUsingRegex = new(
        @"^\s*using\s+(?:global::)?Avalonia(?:\.[A-Za-z0-9_]+)?\s*;",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    [Fact]
    public void Texture2DEditorViewModel_ReplacementLivePreviewOutcomesAndReset_WorkAsExpected()
    {
        var origThumb = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        var vm = new Texture2DEditorViewModel(
            assetName: "HeroAlbedo",
            pathId: 4201L,
            originalWidth: 1024,
            originalHeight: 1024,
            originalFormatText: "BC7",
            originalThumbnailPngBytes: origThumb);

        Assert.Equal("HeroAlbedo", vm.AssetName);
        Assert.Equal(4201L, vm.PathId);
        Assert.Equal("1024×1024", vm.OriginalDimensionsText);
        Assert.Contains("PathID 4201", vm.HeaderSubtitle);
        Assert.Contains("1024×1024", vm.HeaderSubtitle);
        Assert.Contains("BC7", vm.HeaderSubtitle);
        Assert.True(vm.HasOriginalThumbnail);
        Assert.True(vm.GenerateMipmaps);
        Assert.True(vm.LivePreviewEnabled);
        Assert.True(vm.IsDockedMode);
        Assert.False(vm.IsDialogMode);
        Assert.False(vm.HasReplacementImage);
        Assert.False(vm.CanSave);
        Assert.False(vm.SaveCommand.CanExecute());
        Assert.False(vm.QueueCommand.CanExecute());
        Assert.False(vm.ResetAllCommand.CanExecute());
        Assert.Equal(MaterialEditorDialogOutcome.Cancelled, vm.Outcome);

        int livePreviewCount = 0;
        vm.LivePreviewChanged += () => livePreviewCount++;

        var replacementThumb = new byte[] { 1, 2, 3, 4 };
        vm.SetReplacementImage("custom_albedo.png", 2048, 2048, replacementThumb);

        Assert.Equal(1, livePreviewCount);
        Assert.True(vm.HasReplacementImage);
        Assert.True(vm.HasReplacementThumbnail);
        Assert.Equal("custom_albedo.png", vm.ReplacementFilePath);
        Assert.Equal("custom_albedo.png", vm.ReplacementFileName);
        Assert.Equal(2048, vm.ReplacementWidth);
        Assert.Equal(2048, vm.ReplacementHeight);
        Assert.Equal("2048×2048", vm.ReplacementDimensionsText);
        Assert.True(vm.CanSave);
        Assert.True(vm.SaveCommand.CanExecute());
        Assert.True(vm.QueueCommand.CanExecute());
        Assert.True(vm.ResetAllCommand.CanExecute());

        // Toggling LivePreviewEnabled fires LivePreviewChanged
        vm.LivePreviewEnabled = false;
        Assert.Equal(2, livePreviewCount);
        vm.LivePreviewEnabled = false; // unchanged value does not re-fire
        Assert.Equal(2, livePreviewCount);
        vm.LivePreviewEnabled = true;
        Assert.Equal(3, livePreviewCount);

        // Save, Queue, and Cancel outcomes
        var closeSignals = new List<bool>();
        vm.RequestClose += confirmed => closeSignals.Add(confirmed);

        vm.QueueCommand.Execute();
        Assert.Equal(MaterialEditorDialogOutcome.AddToBatchQueue, vm.Outcome);
        Assert.Equal("custom_albedo.png", vm.ConfirmedReplacementFilePath);
        Assert.Equal(new[] { true }, closeSignals);

        vm.SaveCommand.Execute();
        Assert.Equal(MaterialEditorDialogOutcome.SaveImmediate, vm.Outcome);
        Assert.Equal("custom_albedo.png", vm.ConfirmedReplacementFilePath);
        Assert.Equal(new[] { true, true }, closeSignals);

        vm.CancelCommand.Execute();
        Assert.Equal(MaterialEditorDialogOutcome.Cancelled, vm.Outcome);
        Assert.Null(vm.ConfirmedReplacementFilePath);
        Assert.Equal(new[] { true, true, false }, closeSignals);

        // ResetAllCommand clears replacement state and notifies live preview
        vm.ResetAllCommand.Execute();
        Assert.Equal(4, livePreviewCount);
        Assert.False(vm.HasReplacementImage);
        Assert.False(vm.HasReplacementThumbnail);
        Assert.Null(vm.ReplacementFilePath);
        Assert.Equal(0, vm.ReplacementWidth);
        Assert.Equal(0, vm.ReplacementHeight);
        Assert.Equal("—", vm.ReplacementDimensionsText);
        Assert.False(vm.CanSave);
        Assert.False(vm.SaveCommand.CanExecute());
        Assert.False(vm.QueueCommand.CanExecute());
        Assert.False(vm.ResetAllCommand.CanExecute());
    }

    [Fact]
    public void MeshEditorViewModel_ReplacementStatsLivePreviewValidationAndReset_WorkAsExpected()
    {
        var vm = new MeshEditorViewModel(
            assetName: "CrateMesh",
            pathId: 7788L,
            originalVertexCount: 24,
            originalTriangleCount: 12,
            originalSubMeshCount: 1);

        Assert.Equal("CrateMesh", vm.AssetName);
        Assert.Equal(7788L, vm.PathId);
        Assert.Equal(24, vm.OriginalVertexCount);
        Assert.Equal(12, vm.OriginalTriangleCount);
        Assert.Equal(1, vm.OriginalSubMeshCount);
        Assert.Equal("24 vertices · 12 triangles · 1 submesh(es)", vm.OriginalStatsSummary);
        Assert.Contains("PathID 7788", vm.HeaderSubtitle);
        Assert.True(vm.LivePreviewEnabled);
        Assert.True(vm.IsDockedMode);
        Assert.False(vm.HasReplacementMesh);
        Assert.Null(vm.ReplacementSpec);
        Assert.False(vm.HasValidationError);
        Assert.False(vm.CanSave);

        int livePreviewCount = 0;
        vm.LivePreviewChanged += () => livePreviewCount++;

        var spec = CreateSyntheticMeshSpec(vertexCount: 1200, triangleCount: 800, subMeshCount: 2);
        vm.SetReplacementMesh("edited_crate.glb", spec);

        Assert.Equal(1, livePreviewCount);
        Assert.True(vm.HasReplacementMesh);
        Assert.Same(spec, vm.ReplacementSpec);
        Assert.Equal("edited_crate.glb", vm.ReplacementFilePath);
        Assert.Equal("edited_crate.glb", vm.ReplacementFileName);
        Assert.Equal(1200, vm.ReplacementVertexCount);
        Assert.Equal(800, vm.ReplacementTriangleCount);
        Assert.Equal(2, vm.ReplacementSubMeshCount);
        Assert.Equal("1,200 vertices · 800 triangles · 2 submesh(es)", vm.ReplacementStatsSummary);
        Assert.False(vm.HasValidationError);
        Assert.True(vm.CanSave);
        Assert.True(vm.SaveCommand.CanExecute());
        Assert.True(vm.QueueCommand.CanExecute());

        // Toggling LivePreviewEnabled fires LivePreviewChanged
        vm.LivePreviewEnabled = false;
        Assert.Equal(2, livePreviewCount);
        vm.LivePreviewEnabled = true;
        Assert.Equal(3, livePreviewCount);

        // Validation error disables CanSave and action commands
        vm.SetValidationError("glTF document does not contain any meshes.");
        Assert.True(vm.HasValidationError);
        Assert.Equal("glTF document does not contain any meshes.", vm.ValidationError);
        Assert.False(vm.CanSave);
        Assert.False(vm.SaveCommand.CanExecute());
        Assert.False(vm.QueueCommand.CanExecute());
        Assert.True(vm.ResetAllCommand.CanExecute());

        // Loading a valid replacement clears validation error and re-enables CanSave
        vm.SetReplacementMesh("fixed_crate.glb", spec);
        Assert.False(vm.HasValidationError);
        Assert.Null(vm.ValidationError);
        Assert.True(vm.CanSave);
        Assert.Equal(4, livePreviewCount);

        // Queue, Save, and Cancel outcomes
        var closeSignals = new List<bool>();
        vm.RequestClose += confirmed => closeSignals.Add(confirmed);

        vm.QueueCommand.Execute();
        Assert.Equal(MaterialEditorDialogOutcome.AddToBatchQueue, vm.Outcome);
        Assert.Same(spec, vm.ConfirmedSpec);
        Assert.Equal("fixed_crate.glb", vm.ConfirmedReplacementFilePath);

        vm.SaveCommand.Execute();
        Assert.Equal(MaterialEditorDialogOutcome.SaveImmediate, vm.Outcome);
        Assert.Same(spec, vm.ConfirmedSpec);

        vm.CancelCommand.Execute();
        Assert.Equal(MaterialEditorDialogOutcome.Cancelled, vm.Outcome);
        Assert.Null(vm.ConfirmedSpec);
        Assert.Equal(new[] { true, true, false }, closeSignals);

        // ResetAllCommand clears replacement state and notifies live preview
        vm.ResetAllCommand.Execute();
        Assert.Equal(5, livePreviewCount);
        Assert.False(vm.HasReplacementMesh);
        Assert.Null(vm.ReplacementSpec);
        Assert.Null(vm.ReplacementFilePath);
        Assert.Equal(0, vm.ReplacementVertexCount);
        Assert.Equal(0, vm.ReplacementTriangleCount);
        Assert.Equal(0, vm.ReplacementSubMeshCount);
        Assert.False(vm.HasValidationError);
        Assert.False(vm.CanSave);
        Assert.False(vm.ResetAllCommand.CanExecute());
    }

    [Fact]
    public void MonoBehaviourEditorViewModel_DockedModeToggleAndExistingEditFlow_WorkCleanly()
    {
        var extraction = new MonoBehaviourFieldExtractionResult(
            Fields: new[]
            {
                new MonoBehaviourExtractedField("m_Speed", "float", "2.5", IsBool: false),
                new MonoBehaviourExtractedField("m_Enabled", "bool", "true", IsBool: true)
            },
            SkippedUnsupportedCount: 0,
            WasTruncated: false);

        var vm = new MonoBehaviourEditorViewModel("UnitStats", "UnitStats", 9001L, extraction);

        // Defaults to dialog mode for backwards compatibility
        Assert.False(vm.IsDockedMode);
        Assert.True(vm.IsDialogMode);

        var changedProps = new List<string?>();
        vm.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

        vm.IsDockedMode = true;
        Assert.True(vm.IsDockedMode);
        Assert.False(vm.IsDialogMode);
        Assert.Contains(nameof(MonoBehaviourEditorViewModel.IsDockedMode), changedProps);
        Assert.Contains(nameof(MonoBehaviourEditorViewModel.IsDialogMode), changedProps);

        vm.IsDockedMode = false;
        Assert.False(vm.IsDockedMode);
        Assert.True(vm.IsDialogMode);

        // Existing edit / queue / save / reset flow works identically in docked mode
        vm.IsDockedMode = true;
        Assert.False(vm.CanSave);

        vm.Fields[0].CurrentValueText = "6.25";
        vm.Fields[1].CurrentBoolValue = false;
        Assert.Equal(2, vm.PendingChangeCount);
        Assert.True(vm.CanSave);

        var closeSignals = new List<bool>();
        vm.RequestClose += confirmed => closeSignals.Add(confirmed);

        vm.QueueCommand.Execute();
        Assert.Equal(MonoBehaviourEditorDialogOutcome.AddToBatchQueue, vm.Outcome);
        Assert.NotNull(vm.ConfirmedPatches);
        Assert.Equal(2, vm.ConfirmedPatches!.Count);

        vm.SaveCommand.Execute();
        Assert.Equal(MonoBehaviourEditorDialogOutcome.SaveImmediate, vm.Outcome);
        Assert.Equal(new[] { true, true }, closeSignals);

        vm.ResetAllCommand.Execute();
        Assert.Equal(0, vm.PendingChangeCount);
        Assert.False(vm.CanSave);
    }

    [Fact]
    public void DockedEditorViewModels_HaveZeroAvaloniaImportsOrTypeReferences()
    {
        var repoRoot = LocateRepositoryRoot();
        var viewModelFiles = new[]
        {
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "ViewModels", "MonoBehaviourEditorViewModel.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "ViewModels", "Texture2DEditorViewModel.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "ViewModels", "MeshEditorViewModel.cs")
        };

        foreach (var file in viewModelFiles)
        {
            Assert.True(File.Exists(file), $"Expected ViewModel file not found: {file}");
            var content = File.ReadAllText(file);
            Assert.False(
                AvaloniaUsingRegex.IsMatch(content),
                $"{Path.GetFileName(file)} must not contain any 'using Avalonia' imports.");
        }

        var vmTypes = new[]
        {
            typeof(MonoBehaviourEditorViewModel),
            typeof(MonoBehaviourFieldRowViewModel),
            typeof(Texture2DEditorViewModel),
            typeof(MeshEditorViewModel)
        };

        foreach (var type in vmTypes)
        {
            foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                AssertNotAvaloniaType(prop.PropertyType, $"{type.Name}.{prop.Name}");
            }

            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                AssertNotAvaloniaType(field.FieldType, $"{type.Name}.{field.Name}");
            }
        }
    }

    private static MeshReplacementSpec CreateSyntheticMeshSpec(int vertexCount, int triangleCount, int subMeshCount)
    {
        var indices = new uint[triangleCount * 3];
        var subMeshes = new SubMeshReplacementSpec[subMeshCount];
        uint trisPerSub = (uint)(triangleCount / Math.Max(1, subMeshCount));
        for (int i = 0; i < subMeshCount; i++)
        {
            subMeshes[i] = new SubMeshReplacementSpec(
                FirstIndex: (uint)i * trisPerSub * 3u,
                IndexCount: trisPerSub * 3u,
                FirstVertex: 0u,
                VertexCount: (uint)vertexCount,
                LocalAabbCenter: Vector3.Zero,
                LocalAabbExtent: Vector3.One);
        }

        return new MeshReplacementSpec
        {
            Name = "SyntheticMesh",
            VertexCount = vertexCount,
            Positions = new float[vertexCount * 3],
            Indices = indices,
            SubMeshes = subMeshes,
            LocalAabbCenter = Vector3.Zero,
            LocalAabbExtent = Vector3.One
        };
    }

    private static string LocateRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            var candidate = Path.Combine(current.FullName, "AssetStudio.Avalonia", "AssetStudio.Avalonia.csproj");
            if (File.Exists(candidate))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException($"Unable to locate repository root from '{AppContext.BaseDirectory}'.");
    }

    private static void AssertNotAvaloniaType(Type type, string memberName)
    {
        var ns = type.Namespace ?? string.Empty;
        Assert.False(
            string.Equals(ns, "Avalonia", StringComparison.Ordinal) || ns.StartsWith("Avalonia.", StringComparison.Ordinal),
            $"ViewModel member '{memberName}' must not reference Avalonia type '{type.FullName}'.");

        if (type.IsGenericType)
        {
            foreach (var arg in type.GetGenericArguments())
            {
                AssertNotAvaloniaType(arg, memberName);
            }
        }
    }
}
