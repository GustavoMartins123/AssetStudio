using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using AssetStudio.ExternalMiddleware;
using AssetStudio.ProjectStorage;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;

namespace AssetStudio.Tests
{
    public class MainWindowPureMvvmTests
    {
        private static readonly Regex AvaloniaUsingRegex = new(
            @"^\s*using\s+(?:global::)?Avalonia(?:\.[A-Za-z0-9_]+)?\s*;",
            RegexOptions.Multiline | RegexOptions.CultureInvariant);

        private static readonly Regex AxamlClickAttributeRegex = new(
            @"\bClick\s*=",
            RegexOptions.CultureInvariant);

        private static readonly Regex AxamlCompileBindingsFalseRegex = new(
            @"x:CompileBindings\s*=\s*""False""",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        private static readonly Regex AxamlRootTagRegex = new(
            @"<\s*([A-Za-z0-9_:]+)\b([^>]*)>",
            RegexOptions.CultureInvariant | RegexOptions.Singleline);

        [Fact]
        public async Task CopyStatusText_UsesTheEntireMessageAtClickTimeAndPreservesSubsequentUpdates()
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var dialogs = new RecordingDialogService { ClipboardResult = completion.Task };
            using var vm = new MainWindowViewModel(dialogService: dialogs);
            var message = "  Cena 🌐\n" + new string('界', 2048) + " — iluminação  ";
            vm.StatusText = message;
            var copy = vm.CopyStatusTextCommand.ExecuteAsync();
            Assert.Equal(message, dialogs.LastClipboardText);
            vm.StatusText = "✓";
            completion.SetResult(true);
            await copy;

            Assert.Equal("✓", vm.StatusText);
            Assert.Null(dialogs.LastError.Message);
            await vm.CopyStatusTextCommand.ExecuteAsync();
            Assert.Equal("✓", dialogs.LastClipboardText);
            Assert.Equal("✓", vm.StatusText);
            vm.StatusText = string.Empty;
            Assert.False(vm.CopyStatusTextCommand.CanExecute());
            vm.StatusText = message;
            Assert.True(vm.CopyStatusTextCommand.CanExecute());
        }

        [Fact]
        public async Task CopyStatusText_ReportsUnavailableClipboardAndWriteErrorsWithoutLosingTheMessage()
        {
            var dialogs = new RecordingDialogService { ClipboardResult = Task.FromResult(false) };
            using var vm = new MainWindowViewModel(dialogService: dialogs);
            const string message = "A → B";
            vm.StatusText = message;
            await vm.CopyStatusTextCommand.ExecuteAsync();
            Assert.Equal((vm.Localization.A11yStatusBar, vm.Localization.GetString("PerfDiag.StatusCopyUnavailable")), dialogs.LastError);
            Assert.Equal(message, vm.StatusText);

            var failure = new IOException("Clipboard write denied");
            dialogs.ClipboardResult = Task.FromException<bool>(failure);
            await vm.CopyStatusTextCommand.ExecuteAsync();
            Assert.Equal((vm.Localization.A11yStatusBar, failure.Message), dialogs.LastError);
            Assert.Equal(message, vm.StatusText);
        }

