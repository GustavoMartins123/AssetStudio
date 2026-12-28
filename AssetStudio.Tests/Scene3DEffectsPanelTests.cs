#nullable enable
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Scene3DLoading;
using AssetStudio.Avalonia.ViewModels;
using Xunit;
using Vec3 = System.Numerics.Vector3;

namespace AssetStudio.Tests;

public sealed class Scene3DEffectsPanelTests
{
    [Fact]
    public void PreviewRestrictionsStayInThePanelAndLogWhileResourceFailuresReachStatus()
    {
        var status = new List<string>();
        using var log = new AssetStudio.Avalonia.GUILogger(status.Add);
        var tracker = new Scene3DShaderOutcomeTracker { RendererFeatureLogger = log };
        var custom = new Scene3DRendererFeatureDescriptor("Game pass", "GamePass", "Scene",
            Scene3DUrpFeatureKind.UnknownCustom, true, 0, 0,
            Scene3DRendererFeatureSupportKind.UnavailableCustomLogic, "Requires a game script.");
        var missing = custom with { Name = "Lens", SupportKind = Scene3DRendererFeatureSupportKind.MissingResource };
        tracker.RecordRendererFeatures([custom, missing]);
        tracker.RecordRendererFeatures([custom, missing]);
        Assert.Contains("Lens", Assert.Single(status));
        var warnings = log.GetMessages(LoggerEvent.Warning);
        Assert.Equal(2, warnings.Length);
        Assert.Contains(warnings, warning => warning.Contains("Game pass"));
        Assert.Contains(warnings, warning => warning.Contains("Lens"));
    }

    [Fact]
    public void PreviewUsesOriginalComponentStatesAndResetsWhenReplacingOrClosingTheScene()
    {
        var vm = new Scene3DPreviewViewModel(() => true);
        var component = new Scene3DHighlightEffectInfo
        {
            Name = "Switch", Targets = [new("scene", 10)],
            Highlighted = false, Enabled = false, ActiveInHierarchy = false
        };
        var snapshot = SceneWithHighlights([component]);
        vm.LoadSnapshot(snapshot);
        Assert.False(vm.PreviewAllEffects);
        Assert.False(vm.IsEffectsExpanded);
        Assert.Empty(vm.Effects);

        int requests = 0;
        vm.ShaderOptionsChanged += () => requests++;
        vm.ToggleEffectsExpandedCommand.Execute(null);
        Assert.True(vm.CanPreviewAllEffects);
        Assert.IsAssignableFrom<IList>(vm.Effects);
        Assert.Equal("Disabled", vm.Effects[0].State);
        Assert.Equal(component.Name, vm.Effects[1].Name);
        Assert.Equal("Highlight off", vm.Effects[1].State);
        Assert.Contains("Disabled", vm.Effects[1].Detail);
        Assert.Contains("Inactive object", vm.Effects[1].Detail);
        Assert.Equal(0, requests);

        vm.PreviewAllEffects = true;
        vm.PreviewAllEffects = true;
        Assert.Equal(1, requests);
        Assert.False(component.Highlighted);
        Assert.False(component.Enabled);
        Assert.Equal("Highlight off", vm.Effects[1].State);
        vm.ToggleControlsOverlayCommand.Execute(null);
        Assert.False(vm.IsEffectsExpanded);
        Assert.Empty(vm.Effects);
        Assert.True(vm.PreviewAllEffects);

        vm.LoadSnapshot(SceneWithHighlights([component]), raiseFiltersChanged: false);
        Assert.False(vm.PreviewAllEffects);
        Assert.False(vm.IsEffectsExpanded);
        vm.PreviewAllEffects = true;
        vm.ExitSceneModeCommand.Execute(null);
        Assert.False(vm.PreviewAllEffects);
        vm.LoadSnapshot(snapshot);
        vm.ToggleEffectsExpandedCommand.Execute(null);
        vm.PreviewAllEffects = true;
        vm.ClearScene();
        Assert.False(vm.IsEffectsExpanded);
        Assert.False(vm.PreviewAllEffects);
        Assert.False(vm.CanPreviewAllEffects);
        Assert.Empty(vm.Effects);
    }