        [Fact]
        public async Task MainWindowViewModel_HeadlessCommands_ExecuteEndToEndWithFakeDialogService()
        {
            var fakeDialogs = new RecordingDialogService();
            using var vm = new MainWindowViewModel(dialogService: fakeDialogs);

            // All 9 sub-ViewModels + IDialogService + CommandHandlers are wired headlessly.
            Assert.NotNull(vm.AssetList);
            Assert.NotNull(vm.IndexingProgress);
            Assert.NotNull(vm.PreviewSession);
            Assert.NotNull(vm.MeshPreview);
            Assert.NotNull(vm.Export);
            Assert.NotNull(vm.SceneHierarchy);
            Assert.NotNull(vm.ProjectSession);
            Assert.NotNull(vm.MediaPlayback);
            Assert.NotNull(vm.Options);
            Assert.Same(fakeDialogs, vm.DialogService);
            Assert.NotNull(vm.CommandHandlers);

            var sampleRoot = Path.Combine(Path.GetTempPath(), "AssetStudioPureMvvmSample");
            var sampleBundle = Path.Combine(sampleRoot, "data.unity3d");
            var sampleExport = Path.Combine(sampleRoot, "out");
            var sampleFbx = Path.Combine(sampleExport, "hero.fbx");
            var sampleLog = Path.Combine(sampleExport, "error.log");

            fakeDialogs.OpenFilesResult = new[] { sampleBundle };
            fakeDialogs.OpenFolderResult = sampleRoot;
            fakeDialogs.SaveFileResult = sampleFbx;
            fakeDialogs.ExportOptionsResult = true;
            fakeDialogs.ProjectManagerResult = new ProjectManagerDialogResult(
                projectPath: sampleRoot,
                projectId: "p-1",
                projectName: "SampleGame");

            // File & Project commands
            await vm.LoadFileCommand.ExecuteAsync();
            Assert.Equal("Select Game File", fakeDialogs.LastFilePickerRequest?.Title);
            Assert.Contains("1 file(s)", vm.StatusText);

            await vm.LoadFolderCommand.ExecuteAsync();
            Assert.Equal(sampleRoot, vm.ProjectSession.ProjectFolderPath);
            Assert.True(vm.ProjectSession.IsLazyMode);

            await vm.LoadFolderEagerCommand.ExecuteAsync();
            Assert.False(vm.ProjectSession.IsLazyMode);

            await vm.ExtractFileCommand.ExecuteAsync();
            Assert.Contains("extract", vm.StatusText, StringComparison.OrdinalIgnoreCase);

            await vm.ExtractFolderCommand.ExecuteAsync();
            Assert.Contains("extract", vm.StatusText, StringComparison.OrdinalIgnoreCase);

            await vm.SetProjectRootCommand.ExecuteAsync();
            Assert.Contains(sampleRoot, vm.StatusText);

            await vm.ShowExportOptionsCommand.ExecuteAsync();
            Assert.Equal(1, fakeDialogs.ShowExportOptionsCalls);
            Assert.Equal("Export options updated.", vm.StatusText);

            await vm.OpenProjectManagerCommand.ExecuteAsync();
            Assert.Equal("SampleGame", vm.ProjectSession.ProjectDisplayName);

            await vm.ClearProjectCacheCommand.ExecuteAsync();
            Assert.Contains("Cleared project cache", vm.StatusText);

            // Clearing cache when no project is loaded calls ShowMessageAsync
            vm.ProjectSession.ResetSession();
            await vm.ClearProjectCacheCommand.ExecuteAsync();
            Assert.Equal("Clear project cache", fakeDialogs.LastMessage.Title);

            // Export commands
            await vm.ExportAllAssetsCommand.ExecuteAsync();
            Assert.Equal("Exporting all assets...", vm.StatusText);

            await vm.ExportModelGroupFbxCommand.ExecuteAsync();
            Assert.Contains(sampleFbx, vm.StatusText);

            fakeDialogs.SaveFileResult = sampleLog;
            await vm.ExportErrorLogCommand.ExecuteAsync();
            Assert.Contains(sampleLog, vm.StatusText);

            // Indexing commands & CanExecute transitions
            var pauseChanged = 0;
            var resumeChanged = 0;
            var stopChanged = 0;
            vm.PauseIndexingCommand.CanExecuteChanged += (_, _) => pauseChanged++;
            vm.ResumeIndexingCommand.CanExecuteChanged += (_, _) => resumeChanged++;
            vm.StopIndexingCommand.CanExecuteChanged += (_, _) => stopChanged++;

            Assert.False(vm.PauseIndexingCommand.CanExecute());
            Assert.False(vm.ResumeIndexingCommand.CanExecute());
            Assert.False(vm.StopIndexingCommand.CanExecute());

            vm.IsIndexingActive = true;
            vm.IndexingProgress.BeginIndexing(totalFiles: 10, currentFile: "level0");
            Assert.True(vm.PauseIndexingCommand.CanExecute());
            Assert.False(vm.ResumeIndexingCommand.CanExecute());
            Assert.True(vm.StopIndexingCommand.CanExecute());
            Assert.True(pauseChanged > 0);
            Assert.True(stopChanged > 0);

            vm.PauseIndexingCommand.Execute();
            Assert.Equal(IndexingStatus.Paused, vm.IndexingProgress.Status);
            Assert.False(vm.PauseIndexingCommand.CanExecute());
            Assert.True(vm.ResumeIndexingCommand.CanExecute());
            Assert.True(resumeChanged > 0);

            vm.ResumeIndexingCommand.Execute();
            Assert.Equal(IndexingStatus.Indexing, vm.IndexingProgress.Status);
            Assert.True(vm.PauseIndexingCommand.CanExecute());
            Assert.False(vm.ResumeIndexingCommand.CanExecute());

            vm.StopIndexingCommand.Execute();
            Assert.False(vm.IsIndexingActive);
            Assert.False(vm.StopIndexingCommand.CanExecute());

            // Filter Type & Asset List commands
            vm.ToggleFilterTypeCommand.Execute(ClassIDType.Texture2D);
            Assert.False(vm.AssetList.IsAllTypesSelected);
            Assert.Contains(ClassIDType.Texture2D, vm.AssetList.SelectedClassTypes);

            vm.ToggleFilterTypeCommand.Execute("Mesh");
            Assert.Contains(ClassIDType.Mesh, vm.AssetList.SelectedClassTypes);

            vm.FilterTypeAllCommand.Execute();
            Assert.True(vm.AssetList.IsAllTypesSelected);
            Assert.Empty(vm.AssetList.SelectedClassTypes);

            var classFilter = new AssetClassItem { ClassID = (int)ClassIDType.Texture2D, Name = "Texture2D", UnityVersion = "2022.3.10f1" };
            vm.AssetList.SetClassFilterOverride(classFilter);
            Assert.True(vm.AssetList.HasClassFilterOverride);
            vm.ClearClassFilterCommand.Execute();
            Assert.False(vm.AssetList.HasClassFilterOverride);

            // Asset context commands (Copy, Reveal Original, Go To Scene Hierarchy)
            var rootNode = new GameObjectNode { Name = "WorldRoot" };
            var childNode = new GameObjectNode { Name = "Hero" };
            rootNode.AddChild(childNode);
            var handle = new AssetHandle
            {
                SerializedFileName = "sharedassets0.assets",
                OriginalPath = sampleBundle,
                PathID = 77,
                Type = ClassIDType.Mesh,
                Name = "HeroMesh",
                ByteSize = 1024,
                UniqueID = "sharedassets0.assets#77"
            };
            var assetItem = new AssetItem(handle, 0) { TreeNode = childNode };
            vm.AssetList.SelectItem(assetItem);

            await vm.CopyAssetCellTextCommand.ExecuteAsync();
            Assert.Equal("HeroMesh", fakeDialogs.LastClipboardText);

            await vm.CopyAssetPathCommand.ExecuteAsync();
            Assert.Equal(sampleBundle, fakeDialogs.LastClipboardText);

            await vm.ShowOriginalFileCommand.ExecuteAsync();
            Assert.Equal(sampleBundle, fakeDialogs.LastRevealedPath);

            vm.GoToSceneHierarchyCommand.Execute();
            Assert.Same(childNode, vm.SceneHierarchy.SelectedNode);
            Assert.True(rootNode.IsExpanded);

            // Preview, TextAsset modes, Info toggle, Animation & Mesh commands
            Assert.True(vm.PreviewSession.IsInfoExpanded);
            Assert.Equal("▼", vm.PreviewSession.InfoToggleGlyph);
            vm.TogglePreviewInfoCommand.Execute();
            Assert.False(vm.PreviewSession.IsInfoExpanded);
            Assert.Equal("▲", vm.PreviewSession.InfoToggleGlyph);

            Assert.True(vm.MeshPreview.IsControlsExpanded);
            Assert.Equal("▲", vm.MeshPreview.ControlsToggleGlyph);
            vm.ToggleMeshControlsCommand.Execute();
            Assert.False(vm.MeshPreview.IsControlsExpanded);
            Assert.Equal("▼", vm.MeshPreview.ControlsToggleGlyph);

            vm.PreviewSession.ShowDialogueCards(
                assetItem,
                cards: Array.Empty<TextAssetDialogueCardViewModel>(),
                formatName: "JSON",
                parsedStringCount: 2,
                plainTextScript: "Line 1\nLine 2",
                detailsText: "Metadata details");
            Assert.True(vm.PreviewSession.HasDialoguePreview);
            Assert.True(vm.PreviewSession.IsDialogueCardsVisible);

            vm.ShowTextAssetDetailsCommand.Execute();
            Assert.Equal(TextAssetDisplayMode.Text, vm.PreviewSession.DialogueDisplayMode);
            Assert.True(vm.PreviewSession.IsDialogueDetailsVisible);
            Assert.Equal("Line 1\nLine 2", vm.PreviewSession.TextContent);

            vm.ShowTextAssetInfoCommand.Execute();
            Assert.Equal(TextAssetDisplayMode.Info, vm.PreviewSession.DialogueDisplayMode);
            Assert.Equal("Metadata details", vm.PreviewSession.TextContent);

            vm.MeshPreview.SetAnimationState(isLoaded: true, clipName: "Walk", durationSeconds: 2.0, isPlaying: true, totalFrames: 60);
            Assert.Equal("Pause", vm.MeshPreview.PlayPauseButtonText);
            vm.ToggleAnimationPlayPauseCommand.Execute();
            Assert.False(vm.MeshPreview.IsPlaying);
            Assert.Equal("Play", vm.MeshPreview.PlayPauseButtonText);

            vm.MeshPreview.Seek(1.25);
            vm.RestartAnimationCommand.Execute();
            Assert.True(vm.MeshPreview.IsPlaying);
            Assert.Equal(0.0, vm.MeshPreview.CurrentTimeSeconds);

            vm.MeshPreview.ViewPreset = MeshPreviewViewPreset.Back;
            vm.ResetMeshViewCommand.Execute();
            Assert.Equal(MeshPreviewViewPreset.Auto, vm.MeshPreview.ViewPreset);

            vm.CycleWireframeModeCommand.Execute();
            Assert.Equal(1, vm.MeshPreview.WireframeMode);
            vm.ToggleShadeModeCommand.Execute();
            Assert.Equal(1, vm.MeshPreview.ShadeMode);
            vm.ToggleNormalModeCommand.Execute();
            Assert.Equal(1, vm.MeshPreview.NormalMode);

            vm.ToggleTextureChannelCommand.Execute(PreviewChannelMask.Red);
            Assert.False(vm.PreviewSession.ShowRed);

            var materialSlot = new MeshMaterialPreviewSlot
            {
                SlotIndex = 0,
                MaterialName = "HeroMat",
                BaseColor = new global::OpenTK.Mathematics.Vector4(0.2f, 0.4f, 0.6f, 1.0f),
                CurrentColor = new global::OpenTK.Mathematics.Vector4(0.9f, 0.8f, 0.7f, 0.5f)
            };
            vm.MeshPreview.SetMaterialSlots(new[] { materialSlot });
            vm.ResetMeshMaterialColorCommand.Execute();
            Assert.Equal(0.2f, materialSlot.CurrentColor.X, 4);
            Assert.Equal(0.4f, materialSlot.CurrentColor.Y, 4);
            Assert.Equal(0.6f, materialSlot.CurrentColor.Z, 4);
            Assert.Equal(0.5f, materialSlot.CurrentColor.W, 4);

            // Media Playback commands (Audio + Video)
            vm.MediaPlayback.SelectAudio("Theme", "44100 Hz");
            Assert.True(vm.MediaPlayback.IsAudioActive);
            await vm.AudioPlayCommand.ExecuteAsync();
            Assert.True(vm.MediaPlayback.IsPlaying);
            Assert.Equal("Pause", vm.MediaPlayback.AudioPauseButtonText);

            vm.AudioPauseCommand.Execute();
            Assert.True(vm.MediaPlayback.IsPaused);
            Assert.Equal("Resume", vm.MediaPlayback.AudioPauseButtonText);

            vm.AudioStopCommand.Execute();
            Assert.Equal(MediaPlaybackState.Stopped, vm.MediaPlayback.PlaybackState);

            vm.MediaPlayback.SelectVideo("Intro", "1920x1080");
            Assert.True(vm.MediaPlayback.IsVideoActive);
            await vm.VideoPlayPauseCommand.ExecuteAsync();
            Assert.True(vm.MediaPlayback.IsPlaying);
            Assert.Equal("Pause", vm.MediaPlayback.VideoPlayButtonText);

            await vm.VideoPlayPauseCommand.ExecuteAsync();
            Assert.True(vm.MediaPlayback.IsPaused);
            Assert.Equal("Play", vm.MediaPlayback.VideoPlayButtonText);

            await vm.VideoStopCommand.ExecuteAsync();
            Assert.Equal(MediaPlaybackState.Stopped, vm.MediaPlayback.PlaybackState);

            await vm.VideoExportCommand.ExecuteAsync();
            Assert.Contains(sampleRoot, vm.StatusText);
        }

        [Fact]
        public async Task MainWindowViewModel_DefaultHeadlessConstructorAndCommandHandlerOverrides_WorkCleanly()
        {
            using var vm = new MainWindowViewModel();
            Assert.NotNull(vm.DialogService);

            // Default NoOpDialogService never throws.
            await vm.LoadFileCommand.ExecuteAsync();
            await vm.LoadFolderCommand.ExecuteAsync();
            await vm.ShowExportOptionsCommand.ExecuteAsync();
            await vm.ClearProjectCacheCommand.ExecuteAsync();

            var rotatedLeft = 0;
            var rotatedRight = 0;
            var rotatedUp = 0;
            var rotatedDown = 0;
            var customLoadCalled = 0;
            vm.CommandHandlers.RotateMeshLeft = () => rotatedLeft++;
            vm.CommandHandlers.RotateMeshRight = () => rotatedRight++;
            vm.CommandHandlers.RotateMeshUp = () => rotatedUp++;
            vm.CommandHandlers.RotateMeshDown = () => rotatedDown++;
            vm.CommandHandlers.LoadFileAsync = () =>
            {
                customLoadCalled++;
                return Task.CompletedTask;
            };

            vm.RotateMeshLeftCommand.Execute();
            vm.RotateMeshRightCommand.Execute();
            vm.RotateMeshUpCommand.Execute();
            vm.RotateMeshDownCommand.Execute();
            await vm.LoadFileCommand.ExecuteAsync();

            Assert.Equal(1, rotatedLeft);
            Assert.Equal(1, rotatedRight);
            Assert.Equal(1, rotatedUp);
            Assert.Equal(1, rotatedDown);
            Assert.Equal(1, customLoadCalled);
        }

        [Fact]
        public void AllWindowOptions_SyncWithMainWindowViewModel()
        {
            using var vm = new MainWindowViewModel();

            var settings = new AppSettings
            {
                DisplayAll = true,
                EnablePreview = false,
                DisplayInfo = false,
                UseDiskDecompressionCache = false,
                ShowErrorMessage = true,
                SpecifyUnityVersion = "2022.3.48f1",
                SelectedTheme = "Dark"
            };

            vm.Options.LoadFromSettings(settings);

            Assert.True(vm.Options.DisplayAll);
            Assert.False(vm.Options.EnablePreview);
            Assert.False(vm.PreviewSession.IsPreviewEnabled);
            Assert.False(vm.Options.DisplayInfo);
            Assert.False(vm.PreviewSession.IsDisplayInfoEnabled);
            Assert.False(vm.Options.UseDiskDecompressionCache);
            Assert.True(vm.Options.ShowErrorMessage);
            Assert.Equal("2022.3.48f1", vm.Options.SpecifyUnityVersion);
            Assert.Equal("2022.3.48f1", vm.SpecifyUnityVersion);
            Assert.Equal(AppThemePreference.Dark, vm.Options.SelectedTheme);
            Assert.True(vm.Options.IsThemeDark);
            Assert.False(vm.Options.IsThemeLight);
            Assert.False(vm.Options.IsThemeDefault);

            // Bidirectional UnityVersion sync & PreviewSession toggle sync
            var changedProps = new List<string?>();
            vm.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

            vm.SpecifyUnityVersion = "2023.2.1f1";
            Assert.Equal("2023.2.1f1", vm.Options.SpecifyUnityVersion);
            Assert.Contains(nameof(MainWindowViewModel.SpecifyUnityVersion), changedProps);

            vm.Options.EnablePreview = true;
            vm.Options.DisplayInfo = true;
            Assert.True(vm.PreviewSession.IsPreviewEnabled);
            Assert.True(vm.PreviewSession.IsDisplayInfoEnabled);

            // Theme radio commands are mutually exclusive
            vm.Options.SetThemeLightCommand.Execute();
            Assert.True(vm.Options.IsThemeLight);
            Assert.False(vm.Options.IsThemeDark);
            Assert.False(vm.Options.IsThemeDefault);

            vm.Options.SetThemeDefaultCommand.Execute();
            Assert.True(vm.Options.IsThemeDefault);
            Assert.False(vm.Options.IsThemeLight);
            Assert.False(vm.Options.IsThemeDark);

            // Round-trip back to settings
            var saved = new AppSettings();
            vm.Options.ApplyToSettings(saved);
            Assert.Equal(vm.Options.DisplayAll, saved.DisplayAll);
            Assert.Equal(vm.Options.EnablePreview, saved.EnablePreview);
            Assert.Equal(vm.Options.DisplayInfo, saved.DisplayInfo);
            Assert.Equal(vm.Options.UseDiskDecompressionCache, saved.UseDiskDecompressionCache);
            Assert.Equal(vm.Options.ShowErrorMessage, saved.ShowErrorMessage);
            Assert.Equal("2023.2.1f1", saved.SpecifyUnityVersion);
            Assert.Equal("Default", saved.SelectedTheme);

            // ResetSession preserves user Options and re-applies Preview/DisplayInfo flags to PreviewSession
            vm.Options.EnablePreview = false;
            vm.Options.DisplayInfo = false;
            vm.ResetSession();
            Assert.False(vm.Options.EnablePreview);
            Assert.False(vm.PreviewSession.IsPreviewEnabled);
            Assert.False(vm.Options.DisplayInfo);
            Assert.False(vm.PreviewSession.IsDisplayInfoEnabled);
        }