    [Fact]
    public void SelectedLocalCameraUsesItsOwnRendererAndRetainsUnavailableFeatureDiagnostics()
    {
        var vm = new Scene3DPreviewViewModel(() => true);
        var camera = new Scene3DCameraInfo(new("scene", 1), "Secondary", Vec3.Zero,
            Vec3.UnitZ, Vec3.UnitY, 0.1f, 100f, 60f, null, uint.MaxValue, true, false, false, null, null)
        {
            RendererIndex = 1
        };
        var unknown = new Scene3DRendererFeatureDescriptor("Custom pass", "CustomPass", "Scene",
            Scene3DUrpFeatureKind.UnknownCustom, true, 0, 0,
            Scene3DRendererFeatureSupportKind.UnavailableCustomLogic, "Requires a game script.");
        var missing = unknown with { Name = "Lens", IsActive = false, SupportKind = Scene3DRendererFeatureSupportKind.MissingResource };
        vm.LoadSnapshot(new Scene3DPreviewSnapshot
        {
            Environment = new Scene3DEnvironmentInfo
            {
                Cameras = [camera],
                RendererFeatures = [HighlightFeature()],
                UrpRenderersByIndex = new Dictionary<int, Scene3DUrpRendererSettings>
                {
                    [camera.RendererIndex] = new() { RendererFeatures = [unknown, missing] }
                },
                HighlightEffects = [new() { Name = "Lamp", Highlighted = true, Targets = [new("scene", 2)] }]
            }
        }, "project");
        vm.ToggleEffectsExpandedCommand.Execute(null);
        Assert.True(vm.CanPreviewAllEffects);
        vm.PreviewAllEffects = true;
        vm.SelectedCamera = vm.CameraChoices.Single(choice => choice.Camera == camera);
        Assert.True(vm.IsEffectsExpanded);
        Assert.False(vm.CanPreviewAllEffects);
        Assert.False(vm.PreviewAllEffects);
        Assert.Equal(new[] { unknown.Name, missing.Name, "Lamp" }, vm.Effects.Select(row => row.Name));
        Assert.Equal(unknown.Detail, vm.Effects[0].Detail);
        Assert.Contains("unavailable", vm.Effects[0].State);
        Assert.Equal("Missing resource", vm.Effects[1].State);
        Assert.Equal("Highlight on", vm.Effects[2].State);

        vm.LoadSnapshot(SceneWithHighlights([]), "project");
        vm.SelectedCamera = vm.CameraChoices.Single(choice => !choice.FromCurrentScene);
        vm.ToggleEffectsExpandedCommand.Execute(null);
        Assert.Equal(HighlightFeature().Name, Assert.Single(vm.Effects).Name);
        Assert.False(vm.CanPreviewAllEffects);
    }

    [Fact]
    public void SceneWithoutEligibleTargetsShowsRealComponentsAndFollowsWindowLanguage()
    {
        var vm = new Scene3DPreviewViewModel(() => true);
        var localization = new LocalizationService(LocalizationService.PortugueseBrazilCultureName);
        vm.AttachEffectsLocalization(localization);
        try
        {
            vm.LoadSnapshot(SceneWithHighlights([]));
            vm.ToggleEffectsExpandedCommand.Execute(null);
            Assert.Single(vm.Effects);
            Assert.False(vm.CanPreviewAllEffects);
            Assert.StartsWith("Efeitos", vm.EffectsToggleText);
            Assert.Equal("Visualizar todos", vm.PreviewAllEffectsLabel);
            Assert.Contains("alvos de destaque", vm.EffectsPreviewHint);

            vm.LoadSnapshot(SceneWithHighlights([
                new() { Name = "Empty" },
                new() { Name = "Ignored", Ignore = true, Targets = [new("scene", 7)] }
            ]));
            vm.ToggleEffectsExpandedCommand.Execute(null);
            Assert.False(vm.CanPreviewAllEffects);
            Assert.Equal("Destaque desligado", vm.Effects[1].State);
            Assert.Contains("Alvos (0)", vm.Effects[1].Detail);
            Assert.Contains("Ignorado", vm.Effects[2].Detail);
            localization.SetCulture(LocalizationService.DefaultCultureName);
            Assert.StartsWith("Effects", vm.EffectsToggleText);
            Assert.Equal("Preview all", vm.PreviewAllEffectsLabel);
            Assert.Equal("Highlight off", vm.Effects[1].State);
            Assert.Contains("Ignored", vm.Effects[2].Detail);
        }
        finally
        {
            vm.DetachEffectsLocalization();
        }
    }

    [Fact]
    public void EffectsRemainInspectableWithoutShadersAndRowsAreReadOnDemand()
    {
        var vm = new Scene3DPreviewViewModel(() => true);
        var components = new HighlightComponents();
        vm.LoadSnapshot(SceneWithHighlights(components));
        Assert.Equal(0, components.Reads);
        vm.ToggleEffectsExpandedCommand.Execute(null);
        Assert.Equal(1, components.Reads);
        Assert.True(vm.CanPreviewAllEffects);
        Assert.Equal(components.Count + 1, vm.Effects.Count);
        Assert.Equal((components.Count - 1).ToString(), vm.Effects[^1].Name);
        Assert.Equal(2, components.Reads);
        vm.UseOriginalShaders = false;
        Assert.False(vm.CanPreviewAllEffects);
        Assert.Contains("shaders", vm.EffectsPreviewHint);
        vm.UseOriginalShaders = true;
        Assert.True(vm.CanPreviewAllEffects);
    }

    private static Scene3DRendererFeatureDescriptor HighlightFeature() =>
        new("Highlight Plus", "HighlightPlusRenderPassFeature", "Effects",
            Scene3DUrpFeatureKind.HighlightPlus, false, 0, 0, Scene3DRendererFeatureSupportKind.Disabled, "Disabled");

    private static Scene3DPreviewSnapshot SceneWithHighlights(IReadOnlyList<Scene3DHighlightEffectInfo> components) =>
        new()
        {
            Environment = new Scene3DEnvironmentInfo
            {
                RendererFeatures = [HighlightFeature()],
                HighlightEffects = components
            }
        };

    private sealed class HighlightComponents : IReadOnlyList<Scene3DHighlightEffectInfo>
    {
        public int Reads { get; private set; }
        public int Count => 100_000;
        public Scene3DHighlightEffectInfo this[int index]
        {
            get
            {
                Reads++;
                return new() { Name = index.ToString(), Targets = [new("scene", index + 1)] };
            }
        }

        public IEnumerator<Scene3DHighlightEffectInfo> GetEnumerator()
        {
            for (int i = 0; i < Count; i++) yield return this[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