        [Fact]
        public void AllViewModels_HaveZeroAvaloniaImports()
        {
            var repoRoot = LocateRepositoryRoot();
            var viewModelsDir = Path.Combine(repoRoot, "AssetStudio.Avalonia", "ViewModels");
            Assert.True(Directory.Exists(viewModelsDir), $"ViewModels directory not found: {viewModelsDir}");

            var csFiles = Directory.GetFiles(viewModelsDir, "*.cs", SearchOption.AllDirectories)
                .Where(static path => !IsBuildOutputPath(path))
                .ToArray();
            Assert.NotEmpty(csFiles);

            var violations = new List<string>();
            foreach (var file in csFiles)
            {
                var content = File.ReadAllText(file);
                if (AvaloniaUsingRegex.IsMatch(content))
                {
                    violations.Add(Path.GetRelativePath(repoRoot, file));
                }
            }

            Assert.Empty(violations);

            // Also verify via reflection that no type in AssetStudio.Avalonia.ViewModels exposes Avalonia UI types.
            var vmTypes = typeof(MainWindowViewModel).Assembly
                .GetTypes()
                .Where(t => string.Equals(t.Namespace, "AssetStudio.Avalonia.ViewModels", StringComparison.Ordinal))
                .ToArray();
            Assert.NotEmpty(vmTypes);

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

        [Fact]
        public void AllPureServices_HaveZeroAvaloniaImports()
        {
            var repoRoot = LocateRepositoryRoot();
            var servicesDir = Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services");
            Assert.True(Directory.Exists(servicesDir), $"Services directory not found: {servicesDir}");

            var csFiles = Directory.GetFiles(servicesDir, "*.cs", SearchOption.AllDirectories)
                .Where(static path => !IsBuildOutputPath(path))
                .ToArray();
            Assert.NotEmpty(csFiles);

            var violations = new List<string>();
            foreach (var file in csFiles)
            {
                if (string.Equals(Path.GetFileName(file), "AvaloniaDialogService.cs", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var content = File.ReadAllText(file);
                if (AvaloniaUsingRegex.IsMatch(content))
                {
                    violations.Add(Path.GetRelativePath(repoRoot, file));
                }
            }

            Assert.Empty(violations);
        }

        [Fact]
        public void AllViewModels_CompiledTypesAndIl_HaveZeroAvaloniaOrMainWindowReferences()
        {
            var assemblyPath = Path.Combine(AppContext.BaseDirectory, "AssetStudio.Avalonia.dll");
            Assert.True(File.Exists(assemblyPath), $"Compiled assembly not found: '{assemblyPath}'.");

            using var assembly = AssemblyDefinition.ReadAssembly(assemblyPath, new ReaderParameters { ReadSymbols = false });
            var inspectedTypes = 0;
            var violations = new List<string>();

            foreach (var topType in assembly.MainModule.Types)
            {
                if (!IsInNamespaceOrChild(topType.Namespace, "AssetStudio.Avalonia.ViewModels"))
                {
                    continue;
                }

                foreach (var type in EnumerateTypeAndNestedTypes(topType))
                {
                    inspectedTypes++;
                    foreach (var reference in CollectCompiledTypeReferences(type))
                    {
                        if (IsAvaloniaTypeFullName(reference))
                        {
                            violations.Add($"{type.FullName} -> {reference} (forbidden Avalonia reference)");
                            break;
                        }

                        if (IsMainWindowTypeFullName(reference))
                        {
                            violations.Add($"{type.FullName} -> {reference} (forbidden MainWindow reference)");
                            break;
                        }
                    }
                }
            }

            Assert.True(inspectedTypes >= 20, $"Expected at least 20 compiled ViewModel types, inspected {inspectedTypes}.");
            Assert.True(
                violations.Count == 0,
                $"ViewModel compiled metadata/IL must not reference Avalonia or MainWindow:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
        }

        [Fact]
        public void AllPureServicesAndPresentation_CompiledTypesAndIl_HaveZeroForbiddenUiOrMainWindowReferences()
        {
            var assemblyPath = Path.Combine(AppContext.BaseDirectory, "AssetStudio.Avalonia.dll");
            Assert.True(File.Exists(assemblyPath), $"Compiled assembly not found: '{assemblyPath}'.");

            var allowedAvaloniaServiceRoots = new HashSet<string>(StringComparer.Ordinal)
            {
                "AssetStudio.Avalonia.Services.AvaloniaDialogService"
            };
            var matchedAllowlistRoots = new HashSet<string>(StringComparer.Ordinal);

            using var assembly = AssemblyDefinition.ReadAssembly(assemblyPath, new ReaderParameters { ReadSymbols = false });
            var serviceTypesInspected = 0;
            var presentationTypesInspected = 0;
            var violations = new List<string>();

            foreach (var topType in assembly.MainModule.Types)
            {
                var inServices = IsInNamespaceOrChild(topType.Namespace, "AssetStudio.Avalonia.Services");
                var inPresentation = IsInNamespaceOrChild(topType.Namespace, "AssetStudio.Avalonia.Presentation");
                if (!inServices && !inPresentation)
                {
                    continue;
                }

                foreach (var type in EnumerateTypeAndNestedTypes(topType))
                {
                    if (inServices)
                    {
                        serviceTypesInspected++;
                    }
                    else
                    {
                        presentationTypesInspected++;
                    }

                    foreach (var reference in CollectCompiledTypeReferences(type))
                    {
                        if (IsMainWindowTypeFullName(reference))
                        {
                            violations.Add($"{type.FullName} -> {reference} (forbidden MainWindow reference)");
                            break;
                        }

                        if (inServices && IsAvaloniaTypeFullName(reference))
                        {
                            if (allowedAvaloniaServiceRoots.Contains(topType.FullName))
                            {
                                matchedAllowlistRoots.Add(topType.FullName);
                            }
                            else
                            {
                                violations.Add($"{type.FullName} -> {reference} (forbidden Avalonia reference in Services)");
                                break;
                            }
                        }
                    }
                }
            }

            Assert.True(serviceTypesInspected >= 50, $"Expected at least 50 compiled Service types, inspected {serviceTypesInspected}.");
            Assert.True(presentationTypesInspected >= 1, $"Expected compiled Presentation types, inspected {presentationTypesInspected}.");
            Assert.True(
                violations.Count == 0,
                $"Services/Presentation compiled metadata/IL violated UI isolation:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");

            var staleAllowlistEntries = allowedAvaloniaServiceRoots
                .Except(matchedAllowlistRoots, StringComparer.Ordinal)
                .OrderBy(static x => x, StringComparer.Ordinal)
                .ToArray();
            Assert.True(
                staleAllowlistEntries.Length == 0,
                $"Stale Avalonia service allowlist entries (no longer reference Avalonia): {string.Join(", ", staleAllowlistEntries)}");
        }

        [Fact]
        public void AllWindowAxamlFiles_UseCompiledBindingsAndZeroClickHandlers()
        {
            var repoRoot = LocateRepositoryRoot();
            var appDir = Path.Combine(repoRoot, "AssetStudio.Avalonia");
            var allAxamlFiles = Directory.GetFiles(appDir, "*.axaml", SearchOption.AllDirectories)
                .Where(static path => !IsBuildOutputPath(path))
                .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            Assert.True(allAxamlFiles.Length >= 25, $"Expected at least 25 AXAML files under {appDir}, found {allAxamlFiles.Length}.");

            var clickViolations = new List<string>();
            var compileBindingsDisabledViolations = new List<string>();
            var missingCompileBindingsViolations = new List<string>();
            var missingDataTypeViolations = new List<string>();
            var inspectedRelativePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var viewCount = 0;

            foreach (var fullPath in allAxamlFiles)
            {
                var relativePath = Path.GetRelativePath(appDir, fullPath).Replace('\\', '/');
                inspectedRelativePaths.Add(relativePath);

                var content = File.ReadAllText(fullPath);

                if (AxamlClickAttributeRegex.IsMatch(content))
                {
                    clickViolations.Add(relativePath);
                }

                if (AxamlCompileBindingsFalseRegex.IsMatch(content))
                {
                    compileBindingsDisabledViolations.Add(relativePath);
                }

                var rootMatch = AxamlRootTagRegex.Match(content);
                Assert.True(rootMatch.Success, $"Unable to detect root XAML element in '{relativePath}'.");

                var rootTag = rootMatch.Groups[1].Value;
                var rootAttributes = rootMatch.Groups[2].Value;
                var localTag = rootTag.Contains(':', StringComparison.Ordinal)
                    ? rootTag[(rootTag.IndexOf(':') + 1)..]
                    : rootTag;

                if (string.Equals(localTag, "Window", StringComparison.Ordinal)
                    || string.Equals(localTag, "UserControl", StringComparison.Ordinal))
                {
                    viewCount++;
                    if (!rootAttributes.Contains("x:CompileBindings=\"True\"", StringComparison.Ordinal))
                    {
                        missingCompileBindingsViolations.Add(relativePath);
                    }

                    if (!rootAttributes.Contains("x:DataType=", StringComparison.Ordinal))
                    {
                        missingDataTypeViolations.Add(relativePath);
                    }
                }
            }

            Assert.True(viewCount >= 25, $"Expected at least 25 Window/UserControl AXAML files, found {viewCount}.");
            Assert.Contains("MainWindow.axaml", inspectedRelativePaths);
            Assert.Contains("CommandPaletteWindow.axaml", inspectedRelativePaths);
            Assert.Contains("ExternalMiddlewareWindow.axaml", inspectedRelativePaths);
            Assert.Contains("ObjectExportDialog.axaml", inspectedRelativePaths);
            Assert.Contains("Controls/MaterialEditorPanel.axaml", inspectedRelativePaths);
            Assert.Contains("Controls/MeshEditorPanel.axaml", inspectedRelativePaths);
            Assert.Contains("Controls/MonoBehaviourEditorPanel.axaml", inspectedRelativePaths);
            Assert.Contains("Controls/Texture2DEditorPanel.axaml", inspectedRelativePaths);

            Assert.True(
                clickViolations.Count == 0,
                $"AXAML files must not contain Click= attributes: {string.Join(", ", clickViolations)}");
            Assert.True(
                compileBindingsDisabledViolations.Count == 0,
                $"AXAML files must not disable compiled bindings: {string.Join(", ", compileBindingsDisabledViolations)}");
            Assert.True(
                missingCompileBindingsViolations.Count == 0,
                $"Window/UserControl AXAML files missing x:CompileBindings=\"True\": {string.Join(", ", missingCompileBindingsViolations)}");
            Assert.True(
                missingDataTypeViolations.Count == 0,
                $"Window/UserControl AXAML files missing x:DataType: {string.Join(", ", missingDataTypeViolations)}");
        }

        [Fact]
        public void CommandPaletteViewModel_RowBookmarkAndDeleteFilterCommands_WorkHeadlesslyAndRequestSearchFocus()
        {
            var asset = new CommandPaletteAssetDescriptor
            {
                UniqueId = "sharedassets0.assets#101",
                Name = "HeroDiffuse",
                TypeName = "Texture2D",
                AssetType = ClassIDType.Texture2D,
                SourceFile = "sharedassets0.assets",
                PathId = 101
            };
            var command = new CommandPaletteCommandDescriptor
            {
                Id = "cmd.export",
                Title = "Export All",
                Category = "Export"
            };
            var savedFilter = new SavedFilterQueryEntry
            {
                Id = "flt-1",
                Name = "Textures Only",
                QueryText = "type:Texture2D"
            };

            var vm = new CommandPaletteViewModel(
                commands: new[] { command },
                assets: new[] { asset },
                savedFilters: new[] { savedFilter });

            int focusRequests = 0;
            vm.RequestFocusSearchBox += () => focusRequests++;

            var assetRow = vm.Results.Single(r => r.AssetDescriptor?.UniqueId == asset.UniqueId);
            Assert.NotNull(assetRow.ToggleBookmarkCommand);
            Assert.True(assetRow.ToggleBookmarkCommand!.CanExecute());
            Assert.False(assetRow.IsBookmarked);
            Assert.True(vm.ToggleItemBookmarkCommand.CanExecute(assetRow));

            var commandRow = vm.Results.Single(r => r.Kind == CommandPaletteItemKind.Command);
            Assert.False(vm.ToggleItemBookmarkCommand.CanExecute(commandRow));
            Assert.False(vm.DeleteSavedFilterItemCommand.CanExecute(commandRow));

            // Row inline bookmark toggle adds favorite and requests search box focus.
            assetRow.ToggleBookmarkCommand.Execute();
            Assert.Equal(1, focusRequests);
            Assert.Contains("Added favorite: HeroDiffuse", vm.StatusText);

            var favRow = vm.Results.Single(r => r.AssetDescriptor?.UniqueId == asset.UniqueId);
            Assert.True(favRow.IsBookmarked);
            Assert.NotNull(favRow.ToggleBookmarkCommand);
            favRow.ToggleBookmarkCommand!.Execute();
            Assert.Equal(2, focusRequests);
            Assert.Contains("Removed favorite: HeroDiffuse", vm.StatusText);

            // Row inline saved-filter delete removes filter and requests search box focus.
            var filterRow = vm.Results.Single(r => r.Kind == CommandPaletteItemKind.SavedFilter);
            Assert.NotNull(filterRow.DeleteSavedFilterCommand);
            Assert.True(filterRow.DeleteSavedFilterCommand!.CanExecute());
            Assert.True(vm.DeleteSavedFilterItemCommand.CanExecute(filterRow));
            filterRow.DeleteSavedFilterCommand.Execute();

            Assert.Equal(3, focusRequests);
            Assert.Contains("Deleted saved filter: Textures Only", vm.StatusText);
            Assert.DoesNotContain(vm.Results, r => r.Kind == CommandPaletteItemKind.SavedFilter);
        }

        [Fact]
        public async Task MaterialEditorViewModel_TexturePickerReplaceImageAndJsonCommands_WorkHeadlessly()
        {
            var tempDir = Directory.CreateTempSubdirectory("assetstudio-mvvm-mat-");
            try
            {
                var choiceA = new MaterialTextureChoice("TexA", 0, 1001, SourceFileLabel: "sharedassets0.assets");
                var choiceB = new MaterialTextureChoice("TexB", 0, 2002, SourceFileLabel: "sharedassets0.assets");
                var snapshot = new MaterialEditorSnapshot(
                    MaterialName: "HeroMaterial",
                    PathId: 500,
                    Colors: new[] { new KeyValuePair<string, Color>("_Color", new Color(1f, 1f, 1f, 1f)) },
                    Floats: new[] { new KeyValuePair<string, float>("_Metallic", 0.2f) },
                    Ints: Array.Empty<KeyValuePair<string, int>>(),
                    Textures: new[]
                    {
                        new MaterialEditorTextureSnapshot("_MainTex", 0, 1001, new Vector2(1f, 1f), Vector2.Zero),
                        new MaterialEditorTextureSnapshot("_BumpMap", 0, 0, new Vector2(1f, 1f), Vector2.Zero)
                    },
                    ValidKeywords: Array.Empty<string>(),
                    ShaderFileId: 0,
                    ShaderPathId: 0,
                    CustomRenderQueue: 2000,
                    EnableInstancingVariants: false,
                    DoubleSidedGI: false);

                var vm = new MaterialEditorViewModel(snapshot, new[] { choiceA, choiceB });
                var mainSlot = vm.Textures.Single(t => t.PropertyName == "_MainTex");
                var emptySlot = vm.Textures.Single(t => t.PropertyName == "_BumpMap");

                // 1. SelectTextureChoiceCommand replaces Click= on inline picker choices.
                mainSlot.ToggleTexturePickerCommand.Execute();
                Assert.True(mainSlot.IsTexturePickerOpen);
                Assert.True(mainSlot.SelectTextureChoiceCommand.CanExecute(choiceB));
                mainSlot.SelectTextureChoiceCommand.Execute(choiceB);
                Assert.False(mainSlot.IsTexturePickerOpen);
                Assert.Equal(2002, mainSlot.CurrentPathId);
                Assert.Equal("TexB", mainSlot.ResolvedTextureName);

                // 2. ReplaceSlotImageCommand respects CanReplaceLocalImage and stages decoded replacement.
                Assert.True(vm.ReplaceSlotImageCommand.CanExecute(mainSlot));
                Assert.False(vm.ReplaceSlotImageCommand.CanExecute(emptySlot));

                var fakeImagePath = Path.Combine(tempDir.FullName, "albedo.png");
                await File.WriteAllBytesAsync(fakeImagePath, new byte[] { 0x89, 0x50, 0x4E, 0x47 });

                var errors = new List<(string Title, string Message)>();
                vm.PickReplacementImageFileAsync = _ => Task.FromResult<string?>(fakeImagePath);
                vm.DecodeReplacementImageAsync = _ => Task.FromResult<(byte[]? ThumbnailPng, int Width, int Height)?>(
                    (new byte[] { 1, 2, 3 }, 512, 256));
                vm.ShowErrorAsync = (title, message) =>
                {
                    errors.Add((title, message));
                    return Task.CompletedTask;
                };

                await vm.ReplaceSlotImageCommand.ExecuteAsync(mainSlot);
                Assert.True(mainSlot.HasLocalReplacementImage);
                Assert.Equal(512, mainSlot.LocalReplacementWidth);
                Assert.Equal(256, mainSlot.LocalReplacementHeight);
                Assert.Contains("albedo.png", vm.StatusText);
                Assert.Empty(errors);

                // Decode failure reports error cleanly without throwing.
                vm.DecodeReplacementImageAsync = _ => Task.FromResult<(byte[]? ThumbnailPng, int Width, int Height)?>(null);
                await vm.ReplaceSlotImageCommand.ExecuteAsync(mainSlot);
                Assert.Single(errors);
                Assert.Equal("Replace Slot Image", errors[0].Title);

                // 3. ExportJsonCommand writes patch JSON when changes exist; ImportJsonCommand applies it back.
                var exportJsonPath = Path.Combine(tempDir.FullName, "hero_patch.json");
                string? suggestedExportName = null;
                vm.PickExportJsonFileAsync = (_, suggested) =>
                {
                    suggestedExportName = suggested;
                    return Task.FromResult<string?>(exportJsonPath);
                };

                Assert.True(vm.ExportJsonCommand.CanExecute());
                await vm.ExportJsonCommand.ExecuteAsync();
                Assert.Equal("HeroMaterial_patch.json", suggestedExportName);
                Assert.True(File.Exists(exportJsonPath));

                vm.ResetAllCommand.Execute();
                Assert.False(vm.ExportJsonCommand.CanExecute());
                mainSlot = vm.Textures.Single(t => t.PropertyName == "_MainTex");
                Assert.Equal(1001, mainSlot.CurrentPathId);

                vm.PickImportJsonFileAsync = _ => Task.FromResult<string?>(exportJsonPath);
                await vm.ImportJsonCommand.ExecuteAsync();
                Assert.Equal(2002, mainSlot.CurrentPathId);
                Assert.True(vm.CanExportJson);

                // Malformed JSON reports error through ShowErrorAsync.
                var brokenJsonPath = Path.Combine(tempDir.FullName, "broken.json");
                await File.WriteAllTextAsync(brokenJsonPath, "{ not valid json");
                vm.PickImportJsonFileAsync = _ => Task.FromResult<string?>(brokenJsonPath);
                await vm.ImportJsonCommand.ExecuteAsync();
                Assert.Equal(2, errors.Count);
                Assert.Equal("Import Material Patch JSON", errors[1].Title);
            }
            finally
            {
                tempDir.Delete(recursive: true);
            }
        }

        [Fact]
        public async Task MeshEditorViewModel_ChooseReplacementMeshCommand_LoadsSpecAndCapturesValidationErrors()
        {
            var tempDir = Directory.CreateTempSubdirectory("assetstudio-mvvm-mesh-");
            try
            {
                var meshPath = Path.Combine(tempDir.FullName, "replacement.glb");
                await File.WriteAllBytesAsync(meshPath, new byte[] { 0x67, 0x6C, 0x54, 0x46 });

                var vm = new MeshEditorViewModel("CrateMesh", 701, 24, 12, 1);
                var expectedSpec = new MeshReplacementSpec
                {
                    Name = "ImportedMesh",
                    VertexCount = 48,
                    Positions = new float[48 * 3],
                    Indices = new uint[24 * 3],
                    SubMeshes = new[] { new SubMeshReplacementSpec(0u, 72u, 0u, 48u, Vector3.Zero, Vector3.One) },
                    LocalAabbCenter = Vector3.Zero,
                    LocalAabbExtent = Vector3.One
                };

                string? capturedTitle = null;
                vm.PickReplacementMeshFileAsync = title =>
                {
                    capturedTitle = title;
                    return Task.FromResult<string?>(meshPath);
                };
                vm.LoadReplacementMeshAsync = _ => Task.FromResult(expectedSpec);

                await vm.ChooseReplacementMeshCommand.ExecuteAsync();
                Assert.Contains("CrateMesh", capturedTitle);
                Assert.True(vm.HasReplacementMesh);
                Assert.Same(expectedSpec, vm.ReplacementSpec);
                Assert.Equal(48, vm.ReplacementVertexCount);
                Assert.Equal(24, vm.ReplacementTriangleCount);
                Assert.True(vm.CanSave);
                Assert.False(vm.HasValidationError);

                // Loader exception surfaces as ValidationError and disables CanSave.
                vm.LoadReplacementMeshAsync = _ => Task.FromException<MeshReplacementSpec>(new InvalidDataException("Invalid glTF payload"));
                await vm.ChooseReplacementMeshCommand.ExecuteAsync();
                Assert.True(vm.HasValidationError);
                Assert.Equal("Invalid glTF payload", vm.ValidationError);
                Assert.False(vm.CanSave);
            }
            finally
            {
                tempDir.Delete(recursive: true);
            }
        }

        [Fact]
        public async Task MonoBehaviourEditorViewModel_ImportAndExportJsonCommands_ApplyPatchesReportUnmatchedAndWriteJson()
        {
            var tempDir = Directory.CreateTempSubdirectory("assetstudio-mvvm-mb-");
            try
            {
                var extraction = new MonoBehaviourFieldExtractionResult(
                    Fields: new[]
                    {
                        new MonoBehaviourExtractedField("m_Speed", "float", "1.5", IsBool: false),
                        new MonoBehaviourExtractedField("m_Enabled", "bool", "true", IsBool: true)
                    },
                    SkippedUnsupportedCount: 0,
                    WasTruncated: false);

                var vm = new MonoBehaviourEditorViewModel("PlayerConfig", "PlayerConfig", 88L, extraction);
                Assert.False(vm.ExportJsonCommand.CanExecute());

                var patchPath = Path.Combine(tempDir.FullName, "patch.json");
                await File.WriteAllTextAsync(patchPath, "{\"m_Speed\": 4.25, \"m_UnknownField\": 99}");

                var messages = new List<(string Title, string Message)>();
                vm.PickImportPatchFileAsync = _ => Task.FromResult<string?>(patchPath);
                vm.ShowMessageAsync = (title, message) =>
                {
                    messages.Add((title, message));
                    return Task.CompletedTask;
                };

                await vm.ImportJsonCommand.ExecuteAsync();
                Assert.Equal(1, vm.PendingChangeCount);
                Assert.Equal("4.25", vm.Fields[0].CurrentValueText);
                Assert.True(vm.ExportJsonCommand.CanExecute());
                Assert.Single(messages);
                Assert.Equal("Import MonoBehaviour Patch", messages[0].Title);
                Assert.Contains("m_UnknownField", messages[0].Message);

                var exportPath = Path.Combine(tempDir.FullName, "exported_patch.json");
                string? suggestedExportName = null;
                vm.PickExportJsonFileAsync = (_, suggested) =>
                {
                    suggestedExportName = suggested;
                    return Task.FromResult<string?>(exportPath);
                };

                await vm.ExportJsonCommand.ExecuteAsync();
                Assert.Equal("PlayerConfig_patch.json", suggestedExportName);
                Assert.True(File.Exists(exportPath));
                using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(exportPath));
                Assert.Equal(4.25d, doc.RootElement.GetProperty("m_Speed").GetDouble(), 4);
            }
            finally
            {
                tempDir.Delete(recursive: true);
            }
        }

        [Fact]
        public async Task Texture2DEditorViewModel_ChooseReplacementImageCommand_StagesImageAndReportsDecodeErrors()
        {
            var tempDir = Directory.CreateTempSubdirectory("assetstudio-mvvm-tex-");
            try
            {
                var imagePath = Path.Combine(tempDir.FullName, "replacement.png");
                await File.WriteAllBytesAsync(imagePath, new byte[] { 0x89, 0x50, 0x4E, 0x47 });

                var vm = new Texture2DEditorViewModel("HeroTex", 44L, 512, 512, "RGBA32");
                var errors = new List<(string Title, string Message)>();
                vm.PickReplacementImageFileAsync = _ => Task.FromResult<string?>(imagePath);
                vm.DecodeReplacementImageAsync = _ => Task.FromResult<(byte[]? ThumbnailPng, int Width, int Height)?>(
                    (new byte[] { 9, 8, 7 }, 1024, 512));
                vm.ShowErrorAsync = (title, message) =>
                {
                    errors.Add((title, message));
                    return Task.CompletedTask;
                };

                await vm.ChooseReplacementImageCommand.ExecuteAsync();
                Assert.True(vm.HasReplacementImage);
                Assert.Equal(1024, vm.ReplacementWidth);
                Assert.Equal(512, vm.ReplacementHeight);
                Assert.True(vm.CanSave);
                Assert.Empty(errors);

                // Decode failure reports cleanly via ShowErrorAsync.
                vm.DecodeReplacementImageAsync = _ => Task.FromResult<(byte[]? ThumbnailPng, int Width, int Height)?>(null);
                await vm.ChooseReplacementImageCommand.ExecuteAsync();
                Assert.Single(errors);
                Assert.Equal("Choose Replacement Image", errors[0].Title);
                Assert.Contains("Could not decode image", vm.StatusText);
            }
            finally
            {
                tempDir.Delete(recursive: true);
            }
        }

        [Fact]
        public async Task ExternalMiddlewareViewModel_AudioAndVideoTransportCommands_RespectCapabilitiesLoadingAndCallbacks()
        {
            var tempDir = Directory.CreateTempSubdirectory("assetstudio-mvvm-ext-");
            try
            {
                // Minimal valid MP4 header + minimal valid PCM16 WAV (.wem) so scanner detects both audio and video.
                var mp4Path = Path.Combine(tempDir.FullName, "clip.mp4");
                await File.WriteAllBytesAsync(mp4Path, new byte[]
                {
                    0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p',
                    (byte)'i', (byte)'s', (byte)'o', (byte)'m', 0x00, 0x00, 0x02, 0x00,
                    (byte)'i', (byte)'s', (byte)'o', (byte)'m', (byte)'m', (byte)'p', (byte)'4', (byte)'1'
                });

                var wemPath = Path.Combine(tempDir.FullName, "sfx.wem");
                var wavBytes = AssetStudio.ExternalMiddleware.Wwise.WwiseWemParser.BuildPcm16Wav(new short[] { 0, 1000, -1000, 0 }, 48000, 1);
                await File.WriteAllBytesAsync(wemPath, wavBytes);

                using var vm = new ExternalMiddlewareViewModel(initialRootDirectory: tempDir.FullName);

                // Initially disabled until a playable resource/stream is selected.
                Assert.False(vm.AudioPlayPauseCommand.CanExecute());
                Assert.False(vm.AudioStopCommand.CanExecute());
                Assert.False(vm.VideoPlayPauseCommand.CanExecute());
                Assert.False(vm.VideoStopCommand.CanExecute());
                Assert.False(vm.VideoPrepareCommand.CanExecute());

                await vm.ScanAsync();
                Assert.Equal(2, vm.FilteredResources.Count);

                // Audio transport commands on decodable WEM stream.
                vm.SelectedResource = vm.FilteredResources.Single(r => r.DisplayName == "sfx");
                Assert.True(vm.CanPlaySelectedStream);
                Assert.True(vm.AudioPlayPauseCommand.CanExecute());
                Assert.True(vm.AudioStopCommand.CanExecute());

                vm.IsAudioLoading = true;
                Assert.False(vm.AudioPlayPauseCommand.CanExecute());
                Assert.False(vm.AudioStopCommand.CanExecute());
                vm.IsAudioLoading = false;
                Assert.True(vm.AudioPlayPauseCommand.CanExecute());

                int audioPlayCalls = 0;
                int audioStopCalls = 0;
                vm.ToggleAudioPlayPauseAsync = () =>
                {
                    audioPlayCalls++;
                    vm.UpdateAudioPlaybackState(isPlaying: true, isPaused: false, 0.5, 1.0);
                    return Task.CompletedTask;
                };
                vm.StopAudioPlayback = () =>
                {
                    audioStopCalls++;
                    vm.ResetAudioPlaybackState();
                };

                await vm.AudioPlayPauseCommand.ExecuteAsync();
                Assert.Equal(1, audioPlayCalls);
                Assert.True(vm.IsAudioPlaying);
                Assert.Equal("Pause", vm.AudioPlayPauseButtonLabel);

                vm.AudioStopCommand.Execute();
                Assert.Equal(1, audioStopCalls);
                Assert.False(vm.IsAudioPlaying);
                Assert.Equal("Play", vm.AudioPlayPauseButtonLabel);

                // Audio error capture updates StatusText without escaping unhandled.
                vm.ToggleAudioPlayPauseAsync = () => Task.FromException(new InvalidOperationException("audio backend unavailable"));
                await vm.AudioPlayPauseCommand.ExecuteAsync();
                Assert.Contains("Audio preview error: audio backend unavailable", vm.StatusText);

                // Video transport commands on MP4 container.
                vm.SelectedResource = vm.FilteredResources.Single(r => r.DisplayName == "clip");
                Assert.True(vm.CanPreviewVideo);
                Assert.True(vm.VideoPlayPauseCommand.CanExecute());
                Assert.True(vm.VideoStopCommand.CanExecute());
                Assert.True(vm.VideoPrepareCommand.CanExecute());

                vm.IsVideoLoading = true;
                Assert.False(vm.VideoPlayPauseCommand.CanExecute());
                Assert.False(vm.VideoStopCommand.CanExecute());
                Assert.False(vm.VideoPrepareCommand.CanExecute());
                vm.IsVideoLoading = false;

                int videoPlayCalls = 0;
                int videoStopCalls = 0;
                int videoPrepareCalls = 0;
                vm.ToggleVideoPlayPauseAsync = () =>
                {
                    videoPlayCalls++;
                    vm.UpdateVideoPlaybackState(isPlaying: true, isPaused: false, 0.25, 2.0);
                    return Task.CompletedTask;
                };
                vm.StopVideoPlayback = () =>
                {
                    videoStopCalls++;
                    vm.ResetVideoPlaybackState(clearActivePath: false);
                };
                vm.PrepareVideoPreviewInteractiveAsync = () =>
                {
                    videoPrepareCalls++;
                    return Task.CompletedTask;
                };

                await vm.VideoPrepareCommand.ExecuteAsync();
                Assert.Equal(1, videoPrepareCalls);

                await vm.VideoPlayPauseCommand.ExecuteAsync();
                Assert.Equal(1, videoPlayCalls);
                Assert.True(vm.IsVideoPlaying);

                vm.VideoStopCommand.Execute();
                Assert.Equal(1, videoStopCalls);
                Assert.False(vm.IsVideoPlaying);

                vm.PrepareVideoPreviewInteractiveAsync = () => Task.FromException(new InvalidOperationException("demux failed"));
                await vm.VideoPrepareCommand.ExecuteAsync();
                Assert.Contains("Video preview preparation error: demux failed", vm.StatusText);
            }
            finally
            {
                tempDir.Delete(recursive: true);
            }
        }

        [Fact]
        public void ObjectExportDialogViewModel_ModeSelectionExtrasDependenciesAndCommands_PreserveExportContract()
        {
            var emptyVm = new ObjectExportDialogViewModel();
            Assert.False(emptyVm.CanExport);
            Assert.False(emptyVm.ExportCommand.CanExecute());

            var fileB = CreateLightweightSerializedFile("sharedassets1.assets", "/game/sharedassets1.assets");
            var fileA = CreateLightweightSerializedFile("level0", "/game/level0");

            var goPrimary = new ObjectExportItem("HeroRoot", ClassIDType.GameObject, new ExportObjectReference(fileA, 1));
            var goExtra = new ObjectExportItem("PropRoot", ClassIDType.GameObject, new ExportObjectReference(fileA, 2));
            var clipExtra = new ObjectExportItem("WalkClip", ClassIDType.AnimationClip, new ExportObjectReference(fileA, 3));
            var matExtra = new ObjectExportItem("HeroMat", ClassIDType.Material, new ExportObjectReference(fileB, 4));
            var texExtra = new ObjectExportItem("HeroTex", ClassIDType.Texture2D, new ExportObjectReference(fileB, 5));

            var vm = new ObjectExportDialogViewModel(
                new[] { goPrimary, goExtra, clipExtra, matExtra, texExtra },
                new[] { fileB, fileA });

            // Dependencies sorted alphabetically by fileName.
            Assert.Equal(new[] { "level0", "sharedassets1.assets" }, vm.AvailableDependencies.Select(d => d.File.fileName).ToArray());

            // Default primary is GameObject -> first mode is scene-glb (hierarchy, not model).
            Assert.Equal(goPrimary, vm.SelectedPrimary);
            Assert.Equal("scene-glb", vm.SelectedMode);
            Assert.True(vm.CanExport);
            Assert.True(vm.ExportCommand.CanExecute());
            Assert.True(vm.IsDependencyPanelVisible);
            Assert.False(vm.IsUseAssembliesVisible);
            Assert.True(vm.IsExtrasPanelVisible);
            Assert.Equal(new[] { matExtra, texExtra }, vm.AvailableExtras.ToArray());

            // Switching to merge-glb (model + hierarchy) exposes GameObject, AnimationClip, Material, Texture2D extras.
            vm.SelectedMode = "merge-glb";
            Assert.True(vm.IsDependencyPanelVisible);
            Assert.False(vm.IsUseAssembliesVisible);
            Assert.Equal(new[] { goExtra, clipExtra, matExtra, texExtra }, vm.AvailableExtras.ToArray());

            // Export in hierarchy mode includes SelectedExtras and SelectedDependencies; ChooseAssemblies stays false even if UseAssemblies is true.
            vm.UseAssemblies = true;
            vm.SelectedExtras.Add(clipExtra);
            vm.SelectedDependencies.Add(vm.AvailableDependencies[1]);

            ObjectExportDialogResult? closedResult = null;
            int closeCount = 0;
            vm.RequestClose += res =>
            {
                closeCount++;
                closedResult = res;
            };

            vm.ExportCommand.Execute();
            Assert.Equal(1, closeCount);
            Assert.NotNull(closedResult);
            Assert.Equal(goPrimary, closedResult!.Primary);
            Assert.Equal("merge-glb", closedResult.Mode);
            Assert.False(closedResult.ChooseAssemblies);
            Assert.Equal(new[] { clipExtra }, closedResult.Extras);
            Assert.Equal(new[] { fileB }, closedResult.Dependencies);

            // Switching to dump hides dependencies/extras, shows UseAssemblies, and honors ChooseAssemblies.
            vm.SelectedMode = "dump";
            Assert.False(vm.IsDependencyPanelVisible);
            Assert.False(vm.IsExtrasPanelVisible);
            Assert.True(vm.IsUseAssembliesVisible);
            Assert.Empty(vm.SelectedExtras);

            vm.ExportCommand.Execute();
            Assert.Equal(2, closeCount);
            Assert.NotNull(closedResult);
            Assert.Equal("dump", closedResult!.Mode);
            Assert.True(closedResult.ChooseAssemblies);
            Assert.Empty(closedResult.Dependencies);

            // Switching primary to Texture2D updates AvailableModes accordingly.
            vm.SelectedPrimary = texExtra;
            Assert.Equal("mipmaps", vm.SelectedMode);
            Assert.Contains("exr", vm.AvailableModes);
            Assert.False(vm.IsDependencyPanelVisible);

            // CancelCommand sets Result to null and closes with null.
            vm.CancelCommand.Execute();
            Assert.Equal(3, closeCount);
            Assert.Null(closedResult);
            Assert.Null(vm.Result);
        }

        [Fact]
        public void Scene3DPreviewViewModel_PureMvvmShaderViewToggle_DefaultsOnAndPersistsAcrossResets()
        {
            var available = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => true);
            Assert.True(available.IsShaderViewAvailable);
            Assert.True(available.IsShaderViewEnabled);

            int resetEvents = 0;
            available.ShaderViewSceneResetRequested += () => resetEvents++;
            available.ShaderViewStatusText = "Running";
            available.ResetShaderViewForNewScene();
            Assert.True(available.IsShaderViewEnabled);
            Assert.Equal(string.Empty, available.ShaderViewStatusText);
            Assert.Equal(1, resetEvents);

            available.UseOriginalShaders = false;
            available.ShaderViewStatusText = "Off";
            available.ResetShaderViewForNewScene();
            Assert.False(available.IsShaderViewEnabled);
            Assert.Equal(string.Empty, available.ShaderViewStatusText);
            Assert.Equal(2, resetEvents);

            var unavailable = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => false);
            Assert.False(unavailable.IsShaderViewAvailable);
            Assert.False(unavailable.IsShaderViewEnabled);
            unavailable.UseOriginalShaders = true;
            Assert.False(unavailable.IsShaderViewEnabled);
        }

        private static bool IsBuildOutputPath(string path)
        {
            var normalized = path.Replace('\\', '/');
            return normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase);
        }

        private static SerializedFile CreateLightweightSerializedFile(string fileName, string originalPath)
        {
            var file = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
            file.fileName = fileName;
            file.originalPath = originalPath;
            return file;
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

        private static bool IsInNamespaceOrChild(string? ns, string rootNamespace)
            => !string.IsNullOrEmpty(ns)
               && (string.Equals(ns, rootNamespace, StringComparison.Ordinal)
                   || ns.StartsWith(rootNamespace + ".", StringComparison.Ordinal));

        private static bool IsAvaloniaTypeFullName(string fullName)
            => string.Equals(fullName, "Avalonia", StringComparison.Ordinal)
               || fullName.StartsWith("Avalonia.", StringComparison.Ordinal);

        private static bool IsMainWindowTypeFullName(string fullName)
            => string.Equals(fullName, "AssetStudio.Avalonia.MainWindow", StringComparison.Ordinal)
               || fullName.StartsWith("AssetStudio.Avalonia.MainWindow/", StringComparison.Ordinal);

        private static IEnumerable<TypeDefinition> EnumerateTypeAndNestedTypes(TypeDefinition root)
        {
            var stack = new Stack<TypeDefinition>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var current = stack.Pop();
                yield return current;
                foreach (var nested in current.NestedTypes)
                {
                    stack.Push(nested);
                }
            }
        }

        private static List<string> CollectCompiledTypeReferences(TypeDefinition type)
        {
            var references = new List<string>();

            CollectTypeRefNames(type.BaseType, references);
            foreach (var iface in type.Interfaces)
            {
                CollectTypeRefNames(iface.InterfaceType, references);
            }

            CollectCustomAttributeTypeNames(type.CustomAttributes, references);
            foreach (var genericParam in type.GenericParameters)
            {
                CollectCustomAttributeTypeNames(genericParam.CustomAttributes, references);
                foreach (var constraint in genericParam.Constraints)
                {
                    CollectTypeRefNames(constraint.ConstraintType, references);
                }
            }

            foreach (var field in type.Fields)
            {
                CollectTypeRefNames(field.FieldType, references);
                CollectCustomAttributeTypeNames(field.CustomAttributes, references);
            }

            foreach (var prop in type.Properties)
            {
                CollectTypeRefNames(prop.PropertyType, references);
                CollectCustomAttributeTypeNames(prop.CustomAttributes, references);
            }

            foreach (var evt in type.Events)
            {
                CollectTypeRefNames(evt.EventType, references);
                CollectCustomAttributeTypeNames(evt.CustomAttributes, references);
            }

            foreach (var method in type.Methods)
            {
                CollectTypeRefNames(method.ReturnType, references);
                CollectCustomAttributeTypeNames(method.CustomAttributes, references);
                foreach (var param in method.Parameters)
                {
                    CollectTypeRefNames(param.ParameterType, references);
                    CollectCustomAttributeTypeNames(param.CustomAttributes, references);
                }

                foreach (var genericParam in method.GenericParameters)
                {
                    CollectCustomAttributeTypeNames(genericParam.CustomAttributes, references);
                    foreach (var constraint in genericParam.Constraints)
                    {
                        CollectTypeRefNames(constraint.ConstraintType, references);
                    }
                }

                if (!method.HasBody)
                {
                    continue;
                }

                foreach (var variable in method.Body.Variables)
                {
                    CollectTypeRefNames(variable.VariableType, references);
                }

                foreach (var handler in method.Body.ExceptionHandlers)
                {
                    CollectTypeRefNames(handler.CatchType, references);
                }

                foreach (var instruction in method.Body.Instructions)
                {
                    switch (instruction.Operand)
                    {
                        case TypeReference typeRef:
                            CollectTypeRefNames(typeRef, references);
                            break;
                        case FieldReference fieldRef:
                            CollectTypeRefNames(fieldRef.DeclaringType, references);
                            CollectTypeRefNames(fieldRef.FieldType, references);
                            break;
                        case MethodReference methodRef:
                            CollectTypeRefNames(methodRef.DeclaringType, references);
                            CollectTypeRefNames(methodRef.ReturnType, references);
                            foreach (var param in methodRef.Parameters)
                            {
                                CollectTypeRefNames(param.ParameterType, references);
                            }

                            if (methodRef is GenericInstanceMethod genericMethod)
                            {
                                foreach (var arg in genericMethod.GenericArguments)
                                {
                                    CollectTypeRefNames(arg, references);
                                }
                            }

                            break;
                    }
                }
            }

            return references;
        }

        private static void CollectCustomAttributeTypeNames(IEnumerable<CustomAttribute> attributes, List<string> target)
        {
            foreach (var attribute in attributes)
            {
                CollectTypeRefNames(attribute.AttributeType, target);
                foreach (var arg in attribute.ConstructorArguments)
                {
                    CollectAttributeArgumentTypeNames(arg, target);
                }

                foreach (var namedArg in attribute.Fields)
                {
                    CollectAttributeArgumentTypeNames(namedArg.Argument, target);
                }

                foreach (var namedArg in attribute.Properties)
                {
                    CollectAttributeArgumentTypeNames(namedArg.Argument, target);
                }
            }
        }

        private static void CollectAttributeArgumentTypeNames(CustomAttributeArgument argument, List<string> target)
        {
            CollectTypeRefNames(argument.Type, target);
            if (argument.Value is TypeReference typeRef)
            {
                CollectTypeRefNames(typeRef, target);
            }
            else if (argument.Value is CustomAttributeArgument[] nestedArgs)
            {
                foreach (var nested in nestedArgs)
                {
                    CollectAttributeArgumentTypeNames(nested, target);
                }
            }
        }

        private static void CollectTypeRefNames(TypeReference? typeRef, List<string> target)
        {
            if (typeRef == null)
            {
                return;
            }

            if (typeRef is GenericInstanceType genericType)
            {
                CollectTypeRefNames(genericType.ElementType, target);
                foreach (var arg in genericType.GenericArguments)
                {
                    CollectTypeRefNames(arg, target);
                }
            }
            else if (typeRef is TypeSpecification spec)
            {
                CollectTypeRefNames(spec.ElementType, target);
            }
            else if (typeRef is FunctionPointerType fnPtr)
            {
                CollectTypeRefNames(fnPtr.ReturnType, target);
                foreach (var param in fnPtr.Parameters)
                {
                    CollectTypeRefNames(param.ParameterType, target);
                }
            }
            else if (!string.IsNullOrEmpty(typeRef.FullName))
            {
                target.Add(typeRef.FullName);
            }
        }

        [Fact]
        public void AssetListContextMenu_CopyPathAndGalleryRightClick_ResolvePathsAndSharePanelOwner()
        {
            var bundleHandle = new AssetHandle
            {
                SerializedFileName = "cab-abc",
                OriginalPath = Path.Combine(Path.GetTempPath(), "missing-sample.bundle"),
                PathID = 1629,
                Type = ClassIDType.Shader,
                Name = "Shader Graphs/ProceduralInstanced",
                ByteSize = 512,
                UniqueID = "cab-abc#1629"
            };
            var bundleItem = new AssetItem(bundleHandle, 0)
            {
                Container = "obimaterials/common/instanced/compute/proceduralinstanced"
            };

            string resolvedFallback = AssetSelectionCoordinator.ResolveAssetPath(
                bundleItem,
                resolveLazyHandleSourcePath: _ => Path.Combine(Path.GetTempPath(), "resolved-demo.bundle"));
            Assert.Equal(Path.Combine(Path.GetTempPath(), "resolved-demo.bundle"), resolvedFallback);

            string originalFallback = AssetSelectionCoordinator.ResolveAssetPath(bundleItem);
            Assert.Equal(bundleHandle.OriginalPath, originalFallback);

            var containerOnlyHandle = new AssetHandle
            {
                SerializedFileName = string.Empty,
                OriginalPath = string.Empty,
                PathID = 42,
                Type = ClassIDType.Shader,
                Name = "Custom/Shader",
                ByteSize = 128,
                UniqueID = "#42"
            };
            var containerOnlyItem = new AssetItem(containerOnlyHandle, 0)
            {
                Container = "assets/shaders/custom.shader"
            };
            Assert.Equal("assets/shaders/custom.shader", AssetSelectionCoordinator.ResolveAssetPath(containerOnlyItem));

            string multiText = AssetSelectionCoordinator.FormatAssetPathsForClipboard(
                contextItem: bundleItem,
                selectedItems: new[] { bundleItem, bundleItem, containerOnlyItem },
                fallbackSelectedItem: null,
                resolveLazyHandleSourcePath: null,
                out int pathCount);
            Assert.Equal(2, pathCount);
            Assert.Equal($"{bundleHandle.OriginalPath}{Environment.NewLine}assets/shaders/custom.shader", multiText);

            string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
            string mainWindowXaml = File.ReadAllText(Path.Combine(repoRoot, "AssetStudio.Avalonia", "MainWindow.axaml"));
            Assert.Contains("x:Name=\"AssetListHostPanel\"", mainWindowXaml, StringComparison.Ordinal);
            Assert.Contains("x:Name=\"AssetListContextMenu\"", mainWindowXaml, StringComparison.Ordinal);
            Assert.Contains("Command=\"{Binding CopyAssetPathCommand}\"", mainWindowXaml, StringComparison.Ordinal);

            string galleryCode = File.ReadAllText(Path.Combine(repoRoot, "AssetStudio.Avalonia", "MainWindow.AssetGallery.cs"));
            Assert.DoesNotContain("AssetListDataGrid.ContextMenu.Open", galleryCode, StringComparison.Ordinal);
            Assert.Contains("ApplyGallerySelection(new[] { card.Item }, card.Item, triggerSelectionChanged: false);", galleryCode, StringComparison.Ordinal);
        }

        private sealed class RecordingDialogService : IDialogService
        {
            public IReadOnlyList<string> OpenFilesResult { get; set; } = Array.Empty<string>();
            public string? OpenFolderResult { get; set; }
            public string? SaveFileResult { get; set; }
            public bool ConfirmResult { get; set; }
            public RiskyLoadChoice RiskyLoadResult { get; set; } = RiskyLoadChoice.Cancel;
            public MemoryPressureResult MemoryPressureResult { get; set; } = MemoryPressureResult.Continue;
            public bool ExportOptionsResult { get; set; }
            public ProjectManagerDialogResult? ProjectManagerResult { get; set; }

            public FilePickerRequest? LastFilePickerRequest { get; private set; }
            public FolderPickerRequest? LastFolderPickerRequest { get; private set; }
            public SaveFilePickerRequest? LastSaveFilePickerRequest { get; private set; }
            public (string Title, string Message) LastMessage { get; private set; }
            public (string Title, string Message) LastError { get; private set; }
            public string? LastClipboardText { get; private set; }
            public Task<bool> ClipboardResult { get; set; } = Task.FromResult(true);
            public string? LastRevealedPath { get; private set; }
            public int ShowExportOptionsCalls { get; private set; }

            public Task<IReadOnlyList<string>> PickOpenFilesAsync(FilePickerRequest request)
            {
                LastFilePickerRequest = request;
                return Task.FromResult(OpenFilesResult);
            }

            public Task<string?> PickOpenFolderAsync(FolderPickerRequest request)
            {
                LastFolderPickerRequest = request;
                return Task.FromResult(OpenFolderResult);
            }

            public Task<string?> PickSaveFileAsync(SaveFilePickerRequest request)
            {
                LastSaveFilePickerRequest = request;
                return Task.FromResult(SaveFileResult);
            }

            public Task ShowMessageAsync(string title, string message)
            {
                LastMessage = (title, message);
                return Task.CompletedTask;
            }

            public Task ShowErrorAsync(string title, string message)
            {
                LastError = (title, message);
                return Task.CompletedTask;
            }

            public Task<bool> ConfirmAsync(string title, string message)
                => Task.FromResult(ConfirmResult);

            public Task<RiskyLoadChoice> ShowRiskyLoadDialogAsync(string title, string message)
                => Task.FromResult(RiskyLoadResult);

            public Task<MemoryPressureResult> ShowMemoryPressureDialogAsync(string title, string message)
                => Task.FromResult(MemoryPressureResult);

            public Task<bool> ShowExportOptionsAsync(AppSettings settings)
            {
                ShowExportOptionsCalls++;
                return Task.FromResult(ExportOptionsResult);
            }

            public Task<ProjectManagerDialogResult?> ShowProjectManagerAsync(string? activeProjectPath)
                => Task.FromResult(ProjectManagerResult);

            public SceneExportDialogResult? SceneExportResult { get; set; }
            public SceneExportDialogRequest? LastSceneExportRequest { get; private set; }

            public Task<SceneExportDialogResult?> ShowSceneExportDialogAsync(SceneExportDialogRequest request)
            {
                LastSceneExportRequest = request;
                return Task.FromResult(SceneExportResult);
            }

            public Task<bool> CopyTextToClipboardAsync(string text)
            {
                LastClipboardText = text;
                return ClipboardResult;
            }

            public Task<bool> OpenPathInExplorerAsync(string path)
            {
                LastRevealedPath = path;
                return Task.FromResult(!string.IsNullOrWhiteSpace(path));
            }

            public Task<bool> RevealFileInExplorerAsync(string filePath)
            {
                LastRevealedPath = filePath;
                return Task.FromResult(!string.IsNullOrWhiteSpace(filePath));
            }

            public Task<bool> OpenUrlAsync(string url)
                => Task.FromResult(!string.IsNullOrWhiteSpace(url));
        }
    }
}
