#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.Services.Preview.Providers;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Models;
using SkiaSharp;
using Xunit;
using NumericsVector3 = System.Numerics.Vector3;

namespace AssetStudio.Tests
{
    public sealed class PreviewProvidersCoverageTests
    {
        private sealed class CapturingSurfaceHost : IPreviewSurfaceHost
        {
            private readonly List<PreviewPresentationModel> _presentations = new();

            public bool IsClosingOrClosed { get; set; }
            public PreviewSurfaceKind ActiveSurfaceKind { get; private set; } = PreviewSurfaceKind.None;
            public bool IsLoading { get; private set; }
            public string? LastLoadingStatus { get; private set; }
            public IReadOnlyList<PreviewPresentationModel> Presentations => _presentations;
            public PreviewPresentationModel? LastPresentation => _presentations.Count > 0 ? _presentations[^1] : null;

            public bool PostIfCurrent(PreviewSession session, Action action)
            {
                if (IsClosingOrClosed || !session.IsCurrentAndUsable)
                {
                    return false;
                }

                action();
                return true;
            }

            public ValueTask<bool> InvokeIfCurrentAsync(PreviewSession session, Action action, CancellationToken cancellationToken = default)
            {
                if (IsClosingOrClosed || !session.IsCurrentAndUsable || cancellationToken.IsCancellationRequested)
                {
                    return ValueTask.FromResult(false);
                }

                action();
                return ValueTask.FromResult(true);
            }

            public ValueTask<bool> PresentAsync(PreviewSession session, PreviewPresentationModel presentation, CancellationToken cancellationToken = default)
            {
                if (IsClosingOrClosed || !session.IsCurrentAndUsable || cancellationToken.IsCancellationRequested)
                {
                    return ValueTask.FromResult(false);
                }

                ActiveSurfaceKind = presentation.SurfaceKind;
                _presentations.Add(presentation);
                return ValueTask.FromResult(true);
            }

            public void ClearSurface(PreviewSession? session = null, string? placeholderTitle = null)
            {
                ActiveSurfaceKind = PreviewSurfaceKind.None;
            }

            public void SuspendActiveSurface()
            {
            }

            public void ResumeActiveSurface()
            {
            }

            public void UpdateLoadingState(PreviewSession session, bool isLoading, string? statusText = null)
            {
                IsLoading = isLoading;
                LastLoadingStatus = statusText;
            }
        }

        private static PreviewProviderRegistry CreatePart1Registry()
        {
            var registry = new PreviewProviderRegistry();
            registry.Register(new Texture2DPreviewProvider());
            registry.Register(new Texture2DArrayPreviewProvider());
            registry.Register(new CubemapPreviewProvider());
            registry.Register(new SpritePreviewProvider());
            registry.Register(new SpriteAtlasPreviewProvider());
            registry.Register(new FontPreviewProvider());
            registry.Register(new TextAssetPreviewProvider());
            registry.Register(new TextMeshProPreviewProvider());
            registry.Register(new AudioClipPreviewProvider());
            registry.Register(new VideoPreviewProvider());
            registry.Register(new MonoBehaviourPreviewProvider());
            registry.Register(new ScriptableObjectPreviewProvider());
            registry.Register(new MonoScriptPreviewProvider());
            registry.Register(new UiToolkitPreviewProvider());
            registry.Register(new DefaultDumpPreviewProvider());
            registry.Register(new TerrainDataPreviewProvider());
            registry.Register(new SkinnedMeshPreviewProvider());
            return registry;
        }

        [Theory]
        [InlineData(ClassIDType.Texture2D, Texture2DPreviewProvider.DefaultProviderId)]
        [InlineData(ClassIDType.Texture2DArray, Texture2DArrayPreviewProvider.DefaultProviderId)]
        [InlineData(ClassIDType.Cubemap, CubemapPreviewProvider.DefaultProviderId)]
        [InlineData(ClassIDType.Sprite, SpritePreviewProvider.DefaultProviderId)]
        [InlineData(ClassIDType.SpriteAtlas, SpriteAtlasPreviewProvider.DefaultProviderId)]
        [InlineData(ClassIDType.Font, FontPreviewProvider.DefaultProviderId)]
        [InlineData(ClassIDType.TextAsset, TextAssetPreviewProvider.DefaultProviderId)]
        [InlineData(ClassIDType.AudioClip, AudioClipPreviewProvider.DefaultProviderId)]
        [InlineData(ClassIDType.VideoClip, VideoPreviewProvider.DefaultProviderId)]
        [InlineData(ClassIDType.VideoPlayer, VideoPreviewProvider.DefaultProviderId)]
        [InlineData(ClassIDType.MovieTexture, VideoPreviewProvider.DefaultProviderId)]
        [InlineData(ClassIDType.MonoBehaviour, MonoBehaviourPreviewProvider.DefaultProviderId)]
        [InlineData(ClassIDType.MonoScript, MonoScriptPreviewProvider.DefaultProviderId)]
        [InlineData(ClassIDType.TerrainData, TerrainDataPreviewProvider.DefaultProviderId)]
        [InlineData(ClassIDType.Terrain, TerrainDataPreviewProvider.DefaultProviderId)]
        [InlineData(ClassIDType.SkinnedMeshRenderer, SkinnedMeshPreviewProvider.DefaultProviderId)]
        [InlineData(ClassIDType.Light, DefaultDumpPreviewProvider.DefaultProviderId)]
        public void Registry_ResolvesExactPrimaryProviderForEveryPart1ClassId(ClassIDType classId, string expectedProviderId)
        {
            var registry = CreatePart1Registry();
            var identity = CreateIdentity($"asset#{classId}", classId, $"Sample_{classId}");
            var request = new PreviewResolutionRequest(identity);
            var cap = new PreviewCapabilityContext { Identity = identity, ClassId = classId };

            var candidates = PreviewCoordinator.ResolveProviderCandidates(registry, request, cap);

            Assert.NotEmpty(candidates);
            Assert.Equal(expectedProviderId, candidates[0].Provider.Descriptor.ProviderId);
            Assert.Equal(DefaultDumpPreviewProvider.DefaultProviderId, candidates[^1].Provider.Descriptor.ProviderId);
        }

        [Fact]
        public void Registry_SpecificityAndPriorityOrdering_RanksSpecializedMonoBehaviourAndTextAssetProvidersCorrectly()
        {
            var registry = CreatePart1Registry();

            var tmpIdentity = CreateIdentity("mb#tmp", ClassIDType.MonoBehaviour, "LiberationSans SDF");
            var tmpCandidates = registry.ResolveCandidates(
                new PreviewResolutionRequest(tmpIdentity),
                new PreviewCapabilityContext
                {
                    Identity = tmpIdentity,
                    ClassId = ClassIDType.MonoBehaviour,
                    ScriptClassName = "TMP_FontAsset",
                    ScriptNamespace = "TMPro",
                    Properties = new Dictionary<string, object?> { ["IsScriptableObject"] = true }
                });
            Assert.Equal(
                new[]
                {
                    TextMeshProPreviewProvider.DefaultProviderId,
                    ScriptableObjectPreviewProvider.DefaultProviderId,
                    MonoBehaviourPreviewProvider.DefaultProviderId,
                    DefaultDumpPreviewProvider.DefaultProviderId
                },
                tmpCandidates.Select(c => c.Provider.Descriptor.ProviderId).ToArray());

            var uxmlMbIdentity = CreateIdentity("mb#vta", ClassIDType.MonoBehaviour, "MainMenu");
            var vtaCandidates = registry.ResolveCandidates(
                new PreviewResolutionRequest(uxmlMbIdentity),
                new PreviewCapabilityContext
                {
                    Identity = uxmlMbIdentity,
                    ClassId = ClassIDType.MonoBehaviour,
                    ScriptClassName = "VisualTreeAsset",
                    ScriptNamespace = "UnityEngine.UIElements",
                    Properties = new Dictionary<string, object?> { ["IsScriptableObject"] = true }
                });
            Assert.Equal(
                new[]
                {
                    UiToolkitPreviewProvider.DefaultProviderId,
                    ScriptableObjectPreviewProvider.DefaultProviderId,
                    MonoBehaviourPreviewProvider.DefaultProviderId,
                    DefaultDumpPreviewProvider.DefaultProviderId
                },
                vtaCandidates.Select(c => c.Provider.Descriptor.ProviderId).ToArray());

            var soIdentity = CreateIdentity("mb#so", ClassIDType.MonoBehaviour, "WeaponConfig");
            var soCandidates = registry.ResolveCandidates(
                new PreviewResolutionRequest(soIdentity),
                new PreviewCapabilityContext
                {
                    Identity = soIdentity,
                    ClassId = ClassIDType.MonoBehaviour,
                    ScriptClassName = "WeaponConfig",
                    Properties = new Dictionary<string, object?> { ["IsScriptableObject"] = true }
                });
            Assert.Equal(
                new[]
                {
                    ScriptableObjectPreviewProvider.DefaultProviderId,
                    MonoBehaviourPreviewProvider.DefaultProviderId,
                    DefaultDumpPreviewProvider.DefaultProviderId
                },
                soCandidates.Select(c => c.Provider.Descriptor.ProviderId).ToArray());

            var uxmlTextIdentity = CreateIdentity("ta#uxml", ClassIDType.TextAsset, "HudLayout.uxml", "assets/ui/hudlayout.uxml");
            var uxmlTextCandidates = registry.ResolveCandidates(
                new PreviewResolutionRequest(uxmlTextIdentity),
                new PreviewCapabilityContext
                {
                    Identity = uxmlTextIdentity,
                    ClassId = ClassIDType.TextAsset,
                    FileExtension = ".uxml"
                });
            Assert.Equal(
                new[]
                {
                    UiToolkitPreviewProvider.DefaultProviderId,
                    TextAssetPreviewProvider.DefaultProviderId,
                    DefaultDumpPreviewProvider.DefaultProviderId
                },
                uxmlTextCandidates.Select(c => c.Provider.Descriptor.ProviderId).ToArray());

            var ussTextIdentity = CreateIdentity("ta#uss", ClassIDType.TextAsset, "Theme.uss", "assets/ui/theme.uss");
            var ussTextCandidates = registry.ResolveCandidates(
                new PreviewResolutionRequest(ussTextIdentity),
                new PreviewCapabilityContext
                {
                    Identity = ussTextIdentity,
                    ClassId = ClassIDType.TextAsset,
                    FileExtension = ".uss"
                });
            Assert.Equal(UiToolkitPreviewProvider.DefaultProviderId, ussTextCandidates[0].Provider.Descriptor.ProviderId);
            Assert.Equal(TextAssetPreviewProvider.DefaultProviderId, ussTextCandidates[1].Provider.Descriptor.ProviderId);
        }

        [Fact]
        public async Task Texture2DPreviewProvider_DecodesRgba32AndSupportsInteractiveMipAndChannelUpdates()
        {
            var registry = CreatePart1Registry();
            using var lifecycle = new PreviewLifecycleCoordinator();
            var runner = new PreviewPipelineRunner(registry, lifecycle);
            var host = new CapturingSurfaceHost();

            var tex = CreateSyntheticRgba32Texture("HeroAlbedo", width: 4, height: 4, mipCount: 2, r: 220, g: 120, b: 40, a: 255);
            var identity = CreateIdentity("tex#1", ClassIDType.Texture2D, tex.m_Name);
            var request = new PreviewResolutionRequest(identity, AssetObject: tex);
            var cap = PreviewCoordinator.BuildCapabilityContext(tex, identity: identity);

            var result = await runner.ExecuteAsync(request, cap, host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, result.Status);
            Assert.Equal(Texture2DPreviewProvider.DefaultProviderId, result.ProviderId);
            Assert.Equal(PreviewSurfaceKind.Texture, result.SurfaceKind);

            var initialPresentation = Assert.IsType<PreviewPresentationModel>(host.LastPresentation);
            var initialPayload = Assert.IsType<TexturePreviewPayload>(initialPresentation.Payload);
            Assert.NotNull(initialPayload.Bitmap);
            Assert.Equal(4, initialPayload.Bitmap!.Width);
            Assert.Equal(4, initialPayload.Bitmap.Height);
            Assert.Equal(0, initialPayload.MipLevel);
            Assert.Equal(2, initialPayload.TotalMipLevels);

            bool channelUpdated = await runner.TryApplyInteractiveUpdateAsync(new PreviewInteractiveUpdate(
                PreviewInteractiveUpdate.ChannelMask,
                new Dictionary<string, object?> { ["ChannelMask"] = PreviewChannelMask.Red }));
            Assert.True(channelUpdated);
            var redPayload = Assert.IsType<TexturePreviewPayload>(host.LastPresentation!.Payload);
            Assert.Equal(PreviewChannelMask.Red, redPayload.ChannelMask);
            Assert.NotNull(redPayload.Bitmap);
            var pixel = redPayload.Bitmap!.GetPixel(0, 0);
            Assert.Equal(220, pixel.Red);
            Assert.Equal(0, pixel.Green);
            Assert.Equal(0, pixel.Blue);

            bool mipUpdated = await runner.TryApplyInteractiveUpdateAsync(new PreviewInteractiveUpdate(
                PreviewInteractiveUpdate.MipLevel,
                new Dictionary<string, object?> { ["MipLevel"] = 1 }));
            Assert.True(mipUpdated);
            var mipPayload = Assert.IsType<TexturePreviewPayload>(host.LastPresentation!.Payload);
            Assert.Equal(1, mipPayload.MipLevel);
            Assert.NotNull(mipPayload.Bitmap);
            Assert.Equal(2, mipPayload.Bitmap!.Width);

            lifecycle.ReleaseActiveSession();
            Assert.Equal(0, lifecycle.ActiveSession?.MemoryMetrics.TotalEstimatedBytes ?? 0);
        }

        [Fact]
        public async Task Texture2DArrayAndCubemapProviders_DecodeSlicesIncludeFaceLabelsAndSupportInteractiveUpdates()
        {
            var registry = CreatePart1Registry();
            using var lifecycle = new PreviewLifecycleCoordinator();
            var runner = new PreviewPipelineRunner(registry, lifecycle);
            var host = new CapturingSurfaceHost();

            var texArray = CreateSyntheticRgba32TextureArray("TerrainSlices", width: 2, height: 2, slices: 2);
            var arrIdentity = CreateIdentity("arr#1", ClassIDType.Texture2DArray, texArray.m_Name);
            var arrResult = await runner.ExecuteAsync(
                new PreviewResolutionRequest(arrIdentity, AssetObject: texArray),
                PreviewCoordinator.BuildCapabilityContext(texArray, identity: arrIdentity),
                host);

            Assert.Equal(PreviewExecutionStatus.Succeeded, arrResult.Status);
            Assert.Equal(Texture2DArrayPreviewProvider.DefaultProviderId, arrResult.ProviderId);
            var arrPayload = Assert.IsType<TextureArrayPreviewPayload>(host.LastPresentation!.Payload);
            Assert.Equal(2, arrPayload.SliceCount);
            Assert.Equal(0, arrPayload.SliceIndex);
            Assert.NotNull(arrPayload.Bitmap);

            Assert.True(await runner.TryApplyInteractiveUpdateAsync(new PreviewInteractiveUpdate(
                PreviewInteractiveUpdate.ArraySlice,
                new Dictionary<string, object?> { ["SliceIndex"] = 1 })));
            var slice1Payload = Assert.IsType<TextureArrayPreviewPayload>(host.LastPresentation!.Payload);
            Assert.Equal(1, slice1Payload.SliceIndex);
            Assert.NotNull(slice1Payload.Bitmap);

            var cubemap = CreateSyntheticRgba32Cubemap("SkyCube", size: 2);
            var cubeIdentity = CreateIdentity("cube#1", ClassIDType.Cubemap, cubemap.m_Name);
            var cubeResult = await runner.ExecuteAsync(
                new PreviewResolutionRequest(cubeIdentity, AssetObject: cubemap),
                PreviewCoordinator.BuildCapabilityContext(cubemap, identity: cubeIdentity),
                host);

            Assert.Equal(PreviewExecutionStatus.Succeeded, cubeResult.Status);
            Assert.Equal(CubemapPreviewProvider.DefaultProviderId, cubeResult.ProviderId);
            var cubePresentation = host.LastPresentation!;
            var cubePayload = Assert.IsType<TextureArrayPreviewPayload>(cubePresentation.Payload);
            Assert.True(cubePayload.IsCubemap);
            Assert.Equal(new[] { "+X", "-X", "+Y", "-Y", "+Z", "-Z" }, cubePayload.FaceLabels);
            Assert.Equal("+X", cubePayload.ActiveSliceLabel);
            Assert.NotNull(cubePayload.Bitmap);

            Assert.True(await runner.TryApplyInteractiveUpdateAsync(new PreviewInteractiveUpdate(
                PreviewInteractiveUpdate.ArraySlice,
                new Dictionary<string, object?> { ["FaceLabel"] = "-Y" })));
            var bottomFacePayload = Assert.IsType<TextureArrayPreviewPayload>(host.LastPresentation!.Payload);
            Assert.Equal(3, bottomFacePayload.SliceIndex);
            Assert.Equal("-Y", bottomFacePayload.ActiveSliceLabel);
        }

        [Fact]
        public async Task SpriteAndSpriteAtlasProviders_ResolveAtlasPagesRectsAndDegradeCleanlyWhenTexturesMissing()
        {
            var registry = CreatePart1Registry();
            using var lifecycle = new PreviewLifecycleCoordinator();
            var runner = new PreviewPipelineRunner(registry, lifecycle);
            var host = new CapturingSurfaceHost();

            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "CAB-atlas-test");
            var pageTex = CreateSyntheticRgba32Texture("AtlasPage0", width: 8, height: 8, mipCount: 1, r: 90, g: 180, b: 240, a: 255);
            RegisterObject(sf, pageTex, pathId: 100);

            var spriteKey = new KeyValuePair<Guid, long>(Guid.NewGuid(), 1L);
            var sprite = CreateSyntheticSprite(sf, pathId: 101, name: "CoinIcon", texturePathId: 100, renderDataKey: spriteKey, x: 0, y: 0, w: 4, h: 4);
            RegisterObject(sf, sprite, pathId: 101);

            var atlas = CreateSyntheticSpriteAtlas(
                sf,
                pathId: 102,
                name: "HudIconsAtlas",
                packedSpritePathIds: new[] { 101L },
                renderDataEntries: new[] { (spriteKey, texturePathId: 100L, x: 0f, y: 0f, w: 4f, h: 4f) });
            RegisterObject(sf, atlas, pathId: 102);

            var spriteIdentity = CreateIdentity("CAB-atlas-test#101", ClassIDType.Sprite, sprite.m_Name);
            var spriteResult = await runner.ExecuteAsync(
                new PreviewResolutionRequest(spriteIdentity, AssetObject: sprite),
                PreviewCoordinator.BuildCapabilityContext(sprite, identity: spriteIdentity),
                host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, spriteResult.Status);
            Assert.Equal(SpritePreviewProvider.DefaultProviderId, spriteResult.ProviderId);
            Assert.Equal(PreviewSurfaceKind.Sprite, spriteResult.SurfaceKind);
            var spritePayload = Assert.IsType<SpritePreviewPayload>(host.LastPresentation!.Payload);
            Assert.NotNull(spritePayload.Bitmap);
            Assert.Equal(4, spritePayload.Bitmap!.Width);

            var atlasIdentity = CreateIdentity("CAB-atlas-test#102", ClassIDType.SpriteAtlas, atlas.m_Name);
            var atlasResult = await runner.ExecuteAsync(
                new PreviewResolutionRequest(atlasIdentity, AssetObject: atlas),
                PreviewCoordinator.BuildCapabilityContext(atlas, identity: atlasIdentity),
                host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, atlasResult.Status);
            Assert.Equal(SpriteAtlasPreviewProvider.DefaultProviderId, atlasResult.ProviderId);
            Assert.Equal(PreviewSurfaceKind.SpriteAtlas, atlasResult.SurfaceKind);
            var atlasPayload = Assert.IsType<SpriteAtlasPreviewPayload>(host.LastPresentation!.Payload);
            Assert.True(atlasPayload.HasVisualAtlas);
            Assert.NotNull(atlasPayload.ActivePageBitmap);
            Assert.Single(atlasPayload.Pages);
            Assert.Single(atlasPayload.PackedSprites);
            Assert.Equal("CoinIcon", atlasPayload.PackedSprites[0].Name);
            Assert.Equal(4f, atlasPayload.PackedSprites[0].Width);

            var missingTexAtlas = CreateSyntheticSpriteAtlas(
                sf,
                pathId: 103,
                name: "MissingPageAtlas",
                packedSpritePathIds: new[] { 101L },
                renderDataEntries: new[] { (spriteKey, texturePathId: 9999L, x: 2f, y: 2f, w: 6f, h: 6f) });
            var missingIdentity = CreateIdentity("CAB-atlas-test#103", ClassIDType.SpriteAtlas, missingTexAtlas.m_Name);
            var degradedResult = await runner.ExecuteAsync(
                new PreviewResolutionRequest(missingIdentity, AssetObject: missingTexAtlas),
                PreviewCoordinator.BuildCapabilityContext(missingTexAtlas, identity: missingIdentity),
                host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, degradedResult.Status);
            var degradedPayload = Assert.IsType<SpriteAtlasPreviewPayload>(host.LastPresentation!.Payload);
            Assert.False(degradedPayload.HasVisualAtlas);
            Assert.Null(degradedPayload.ActivePageBitmap);
            Assert.Contains("MissingPageAtlas", degradedPayload.SummaryText);
            Assert.Contains("CoinIcon", degradedPayload.SummaryText);
            Assert.Contains(degradedResult.Diagnostics, d => d.Code == "SPRITE_ATLAS_TEXTURES_UNAVAILABLE");
        }

        [Fact]
        public async Task FontAndTextAssetProviders_HandleEmbeddedFontImagesAudioVideoAndPlainTextCleanly()
        {
            var registry = CreatePart1Registry();
            using var lifecycle = new PreviewLifecycleCoordinator();
            var runner = new PreviewPipelineRunner(registry, lifecycle);
            var host = new CapturingSurfaceHost();

            var ttfBytes = await File.ReadAllBytesAsync(UnityFixtureCorpus.FiraCodeFont);
            var font = CreateSyntheticFont("FiraCode", ttfBytes);
            var fontIdentity = CreateIdentity("font#1", ClassIDType.Font, font.m_Name);
            var fontResult = await runner.ExecuteAsync(
                new PreviewResolutionRequest(fontIdentity, AssetObject: font),
                PreviewCoordinator.BuildCapabilityContext(font, identity: fontIdentity),
                host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, fontResult.Status);
            Assert.Equal(FontPreviewProvider.DefaultProviderId, fontResult.ProviderId);
            Assert.Equal(PreviewSurfaceKind.Font, fontResult.SurfaceKind);
            var fontPayload = Assert.IsType<FontPreviewPayload>(host.LastPresentation!.Payload);
            Assert.NotNull(fontPayload.RenderedPngBytes);
            Assert.True(fontPayload.RenderedPngBytes!.Length > 100);

            var legacyFont = CreateSyntheticFont("LegacyBitmapFont", Array.Empty<byte>());
            var legacyIdentity = CreateIdentity("font#2", ClassIDType.Font, legacyFont.m_Name);
            var legacyResult = await runner.ExecuteAsync(
                new PreviewResolutionRequest(legacyIdentity, AssetObject: legacyFont),
                PreviewCoordinator.BuildCapabilityContext(legacyFont, identity: legacyIdentity),
                host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, legacyResult.Status);
            Assert.Equal(PreviewSurfaceKind.Text, legacyResult.SurfaceKind);
            Assert.Contains("LegacyBitmapFont", host.LastPresentation!.TextContent);

            var plainText = CreateSyntheticTextAsset("Readme.txt", Encoding.UTF8.GetBytes("Hello AssetStudio Preview!"));
            var plainId = CreateIdentity("ta#plain", ClassIDType.TextAsset, plainText.m_Name);
            var plainResult = await runner.ExecuteAsync(
                new PreviewResolutionRequest(plainId, AssetObject: plainText),
                PreviewCoordinator.BuildCapabilityContext(plainText, identity: plainId),
                host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, plainResult.Status);
            Assert.Equal(TextAssetPreviewProvider.DefaultProviderId, plainResult.ProviderId);
            Assert.Equal(PreviewSurfaceKind.Text, plainResult.SurfaceKind);
            Assert.Contains("Hello AssetStudio Preview!", host.LastPresentation!.TextContent);

            var pngBytes = await File.ReadAllBytesAsync(UnityFixtureCorpus.File("6000.5/fixture/Truth/pattern64.png"));
            var imgText = CreateSyntheticTextAsset("EmbeddedIcon", pngBytes);
            var imgId = CreateIdentity("ta#png", ClassIDType.TextAsset, imgText.m_Name);
            var imgResult = await runner.ExecuteAsync(
                new PreviewResolutionRequest(imgId, AssetObject: imgText),
                PreviewCoordinator.BuildCapabilityContext(imgText, identity: imgId),
                host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, imgResult.Status);
            Assert.Equal(PreviewSurfaceKind.Texture, imgResult.SurfaceKind);
            var imgPayload = Assert.IsType<TextAssetPreviewPayload>(host.LastPresentation!.Payload);
            Assert.Equal(TextAssetEmbeddedDispatchKind.Image, imgPayload.EmbeddedKind);
            Assert.NotNull(imgPayload.EmbeddedImage);

            var wavBytes = BuildPcm16MonoWavBytes(sampleRate: 8000, sampleCount: 400);
            var wavText = CreateSyntheticTextAsset("EmbeddedSfx", wavBytes);
            var wavId = CreateIdentity("ta#wav", ClassIDType.TextAsset, wavText.m_Name);
            var wavResult = await runner.ExecuteAsync(
                new PreviewResolutionRequest(wavId, AssetObject: wavText),
                PreviewCoordinator.BuildCapabilityContext(wavText, identity: wavId),
                host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, wavResult.Status);
            Assert.Equal(PreviewSurfaceKind.Audio, wavResult.SurfaceKind);
            var wavPayload = Assert.IsType<TextAssetPreviewPayload>(host.LastPresentation!.Payload);
            Assert.Equal(TextAssetEmbeddedDispatchKind.Audio, wavPayload.EmbeddedKind);
            Assert.NotNull(wavPayload.EmbeddedAudioPlan);
        }

        [Fact]
        public async Task TextMeshProPreviewProvider_HandlesFontAssetSpriteAssetSceneTextAndDegradesToMonoBehaviourWhenAtlasMissing()
        {
            var registry = CreatePart1Registry();
            using var lifecycle = new PreviewLifecycleCoordinator();
            var runner = new PreviewPipelineRunner(registry, lifecycle);
            var host = new CapturingSurfaceHost();

            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "CAB-tmp-test");
            var atlasTex = CreateSyntheticRgba32Texture("Roboto_SDF_Atlas", width: 8, height: 8, mipCount: 1, r: 255, g: 255, b: 255, a: 180);
            RegisterObject(sf, atlasTex, pathId: 200);

            var tmpScript = CreateSyntheticMonoScript(sf, pathId: 201, className: "TMP_FontAsset", ns: "TMPro", assembly: "Unity.TextMeshPro.dll");
            RegisterObject(sf, tmpScript, pathId: 201);

            var tmpMb = CreateSyntheticMonoBehaviour(sf, pathId: 202, name: "Roboto SDF", scriptPathId: 201, gameObjectPathId: 0);
            var tmpFields = new OrderedDictionary
            {
                ["m_Name"] = "Roboto SDF",
                ["m_FaceInfo"] = new OrderedDictionary
                {
                    ["m_FamilyName"] = "Roboto",
                    ["m_StyleName"] = "Regular",
                    ["m_PointSize"] = 48f,
                    ["m_LineHeight"] = 56f
                },
                ["m_AtlasWidth"] = 8,
                ["m_AtlasHeight"] = 8,
                ["m_AtlasPadding"] = 5,
                ["m_AtlasRenderMode"] = 4165,
                ["m_GlyphTable"] = new List<object> { new OrderedDictionary(), new OrderedDictionary() },
                ["m_CharacterTable"] = new List<object> { new OrderedDictionary(), new OrderedDictionary(), new OrderedDictionary() },
                ["atlas"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = 200L }
            };

            var tmpId = CreateIdentity("CAB-tmp-test#202", ClassIDType.MonoBehaviour, tmpMb.m_Name);
            var tmpCap = new PreviewCapabilityContext
            {
                Identity = tmpId,
                AssetObject = tmpMb,
                ClassId = ClassIDType.MonoBehaviour,
                ScriptClassName = "TMP_FontAsset",
                ScriptNamespace = "TMPro",
                Properties = new Dictionary<string, object?> { [TextMeshProPreviewProvider.SerializedFieldsPropertyKey] = tmpFields }
            };

            var fontRes = await runner.ExecuteAsync(new PreviewResolutionRequest(tmpId, AssetObject: tmpMb), tmpCap, host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, fontRes.Status);
            Assert.Equal(TextMeshProPreviewProvider.DefaultProviderId, fontRes.ProviderId);
            Assert.Equal(PreviewSurfaceKind.Texture, fontRes.SurfaceKind);
            var fontPayload = Assert.IsType<TextMeshProPreviewPayload>(host.LastPresentation!.Payload);
            Assert.Equal(TmpAssetKind.FontAsset, fontPayload.Kind);
            Assert.False(fontPayload.DegradedToMonoBehaviourTree);
            Assert.NotNull(fontPayload.AtlasBitmap);
            Assert.Contains("Roboto", fontPayload.InfoText);

            var missingAtlasFields = new OrderedDictionary
            {
                ["m_Name"] = "MissingAtlas SDF",
                ["m_FaceInfo"] = new OrderedDictionary { ["m_FamilyName"] = "MissingFont", ["m_PointSize"] = 36f },
                ["atlas"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = 9999L }
            };
            var missingId = CreateIdentity("CAB-tmp-test#203", ClassIDType.MonoBehaviour, "MissingAtlas SDF");
            var missingCap = new PreviewCapabilityContext
            {
                Identity = missingId,
                AssetObject = tmpMb,
                ClassId = ClassIDType.MonoBehaviour,
                ScriptClassName = "TMP_FontAsset",
                Properties = new Dictionary<string, object?> { [TextMeshProPreviewProvider.SerializedFieldsPropertyKey] = missingAtlasFields }
            };

            var degradedRes = await runner.ExecuteAsync(new PreviewResolutionRequest(missingId, AssetObject: tmpMb), missingCap, host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, degradedRes.Status);
            Assert.Equal(PreviewSurfaceKind.MonoBehaviour, degradedRes.SurfaceKind);
            var degradedPayload = Assert.IsType<TextMeshProPreviewPayload>(host.LastPresentation!.Payload);
            Assert.True(degradedPayload.DegradedToMonoBehaviourTree);
            Assert.NotNull(degradedPayload.FallbackTree);
            Assert.Contains(degradedRes.Diagnostics, d => d.Code == "TMP_ATLAS_MISSING");

            var spriteFields = new OrderedDictionary
            {
                ["m_Name"] = "EmojiSprites",
                ["spriteSheet"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = 200L },
                ["m_SpriteGlyphTable"] = new List<object>
                {
                    new OrderedDictionary
                    {
                        ["name"] = "smile",
                        ["unicode"] = 0x1F600,
                        ["m_Scale"] = 1.0f,
                        ["m_GlyphRect"] = new OrderedDictionary { ["m_X"] = 0f, ["m_Y"] = 0f, ["m_Width"] = 4f, ["m_Height"] = 4f }
                    }
                }
            };
            var spriteId = CreateIdentity("CAB-tmp-test#204", ClassIDType.MonoBehaviour, "EmojiSprites");
            var spriteCap = new PreviewCapabilityContext
            {
                Identity = spriteId,
                AssetObject = tmpMb,
                ClassId = ClassIDType.MonoBehaviour,
                ScriptClassName = "TMP_SpriteAsset",
                Properties = new Dictionary<string, object?> { [TextMeshProPreviewProvider.SerializedFieldsPropertyKey] = spriteFields }
            };
            var spriteRes = await runner.ExecuteAsync(new PreviewResolutionRequest(spriteId, AssetObject: tmpMb), spriteCap, host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, spriteRes.Status);
            Assert.Equal(PreviewSurfaceKind.Texture, spriteRes.SurfaceKind);
            var spritePayload = Assert.IsType<TextMeshProPreviewPayload>(host.LastPresentation!.Payload);
            Assert.Equal(TmpAssetKind.SpriteAsset, spritePayload.Kind);
            Assert.NotNull(spritePayload.AtlasBitmap);
            Assert.Single(spritePayload.SpriteInfo!.Glyphs);

            var sceneTextFields = new OrderedDictionary
            {
                ["m_text"] = "Press Start",
                ["m_fontSize"] = 32f,
                ["m_fontColor"] = new OrderedDictionary { ["r"] = 1f, ["g"] = 0.5f, ["b"] = 0f, ["a"] = 1f }
            };
            var sceneId = CreateIdentity("CAB-tmp-test#205", ClassIDType.MonoBehaviour, "TitleLabel");
            var sceneCap = new PreviewCapabilityContext
            {
                Identity = sceneId,
                AssetObject = tmpMb,
                ClassId = ClassIDType.MonoBehaviour,
                ScriptClassName = "TextMeshProUGUI",
                Properties = new Dictionary<string, object?> { [TextMeshProPreviewProvider.SerializedFieldsPropertyKey] = sceneTextFields }
            };
            var sceneRes = await runner.ExecuteAsync(new PreviewResolutionRequest(sceneId, AssetObject: tmpMb), sceneCap, host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, sceneRes.Status);
            Assert.Equal(PreviewSurfaceKind.UiCanvas, sceneRes.SurfaceKind);
            var scenePayload = Assert.IsType<TextMeshProPreviewPayload>(host.LastPresentation!.Payload);
            Assert.Equal(TmpAssetKind.SceneTextComponent, scenePayload.Kind);
            Assert.Contains("Press Start", scenePayload.InfoText);
        }

        [Fact]
        public async Task AudioAndVideoProviders_PrepareWaveformAndHandleVideoClipVideoPlayerAndMovieTexture()
        {
            var registry = CreatePart1Registry();
            using var lifecycle = new PreviewLifecycleCoordinator();
            var runner = new PreviewPipelineRunner(registry, lifecycle);
            var host = new CapturingSurfaceHost();

            var wavBytes = BuildPcm16MonoWavBytes(sampleRate: 8000, sampleCount: 800);
            var clip = CreateSyntheticAudioClip("BattleTheme", wavBytes, channels: 1, frequency: 8000, bitsPerSample: 16);
            var audioId = CreateIdentity("audio#1", ClassIDType.AudioClip, clip.m_Name);
            var audioRes = await runner.ExecuteAsync(
                new PreviewResolutionRequest(audioId, AssetObject: clip),
                PreviewCoordinator.BuildCapabilityContext(clip, identity: audioId),
                host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, audioRes.Status);
            Assert.Equal(AudioClipPreviewProvider.DefaultProviderId, audioRes.ProviderId);
            Assert.Equal(PreviewSurfaceKind.Audio, audioRes.SurfaceKind);
            var audioPayload = Assert.IsType<AudioPreviewPayload>(host.LastPresentation!.Payload);
            Assert.True(audioPayload.HasPlayableAudio);
            Assert.NotEmpty(audioPayload.WaveformPeaks);
            Assert.True(await runner.TryApplyInteractiveUpdateAsync(new PreviewInteractiveUpdate(
                PreviewInteractiveUpdate.PlaybackSeek,
                new Dictionary<string, object?> { ["PositionSeconds"] = 0.05 })));
            Assert.True(lifecycle.SuspendActiveSession());
            Assert.True(lifecycle.ResumeActiveSession());

            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "CAB-video-test");
            var mp4Header = new byte[] { 0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'m', (byte)'p', (byte)'4', (byte)'2', 0, 0, 0, 0, (byte)'m', (byte)'p', (byte)'4', (byte)'2', (byte)'i', (byte)'s', (byte)'o', (byte)'m' };
            var videoClip = CreateSyntheticVideoClip(sf, pathId: 300, name: "IntroMovie", rawBytes: mp4Header);
            RegisterObject(sf, videoClip, pathId: 300);

            var videoPlayerWithClip = CreateSyntheticVideoPlayer(sf, pathId: 301, clipPathId: 300, source: 0, url: string.Empty);
            var vpId = CreateIdentity("CAB-video-test#301", ClassIDType.VideoPlayer, "IntroPlayer");
            var vpRes = await runner.ExecuteAsync(
                new PreviewResolutionRequest(vpId, AssetObject: videoPlayerWithClip),
                PreviewCoordinator.BuildCapabilityContext(videoPlayerWithClip, identity: vpId),
                host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, vpRes.Status);
            Assert.Equal(VideoPreviewProvider.DefaultProviderId, vpRes.ProviderId);
            Assert.Equal(PreviewSurfaceKind.Video, vpRes.SurfaceKind);
            var vpPayload = Assert.IsType<VideoPreviewPayload>(host.LastPresentation!.Payload);
            Assert.True(vpPayload.HasPlayableMedia);
            Assert.Same(videoClip, vpPayload.VideoClip);

            var videoPlayerUrl = CreateSyntheticVideoPlayer(sf, pathId: 302, clipPathId: 0, source: 1, url: "https://example.invalid/stream.mp4");
            var vpUrlId = CreateIdentity("CAB-video-test#302", ClassIDType.VideoPlayer, "UrlPlayer");
            var vpUrlRes = await runner.ExecuteAsync(
                new PreviewResolutionRequest(vpUrlId, AssetObject: videoPlayerUrl),
                PreviewCoordinator.BuildCapabilityContext(videoPlayerUrl, identity: vpUrlId),
                host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, vpUrlRes.Status);
            Assert.Equal(PreviewSurfaceKind.Text, vpUrlRes.SurfaceKind);
            Assert.Contains("https://example.invalid/stream.mp4", host.LastPresentation!.TextContent);
            Assert.Contains(vpUrlRes.Diagnostics, d => d.Code == "VIDEO_PLAYER_NO_CLIP");

            var emptyMovie = CreateSyntheticMovieTexture("EmptyMovie", Array.Empty<byte>());
            var movieId = CreateIdentity("movie#1", ClassIDType.MovieTexture, emptyMovie.m_Name);
            var movieRes = await runner.ExecuteAsync(
                new PreviewResolutionRequest(movieId, AssetObject: emptyMovie),
                PreviewCoordinator.BuildCapabilityContext(emptyMovie, identity: movieId),
                host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, movieRes.Status);
            Assert.Equal(PreviewSurfaceKind.Text, movieRes.SurfaceKind);
            Assert.Contains(movieRes.Diagnostics, d => d.Code == "MOVIE_TEXTURE_EMPTY");
        }

        [Fact]
        public async Task ScriptableObjectMonoBehaviourMonoScriptAndUiToolkitProviders_BuildStructuredPresentations()
        {
            var registry = CreatePart1Registry();
            using var lifecycle = new PreviewLifecycleCoordinator();
            var runner = new PreviewPipelineRunner(registry, lifecycle);
            var host = new CapturingSurfaceHost();

            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "CAB-structured-test");

            var soScript = CreateSyntheticMonoScript(sf, pathId: 400, className: "GameBalanceConfig", ns: "Game.Data", assembly: "Assembly-CSharp.dll");
            RegisterObject(sf, soScript, pathId: 400);

            var soAsset = CreateSyntheticMonoBehaviour(sf, pathId: 401, name: "DefaultBalance", scriptPathId: 400, gameObjectPathId: 0);
            var soFields = new OrderedDictionary
            {
                ["m_Name"] = "DefaultBalance",
                ["maxHealth"] = 250,
                ["critMultiplier"] = 1.75f
            };
            var soId = CreateIdentity("CAB-structured-test#401", ClassIDType.MonoBehaviour, soAsset.m_Name);
            var soCap = new PreviewCapabilityContext
            {
                Identity = soId,
                AssetObject = soAsset,
                ClassId = ClassIDType.MonoBehaviour,
                ScriptClassName = soScript.m_ClassName,
                ScriptNamespace = soScript.m_Namespace,
                ScriptAssemblyName = soScript.m_AssemblyName,
                Properties = new Dictionary<string, object?> { [StructuredMonoBehaviourSupport.SerializedFieldsPropertyKey] = soFields }
            };
            var soRes = await runner.ExecuteAsync(new PreviewResolutionRequest(soId, AssetObject: soAsset), soCap, host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, soRes.Status);
            Assert.Equal(ScriptableObjectPreviewProvider.DefaultProviderId, soRes.ProviderId);
            Assert.Equal(PreviewSurfaceKind.MonoBehaviour, soRes.SurfaceKind);
            Assert.Contains("ScriptableObject", host.LastPresentation!.Badges);
            Assert.Contains("Game.Data.GameBalanceConfig", host.LastPresentation.Subtitle);
            Assert.Contains("Assembly-CSharp.dll", host.LastPresentation.Subtitle);
            Assert.True((bool)host.LastPresentation.Properties["IsScriptableObject"]!);
            Assert.Contains("\"maxHealth\": 250", host.LastPresentation.TextContent);

            var sceneMb = CreateSyntheticMonoBehaviour(sf, pathId: 402, name: "PlayerController", scriptPathId: 400, gameObjectPathId: 999);
            var mbId = CreateIdentity("CAB-structured-test#402", ClassIDType.MonoBehaviour, sceneMb.m_Name);
            var mbCap = PreviewCoordinator.BuildCapabilityContext(sceneMb, identity: mbId);
            var mbRes = await runner.ExecuteAsync(new PreviewResolutionRequest(mbId, AssetObject: sceneMb), mbCap, host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, mbRes.Status);
            Assert.Equal(MonoBehaviourPreviewProvider.DefaultProviderId, mbRes.ProviderId);
            Assert.False((bool)host.LastPresentation!.Properties["IsScriptableObject"]!);

            var msId = CreateIdentity("CAB-structured-test#400", ClassIDType.MonoScript, soScript.m_ClassName);
            var msRes = await runner.ExecuteAsync(
                new PreviewResolutionRequest(msId, AssetObject: soScript),
                PreviewCoordinator.BuildCapabilityContext(soScript, identity: msId),
                host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, msRes.Status);
            Assert.Equal(MonoScriptPreviewProvider.DefaultProviderId, msRes.ProviderId);
            Assert.Equal(PreviewSurfaceKind.Text, msRes.SurfaceKind);
            Assert.True((bool)host.LastPresentation!.Properties["IsScript"]!);
            Assert.Contains("GameBalanceConfig", host.LastPresentation.TextContent);

            var vtaScript = CreateSyntheticMonoScript(sf, pathId: 410, className: "VisualTreeAsset", ns: "UnityEngine.UIElements", assembly: "UnityEngine.UIElementsModule.dll");
            RegisterObject(sf, vtaScript, pathId: 410);
            var vtaMb = CreateSyntheticMonoBehaviour(sf, pathId: 411, name: "InventoryPanel", scriptPathId: 410, gameObjectPathId: 0);
            var vtaFields = new OrderedDictionary
            {
                ["m_Usings"] = new List<object>
                {
                    new OrderedDictionary { ["alias"] = "ItemSlot", ["path"] = "Assets/UI/ItemSlot.uxml" }
                },
                ["m_VisualElementAssets"] = new List<object>
                {
                    new OrderedDictionary
                    {
                        ["m_Id"] = 1,
                        ["m_ParentId"] = 0,
                        ["m_OrderInDocument"] = 0,
                        ["m_FullTypeName"] = "UnityEngine.UIElements.VisualElement",
                        ["m_Name"] = "root-container",
                        ["m_Classes"] = new[] { "panel", "dark-theme" },
                        ["m_StylesheetPaths"] = new[] { "Assets/UI/Inventory.uss" }
                    },
                    new OrderedDictionary
                    {
                        ["m_Id"] = 2,
                        ["m_ParentId"] = 1,
                        ["m_OrderInDocument"] = 1,
                        ["m_FullTypeName"] = "UnityEngine.UIElements.Label",
                        ["m_Name"] = "header-title",
                        ["m_Text"] = "Inventory"
                    }
                },
                ["m_TemplateAssets"] = new List<object>
                {
                    new OrderedDictionary
                    {
                        ["m_Id"] = 3,
                        ["m_ParentId"] = 1,
                        ["m_OrderInDocument"] = 2,
                        ["m_TemplateAlias"] = "ItemSlot",
                        ["m_Name"] = "slot-0"
                    }
                }
            };
            var vtaId = CreateIdentity("CAB-structured-test#411", ClassIDType.MonoBehaviour, vtaMb.m_Name);
            var vtaCap = new PreviewCapabilityContext
            {
                Identity = vtaId,
                AssetObject = vtaMb,
                ClassId = ClassIDType.MonoBehaviour,
                ScriptClassName = "VisualTreeAsset",
                ScriptNamespace = "UnityEngine.UIElements",
                Properties = new Dictionary<string, object?> { [StructuredMonoBehaviourSupport.SerializedFieldsPropertyKey] = vtaFields }
            };
            var vtaRes = await runner.ExecuteAsync(new PreviewResolutionRequest(vtaId, AssetObject: vtaMb), vtaCap, host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, vtaRes.Status);
            Assert.Equal(UiToolkitPreviewProvider.DefaultProviderId, vtaRes.ProviderId);
            Assert.Equal(PreviewSurfaceKind.UiToolkit, vtaRes.SurfaceKind);
            var vtaPayload = Assert.IsType<UiToolkitPreviewPayload>(host.LastPresentation!.Payload);
            Assert.Equal(UiToolkitAssetKind.VisualTreeAsset, vtaPayload.Kind);
            Assert.Equal(3, vtaPayload.ElementCount);
            Assert.Contains("<ui:VisualElement name=\"root-container\" class=\"panel dark-theme\">", vtaPayload.FormattedContent);
            Assert.Contains("<ui:Label name=\"header-title\" text=\"Inventory\" />", vtaPayload.FormattedContent);
            Assert.Contains("<ui:Instance template=\"ItemSlot\" name=\"slot-0\" />", vtaPayload.FormattedContent);

            var ussFields = new OrderedDictionary
            {
                ["m_Strings"] = new[] { "center" },
                ["m_Dimensions"] = new List<object>
                {
                    new OrderedDictionary { ["unit"] = 1, ["value"] = 16f }
                },
                ["m_Colors"] = new List<object>
                {
                    new OrderedDictionary { ["r"] = 0.2f, ["g"] = 0.4f, ["b"] = 0.8f, ["a"] = 1f }
                },
                ["m_ComplexSelectors"] = new List<object>
                {
                    new OrderedDictionary
                    {
                        ["ruleIndex"] = 0,
                        ["m_Selectors"] = new List<object>
                        {
                            new OrderedDictionary
                            {
                                ["m_PreviousRelationship"] = 0,
                                ["m_Parts"] = new List<object>
                                {
                                    new OrderedDictionary { ["m_Type"] = 3, ["m_Value"] = "panel" }
                                }
                            }
                        }
                    }
                },
                ["m_Rules"] = new List<object>
                {
                    new OrderedDictionary
                    {
                        ["m_Properties"] = new List<object>
                        {
                            new OrderedDictionary
                            {
                                ["m_Name"] = "padding",
                                ["m_Values"] = new List<object>
                                {
                                    new OrderedDictionary { ["m_ValueType"] = 3, ["valueIndex"] = 0 }
                                }
                            },
                            new OrderedDictionary
                            {
                                ["m_Name"] = "background-color",
                                ["m_Values"] = new List<object>
                                {
                                    new OrderedDictionary { ["m_ValueType"] = 4, ["valueIndex"] = 0 }
                                }
                            }
                        }
                    }
                }
            };
            var ussId = CreateIdentity("CAB-structured-test#412", ClassIDType.MonoBehaviour, "InventoryTheme");
            var ussCap = new PreviewCapabilityContext
            {
                Identity = ussId,
                AssetObject = vtaMb,
                ClassId = ClassIDType.MonoBehaviour,
                ScriptClassName = "StyleSheet",
                ScriptNamespace = "UnityEngine.UIElements",
                Properties = new Dictionary<string, object?> { [StructuredMonoBehaviourSupport.SerializedFieldsPropertyKey] = ussFields }
            };
            var ussRes = await runner.ExecuteAsync(new PreviewResolutionRequest(ussId, AssetObject: vtaMb), ussCap, host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, ussRes.Status);
            Assert.Equal(PreviewSurfaceKind.UiToolkit, ussRes.SurfaceKind);
            var ussPayload = Assert.IsType<UiToolkitPreviewPayload>(host.LastPresentation!.Payload);
            Assert.Equal(UiToolkitAssetKind.StyleSheet, ussPayload.Kind);
            Assert.Equal(1, ussPayload.RuleCount);
            Assert.Single(ussPayload.ColorSwatches);
            Assert.Contains(".panel {", ussPayload.FormattedContent);
            Assert.Contains("padding: 16px;", ussPayload.FormattedContent);
            Assert.Contains("#3366CC", ussPayload.FormattedContent);

            var rawUssText = CreateSyntheticTextAsset("Button.uss", Encoding.UTF8.GetBytes(".btn { color: #FF8800; background-color: #112233; }"));
            var rawUssId = CreateIdentity("ta#btn-uss", ClassIDType.TextAsset, "Button.uss", "assets/ui/button.uss");
            var rawUssRes = await runner.ExecuteAsync(
                new PreviewResolutionRequest(rawUssId, AssetObject: rawUssText),
                PreviewCoordinator.BuildCapabilityContext(rawUssText, identity: rawUssId),
                host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, rawUssRes.Status);
            Assert.Equal(UiToolkitPreviewProvider.DefaultProviderId, rawUssRes.ProviderId);
            var rawUssPayload = Assert.IsType<UiToolkitPreviewPayload>(host.LastPresentation!.Payload);
            Assert.Equal(2, rawUssPayload.ColorSwatches.Count);
        }

        [Fact]
        public async Task TerrainDataAndTerrainComponent_BuildHeightmapSnapshotAndDegradeCleanlyWhenEmpty()
        {
            var registry = CreatePart1Registry();
            using var lifecycle = new PreviewLifecycleCoordinator();
            var runner = new PreviewPipelineRunner(registry, lifecycle);
            var host = new CapturingSurfaceHost();

            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "CAB-terrain-preview");

            var terrainData = CreateSyntheticTerrainData(sf, pathId: 500, name: "HighlandValley", gridResolution: 5, withHeights: true);
            RegisterObject(sf, terrainData, pathId: 500);

            var tdId = CreateIdentity("CAB-terrain-preview#500", ClassIDType.TerrainData, terrainData.m_Name);
            var tdRes = await runner.ExecuteAsync(
                new PreviewResolutionRequest(tdId, AssetObject: terrainData),
                PreviewCoordinator.BuildCapabilityContext(terrainData, identity: tdId),
                host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, tdRes.Status);
            Assert.Equal(TerrainDataPreviewProvider.DefaultProviderId, tdRes.ProviderId);
            Assert.Equal(PreviewSurfaceKind.Terrain, tdRes.SurfaceKind);
            var tdPayload = Assert.IsType<TerrainPreviewPayload>(host.LastPresentation!.Payload);
            Assert.True(tdPayload.HasRenderableGeometry);
            Assert.NotNull(tdPayload.Snapshot);
            Assert.True(tdPayload.VertexCount >= 25);
            Assert.True(tdPayload.TriangleCount >= 32);
            Assert.Equal(1, tdPayload.Summary.SplatLayerCount);
            Assert.Equal(2, tdPayload.Summary.TreeInstanceCount);

            var terrainComp = CreateSyntheticTerrainComponent(sf, pathId: 501, terrainDataPathId: 500);
            var compId = CreateIdentity("CAB-terrain-preview#501", ClassIDType.Terrain, "TerrainComponent");
            var compRes = await runner.ExecuteAsync(
                new PreviewResolutionRequest(compId, AssetObject: terrainComp),
                PreviewCoordinator.BuildCapabilityContext(terrainComp, identity: compId),
                host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, compRes.Status);
            Assert.Equal(TerrainDataPreviewProvider.DefaultProviderId, compRes.ProviderId);
            var compPayload = Assert.IsType<TerrainPreviewPayload>(host.LastPresentation!.Payload);
            Assert.True(compPayload.HasRenderableGeometry);
            Assert.True(compPayload.Summary.FromTerrainComponent);

            var emptyTerrain = CreateSyntheticTerrainData(sf, pathId: 502, name: "EmptyTerrain", gridResolution: 0, withHeights: false);
            var emptyId = CreateIdentity("CAB-terrain-preview#502", ClassIDType.TerrainData, emptyTerrain.m_Name);
            var emptyRes = await runner.ExecuteAsync(
                new PreviewResolutionRequest(emptyId, AssetObject: emptyTerrain),
                PreviewCoordinator.BuildCapabilityContext(emptyTerrain, identity: emptyId),
                host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, emptyRes.Status);
            var emptyPayload = Assert.IsType<TerrainPreviewPayload>(host.LastPresentation!.Payload);
            Assert.False(emptyPayload.HasRenderableGeometry);
            Assert.Null(emptyPayload.Snapshot);
            Assert.Contains(emptyRes.Diagnostics, d => d.Code == "TERRAIN_HEIGHTMAP_UNAVAILABLE");
        }

        [Fact]
        public async Task SkinnedMeshPreviewProvider_ResolvesMeshMaterialsBonesBlendShapesAndSupportsWeightUpdates()
        {
            var registry = CreatePart1Registry();
            using var lifecycle = new PreviewLifecycleCoordinator();
            var runner = new PreviewPipelineRunner(registry, lifecycle);
            var host = new CapturingSurfaceHost();

            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "CAB-skinned-preview");

            var mesh = CreateSyntheticSkinnedTriangleMesh(sf, pathId: 600, name: "AvatarBodyMesh");
            RegisterObject(sf, mesh, pathId: 600);

            var mat = CreateSyntheticMaterial(sf, pathId: 601, name: "AvatarSkinMat");
            RegisterObject(sf, mat, pathId: 601);

            var rootBoneGo = CreateSyntheticGameObject(sf, pathId: 602, name: "Hips");
            RegisterObject(sf, rootBoneGo, pathId: 602);
            var rootBoneTr = CreateSyntheticTransform(sf, pathId: 603, gameObjectPathId: 602);
            RegisterObject(sf, rootBoneTr, pathId: 603);

            var smr = CreateSyntheticSkinnedMeshRenderer(
                sf,
                pathId: 604,
                meshPathId: 600,
                materialPathIds: new[] { 601L },
                bonePathIds: new[] { 603L, 603L },
                rootBonePathId: 603L,
                blendShapeWeights: new[] { 42.5f, 0.0f });
            RegisterObject(sf, smr, pathId: 604);

            var smrId = CreateIdentity("CAB-skinned-preview#604", ClassIDType.SkinnedMeshRenderer, "AvatarBody");
            var res = await runner.ExecuteAsync(
                new PreviewResolutionRequest(smrId, AssetObject: smr),
                PreviewCoordinator.BuildCapabilityContext(smr, identity: smrId),
                host);

            Assert.Equal(PreviewExecutionStatus.Succeeded, res.Status);
            Assert.Equal(SkinnedMeshPreviewProvider.DefaultProviderId, res.ProviderId);
            Assert.Equal(PreviewSurfaceKind.Mesh3D, res.SurfaceKind);

            var presentation = host.LastPresentation!;
            var payload = Assert.IsType<SkinnedMeshPreviewPayload>(presentation.Payload);
            Assert.True(payload.HasRenderableMesh);
            Assert.NotNull(payload.Snapshot);
            Assert.Equal(2, payload.BoneCount);
            Assert.Equal(2, payload.ResolvedBoneCount);
            Assert.Equal("Hips", payload.RootBoneName);
            Assert.Equal(2, payload.BlendShapes.Count);
            Assert.Equal("Smile", payload.BlendShapes[0].Name);
            Assert.Equal(42.5f, payload.BlendShapes[0].Weight);
            Assert.Equal(1, presentation.Properties["ActiveBlendShapeCount"]);

            bool weightUpdated = await runner.TryApplyInteractiveUpdateAsync(new PreviewInteractiveUpdate(
                PreviewInteractiveUpdate.BlendShapeWeight,
                new Dictionary<string, object?> { ["Name"] = "Blink", ["Weight"] = 85.0f }));
            Assert.True(weightUpdated);
            var updatedPayload = Assert.IsType<SkinnedMeshPreviewPayload>(host.LastPresentation!.Payload);
            Assert.Equal(85.0f, updatedPayload.BlendShapes[1].Weight);
            Assert.Equal(2, host.LastPresentation!.Properties["ActiveBlendShapeCount"]);

            var brokenSmr = CreateSyntheticSkinnedMeshRenderer(
                sf,
                pathId: 605,
                meshPathId: 9999L,
                materialPathIds: Array.Empty<long>(),
                bonePathIds: Array.Empty<long>(),
                rootBonePathId: 0,
                blendShapeWeights: Array.Empty<float>());
            var brokenId = CreateIdentity("CAB-skinned-preview#605", ClassIDType.SkinnedMeshRenderer, "MissingMeshSmr");
            var degradedRes = await runner.ExecuteAsync(
                new PreviewResolutionRequest(brokenId, AssetObject: brokenSmr),
                PreviewCoordinator.BuildCapabilityContext(brokenSmr, identity: brokenId),
                host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, degradedRes.Status);
            var degradedPayload = Assert.IsType<SkinnedMeshPreviewPayload>(host.LastPresentation!.Payload);
            Assert.False(degradedPayload.HasRenderableMesh);
            Assert.Contains(degradedRes.Diagnostics, d => d.Code == "SKINNED_MESH_UNAVAILABLE");
        }

        [Fact]
        public async Task PreviewCoordinator_RunPrefabOrGameObject3DPreviewAsync_CancelsWaitWithout5SecondDeadlock()
        {
            using var am = new AssetsManager();
            var sf = CreateSyntheticSerializedFile(am, "CAB-deadlock-test");
            var mesh = CreateSyntheticSkinnedTriangleMesh(sf, pathId: 700, name: "BoxMesh");
            RegisterObject(sf, mesh, pathId: 700);
            var go = CreateSyntheticGameObject(sf, pathId: 701, name: "BoxRoot");
            var mf = (MeshFilter)RuntimeHelpers.GetUninitializedObject(typeof(MeshFilter));
            mf.assetsFile = sf;
            mf.m_PathID = 702;
            mf.type = ClassIDType.MeshFilter;
            mf.m_Mesh = new PPtr<Mesh>(0, 700, sf);
            var mat = CreateSyntheticMaterial(sf, pathId: 704, name: "BoxMat");
            RegisterObject(sf, mat, pathId: 704);
            var mr = (MeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(MeshRenderer));
            mr.assetsFile = sf;
            mr.m_PathID = 703;
            mr.type = ClassIDType.MeshRenderer;
            mr.m_Materials = [new PPtr<Material>(0, 704, sf)];
            go.m_MeshFilter = mf;
            go.m_MeshRenderer = mr;
            go.m_Components = new[]
            {
                new PPtr<Component>(0, 702, sf),
                new PPtr<Component>(0, 703, sf)
            };
            RegisterObject(sf, go, pathId: 701);
            RegisterObject(sf, mf, pathId: 702);
            RegisterObject(sf, mr, pathId: 703);

            var assetItem = new AssetItem(go);
            var coordinator = new PreviewCoordinator();
            using var cts = new CancellationTokenSource();
            var renderReadyReached = new TaskCompletionSource<Action>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool streamedTextures = false;

            var ctx = new Prefab3DPreviewPrepareContext(
                AssetItem: assetItem,
                DirectGameObject: go,
                PrefabAsset: null,
                FbxHeader: string.Empty,
                IncludeInfo: false,
                CacheFolder: null,
                CacheSignature: null,
                ResolvePPtr: static (_, _) => null,
                ResolveScene3DAssetItem: static (_, _, _, _) => null,
                ResolveAssetForPreview: static _ => null,
                EnsureLocalHierarchyObjectsLoadedForFile: static _ => { },
                TraverseGameObjectHierarchy: static (root, gos, visited, _, _, _) =>
                {
                    if (visited.Add(root))
                    {
                        gos.Add(root);
                    }
                },
                FindMaterialHandleForPPtr: static (_, _) => null,
                ResolveSemanticRelationHandleForPreview: static _ => null,
                ResolveUnifiedPbrSurfaceForMaterial: static (_, _, _, _) => new Scene3DResolvedSurface(
                    new System.Numerics.Vector4(1, 1, 1, 1),
                    "tex#synthetic",
                    new System.Numerics.Vector4(1, 1, 0, 0),
                    false,
                    "Mat"),
                TryLoadResolvedMeshMaterialsForPreview: static (_, _) => new List<ResolvedMeshSubMeshMaterial>(),
                BuildUnifiedPbrSurfaceFromResolvedSlot: static (_, _, _, _) => new Scene3DResolvedSurface(
                    new System.Numerics.Vector4(1, 1, 1, 1),
                    "tex#synthetic",
                    new System.Numerics.Vector4(1, 1, 0, 0),
                    false,
                    "Mat"),
                FormatPrefabCore: static (_, _) => string.Empty,
                TryOpenUiOrParticlePreviewForNonMeshGameObject: static (_, _) => false);

            var sw = Stopwatch.StartNew();
            var runTask = coordinator.RunPrefabOrGameObject3DPreviewAsync(
                ctx,
                isStillCurrent: () => !cts.IsCancellationRequested,
                logError: static _ => { },
                onRenderableReady: (_, signalLoaded) => renderReadyReached.TrySetResult(signalLoaded),
                streamTexturesToGpu: (_, _) => streamedTextures = true,
                onTextFallback: static (_, _, _) => { },
                token: cts.Token);

            var deferredSignal = await renderReadyReached.Task.WaitAsync(TimeSpan.FromSeconds(3));
            cts.Cancel();
            await runTask.WaitAsync(TimeSpan.FromSeconds(2));
            sw.Stop();

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Cancelled wait should exit immediately without 5s block, took {sw.Elapsed}.");
            Assert.False(streamedTextures);

            // Calling the late UI signal after disposal must not throw ObjectDisposedException.
            var lateException = Record.Exception(() => deferredSignal());
            Assert.Null(lateException);
        }

        [Fact]
        public async Task TextureAudioAndScriptProviders_PreferInteractiveHostDecode_SkipsRedundantDecodeAndEliminatesBitmapCopies()
        {
            var registry = CreatePart1Registry();
            using var lifecycle = new PreviewLifecycleCoordinator();
            var runner = new PreviewPipelineRunner(registry, lifecycle);
            var host = new CapturingSurfaceHost();

            // 1) Headless Texture2D (ChannelMask.All): single-copy ownership without 4x bitmap duplication.
            var tex = CreateSyntheticRgba32Texture("SingleCopyTex", width: 8, height: 8, mipCount: 1, r: 100, g: 150, b: 200, a: 255);
            var texId = CreateIdentity("tex#single", ClassIDType.Texture2D, tex.m_Name);
            var headlessRes = await runner.ExecuteAsync(
                new PreviewResolutionRequest(texId, AssetObject: tex),
                PreviewCoordinator.BuildCapabilityContext(tex, identity: texId),
                host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, headlessRes.Status);
            var headlessPayload = Assert.IsType<TexturePreviewPayload>(host.LastPresentation!.Payload);
            Assert.NotNull(headlessPayload.Bitmap);
            Assert.False(headlessPayload.OwnsBitmap);
            Assert.Equal(8L * 8L * 4L, host.LastPresentation.EstimatedMemory.UnmanagedBitmapBytes);

            // 2) Interactive host decode option skips CPU Texture2D decode completely.
            var interactiveOptions = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [PreviewPipelineOptionKeys.PreferInteractiveHostDecode] = true
            };
            var interactiveRes = await runner.ExecuteAsync(
                new PreviewResolutionRequest(texId, AssetObject: tex, ForceReload: true, Options: interactiveOptions),
                PreviewCoordinator.BuildCapabilityContext(tex, identity: texId),
                host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, interactiveRes.Status);
            var interactivePayload = Assert.IsType<TexturePreviewPayload>(host.LastPresentation!.Payload);
            Assert.Same(tex, interactivePayload.Texture);
            Assert.Null(interactivePayload.Bitmap);
            Assert.Equal("texture-interactive-host", interactiveRes.SourceKind);
            Assert.Equal(0L, host.LastPresentation.EstimatedMemory.UnmanagedBitmapBytes);

            // 3) Interactive host decode option skips AudioClip PCM decode.
            var clip = (AudioClip)RuntimeHelpers.GetUninitializedObject(typeof(AudioClip));
            clip.type = ClassIDType.AudioClip;
            clip.version = [2022, 3, 20, 1];
            clip.m_Name = "DeferredClip";
            clip.m_Channels = 2;
            clip.m_Frequency = 48000;
            clip.m_BitsPerSample = 16;
            clip.m_Length = 3.5f;
            clip.m_Size = 1024;
            clip.m_CompressionFormat = AudioCompressionFormat.PCM;
            var audioId = CreateIdentity("audio#deferred", ClassIDType.AudioClip, clip.m_Name);
            var audioRes = await runner.ExecuteAsync(
                new PreviewResolutionRequest(audioId, AssetObject: clip, Options: interactiveOptions),
                PreviewCoordinator.BuildCapabilityContext(clip, identity: audioId),
                host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, audioRes.Status);
            var audioPayload = Assert.IsType<AudioPreviewPayload>(host.LastPresentation!.Payload);
            Assert.Same(clip, audioPayload.AudioClip);
            Assert.Null(audioPayload.DecodedSource);
            Assert.Equal("audio-interactive-host", audioRes.SourceKind);

            // 4) Interactive host decode option skips throwaway ScriptViewerService decompilation on MonoScript.
            var script = (MonoScript)RuntimeHelpers.GetUninitializedObject(typeof(MonoScript));
            script.type = ClassIDType.MonoScript;
            script.m_Name = "PlayerController";
            script.m_ClassName = "PlayerController";
            script.m_Namespace = "Game.Core";
            script.m_AssemblyName = "Assembly-CSharp.dll";
            var scriptId = CreateIdentity("script#deferred", ClassIDType.MonoScript, script.m_Name);
            var scriptRes = await runner.ExecuteAsync(
                new PreviewResolutionRequest(scriptId, AssetObject: script, Options: interactiveOptions),
                PreviewCoordinator.BuildCapabilityContext(script, identity: scriptId),
                host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, scriptRes.Status);
            var scriptPayload = Assert.IsType<MonoScriptPreviewPayload>(host.LastPresentation!.Payload);
            Assert.Same(script, scriptPayload.MonoScript);
            Assert.Null(scriptPayload.DecompilationResult);
            Assert.Equal("monoscript-interactive-host", scriptRes.SourceKind);

            lifecycle.ReleaseActiveSession();
        }

        [Fact]
        public async Task TextAssetTextMeshProAndMonoBehaviourProviders_HandleNullAssetItemSceneTextFallbackAndPPtrResolution()
        {
            var registry = CreatePart1Registry();
            using var lifecycle = new PreviewLifecycleCoordinator();
            var runner = new PreviewPipelineRunner(registry, lifecycle);
            var host = new CapturingSurfaceHost();

            // 1) TextAsset with AssetItem == null must not throw NullReferenceException.
            var textAssetId = CreateIdentity("ta#nullitem", ClassIDType.TextAsset, "NoItemText");
            byte[] utf8Bytes = Encoding.UTF8.GetBytes("{\"hello\":\"world\"}");
            var nullItemRes = await runner.ExecuteAsync(
                new PreviewResolutionRequest(textAssetId, AssetItem: null, AssetObject: null),
                new PreviewCapabilityContext
                {
                    Identity = textAssetId,
                    ClassId = ClassIDType.TextAsset,
                    HeaderBytes = utf8Bytes
                },
                host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, nullItemRes.Status);
            Assert.Contains("hello", host.LastPresentation!.TextContent ?? string.Empty, StringComparison.Ordinal);

            // 2) TextMeshPro SceneTextComponent populates FallbackTree & FallbackJson AND resolves PPtrs.
            var pptrRef = new OrderedDictionary
            {
                ["m_FileID"] = 0,
                ["m_PathID"] = 4242L
            };
            var tmpFields = new OrderedDictionary
            {
                ["m_text"] = "World Space Label",
                ["m_fontSize"] = 24f,
                ["m_fontAsset"] = pptrRef
            };
            var expectedTarget = new AssetReferenceItem
            {
                AssetUniqueId = "font#4242",
                Name = "NotoSansSDF",
                AssetType = ClassIDType.MonoBehaviour,
                TypeName = "MonoBehaviour",
                PathId = 4242L,
                SerializedFileName = "test.assets"
            };
            var services = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [MonoBehaviourPreviewProvider.PPtrResolverServiceKey] =
                    (Func<int, long, AssetReferenceItem?>)((fileId, pathId) => fileId == 0 && pathId == 4242L ? expectedTarget : null)
            };

            var tmpId = CreateIdentity("tmp#scene", ClassIDType.MonoBehaviour, "WorldTmp");
            var tmpCap = new PreviewCapabilityContext
            {
                Identity = tmpId,
                ClassId = ClassIDType.MonoBehaviour,
                ScriptClassName = "TextMeshPro",
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    [TextMeshProPreviewProvider.SerializedFieldsPropertyKey] = tmpFields
                }
            };
            var tmpRes = await runner.ExecuteAsync(new PreviewResolutionRequest(tmpId), tmpCap, host, services);
            Assert.Equal(PreviewExecutionStatus.Succeeded, tmpRes.Status);
            Assert.Equal(TextMeshProPreviewProvider.DefaultProviderId, tmpRes.ProviderId);
            var tmpPayload = Assert.IsType<TextMeshProPreviewPayload>(host.LastPresentation!.Payload);
            Assert.Equal(TmpAssetKind.SceneTextComponent, tmpPayload.Kind);
            Assert.NotNull(tmpPayload.FallbackTree);
            Assert.True(tmpPayload.FallbackTree!.TotalNodeCount > 0);
            Assert.Equal(1, tmpPayload.FallbackTree.PPtrCount);
            Assert.False(string.IsNullOrWhiteSpace(tmpPayload.FallbackJson));

            // 3) MonoBehaviourPreviewProvider uses PPtrResolverServiceKey so PPtr asset navigation works.
            var mbId = CreateIdentity("mb#pptr", ClassIDType.MonoBehaviour, "DialogueHolder");
            var mbFields = new OrderedDictionary
            {
                ["m_Title"] = "Chapter 1",
                ["m_Target"] = pptrRef
            };
            var mbCap = new PreviewCapabilityContext
            {
                Identity = mbId,
                ClassId = ClassIDType.MonoBehaviour,
                ScriptClassName = "DialogueHolder",
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    [StructuredMonoBehaviourSupport.SerializedFieldsPropertyKey] = mbFields
                }
            };
            var mbRes = await runner.ExecuteAsync(new PreviewResolutionRequest(mbId), mbCap, host, services);
            Assert.Equal(PreviewExecutionStatus.Succeeded, mbRes.Status);
            var mbPayload = Assert.IsType<StructuredMonoBehaviourPreviewPayload>(host.LastPresentation!.Payload);
            Assert.Equal(1, mbPayload.TreeResult.PPtrCount);
            var pptrNode = Assert.Single(mbPayload.TreeResult.Roots, n => n.IsPPtr);
            Assert.NotNull(pptrNode.PPtrTarget);
            Assert.Equal("NotoSansSDF", pptrNode.PPtrTarget!.Name);
            Assert.True(pptrNode.IsNavigablePPtr);

            lifecycle.ReleaseActiveSession();
        }

        [Fact]
        public void Part1ProvidersAndPreviewCoordinator_HaveZeroAvaloniaCouplingAndZeroNullableDisable()
        {
            var repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
            var files = new[]
            {
                Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "Preview", "PreviewCoordinator.cs"),
                Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "Preview", "Providers", "TextureAndSpritePreviewProviders.cs"),
                Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "Preview", "Providers", "FontAndTextPreviewProviders.cs"),
                Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "Preview", "Providers", "AudioAndVideoPreviewProviders.cs"),
                Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "Preview", "Providers", "StructuredAndUiToolkitPreviewProviders.cs"),
                Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "Preview", "Providers", "TerrainAndSkinnedMeshPreviewProviders.cs")
            };

            var avaloniaUsingRegex = new Regex(@"^\s*using\s+(?:global::)?Avalonia(?:\.[A-Za-z0-9_]+)?\s*;", RegexOptions.Multiline | RegexOptions.CultureInvariant);

            foreach (var file in files)
            {
                Assert.True(File.Exists(file), $"Expected file missing: {file}");
                var content = File.ReadAllText(file);
                Assert.False(avaloniaUsingRegex.IsMatch(content), $"Provider/coordinator must not import Avalonia: {file}");
                Assert.DoesNotContain("AvaloniaLocator", content, StringComparison.Ordinal);
                Assert.DoesNotContain("Application.Current", content, StringComparison.Ordinal);
                Assert.DoesNotContain("#nullable disable", content, StringComparison.Ordinal);
                Assert.DoesNotContain("MainWindow.", content, StringComparison.Ordinal);
            }
        }

        private static PreviewAssetIdentity CreateIdentity(
            string uniqueId,
            ClassIDType classId,
            string displayName,
            string? containerPath = null) =>
            new(
                ProjectSessionId: "proj-test",
                TabId: "tab-test",
                AssetUniqueId: uniqueId,
                PathId: 1,
                SerializedFileName: "test.assets",
                ClassId: classId,
                DisplayName: displayName,
                ContainerPath: containerPath);

        private static SerializedFile CreateSyntheticSerializedFile(AssetsManager manager, string fileName)
        {
            var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
            sf.assetsManager = manager;
            sf.fileName = fileName;
            sf.fullName = fileName;
            sf.originalPath = fileName;
            sf.version = [2022, 3, 20, 1];
            sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
            sf.Objects = new List<AssetStudio.Object>();
            sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
            sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
            sf.m_Externals = new List<FileIdentifier>();
            sf.m_Objects = new List<ObjectInfo>();
            sf.m_Types = new List<SerializedType>();
            sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
            typeof(SerializedFile)
                .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(sf, new object());
            manager.assetsFileList.Add(sf);
            return sf;
        }

        private static void RegisterObject(SerializedFile sf, AssetStudio.Object obj, long pathId)
        {
            obj.assetsFile = sf;
            obj.m_PathID = pathId;
            sf.Objects.Add(obj);
            sf.ObjectsDic[pathId] = obj;
        }

        private static Texture2D CreateSyntheticRgba32Texture(
            string name,
            int width,
            int height,
            int mipCount,
            byte r,
            byte g,
            byte b,
            byte a)
        {
            var bytes = new List<byte>();
            int w = width;
            int h = height;
            for (int m = 0; m < Math.Max(1, mipCount); m++)
            {
                for (int i = 0; i < w * h; i++)
                {
                    bytes.Add(r);
                    bytes.Add(g);
                    bytes.Add(b);
                    bytes.Add(a);
                }

                w = Math.Max(1, w >> 1);
                h = Math.Max(1, h >> 1);
            }

            var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
            tex.type = ClassIDType.Texture2D;
            tex.version = [2022, 3, 20, 1];
            tex.platform = BuildTarget.StandaloneWindows64;
            tex.m_Name = name;
            tex.m_Width = width;
            tex.m_Height = height;
            tex.m_TextureFormat = TextureFormat.RGBA32;
            tex.m_MipCount = Math.Max(1, mipCount);
            tex.m_MipMap = mipCount > 1;
            tex.m_ImageCount = 1;
            tex.m_TextureDimension = 2;
            tex.m_TextureSettings = new GLTextureSettings();
            tex.image_data = new ResourceReader(bytes.ToArray());
            return tex;
        }

        private static Texture2DArray CreateSyntheticRgba32TextureArray(string name, int width, int height, int slices)
        {
            int perSlice = width * height * 4;
            var bytes = new byte[perSlice * slices];
            for (int s = 0; s < slices; s++)
            {
                byte val = (byte)(60 + s * 80);
                for (int i = 0; i < width * height; i++)
                {
                    int o = s * perSlice + i * 4;
                    bytes[o] = val;
                    bytes[o + 1] = 128;
                    bytes[o + 2] = 200;
                    bytes[o + 3] = 255;
                }
            }

            var arr = (Texture2DArray)RuntimeHelpers.GetUninitializedObject(typeof(Texture2DArray));
            arr.type = ClassIDType.Texture2DArray;
            arr.version = [2022, 3, 20, 1];
            arr.platform = BuildTarget.StandaloneWindows64;
            arr.m_Name = name;
            arr.m_Width = width;
            arr.m_Height = height;
            arr.m_Depth = slices;
            arr.m_MipCount = 1;
            arr.m_TextureFormat = TextureFormat.RGBA32;
            arr.m_DataSize = (uint)bytes.Length;
            arr.m_TextureSettings = new GLTextureSettings();
            arr.image_data = new ResourceReader(bytes);
            typeof(Texture2DArray).GetProperty(nameof(Texture2DArray.IsFormatSupported))!.SetValue(arr, true);
            typeof(Texture2DArray).GetProperty(nameof(Texture2DArray.IsTruncated))!.SetValue(arr, false);
            return arr;
        }

        private static Cubemap CreateSyntheticRgba32Cubemap(string name, int size)
        {
            int faceBytes = size * size * 4;
            var bytes = new byte[faceBytes * 6];
            for (int f = 0; f < 6; f++)
            {
                for (int i = 0; i < size * size; i++)
                {
                    int o = f * faceBytes + i * 4;
                    bytes[o] = (byte)(30 + f * 35);
                    bytes[o + 1] = (byte)(200 - f * 20);
                    bytes[o + 2] = 150;
                    bytes[o + 3] = 255;
                }
            }

            var img = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
            img.type = ClassIDType.Texture2D;
            img.version = [2022, 3, 20, 1];
            img.platform = BuildTarget.StandaloneWindows64;
            img.m_Name = name;
            img.m_Width = size;
            img.m_Height = size;
            img.m_TextureFormat = TextureFormat.RGBA32;
            img.m_MipCount = 1;
            img.m_ImageCount = 6;
            img.m_TextureSettings = new GLTextureSettings();
            img.image_data = new ResourceReader(bytes);

            var cube = (Cubemap)RuntimeHelpers.GetUninitializedObject(typeof(Cubemap));
            cube.type = ClassIDType.Cubemap;
            cube.version = [2022, 3, 20, 1];
            cube.platform = BuildTarget.StandaloneWindows64;
            cube.m_Name = name;
            typeof(Cubemap)
                .GetField("<Image>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(cube, img);
            return cube;
        }

        private static Sprite CreateSyntheticSprite(
            SerializedFile sf,
            long pathId,
            string name,
            long texturePathId,
            KeyValuePair<Guid, long> renderDataKey,
            float x,
            float y,
            float w,
            float h)
        {
            var rect = (Rectf)RuntimeHelpers.GetUninitializedObject(typeof(Rectf));
            rect.x = x;
            rect.y = y;
            rect.width = w;
            rect.height = h;

            var settings = (SpriteSettings)RuntimeHelpers.GetUninitializedObject(typeof(SpriteSettings));
            settings.packed = 1;
            settings.packingMode = SpritePackingMode.Rectangle;
            settings.packingRotation = SpritePackingRotation.None;
            settings.meshType = SpriteMeshType.FullRect;

            var rd = (SpriteRenderData)RuntimeHelpers.GetUninitializedObject(typeof(SpriteRenderData));
            rd.texture = new PPtr<Texture2D>(0, texturePathId, sf);
            rd.textureRect = rect;
            rd.settingsRaw = settings;
            rd.downscaleMultiplier = 1f;

            var sprite = (Sprite)RuntimeHelpers.GetUninitializedObject(typeof(Sprite));
            sprite.assetsFile = sf;
            sprite.m_PathID = pathId;
            sprite.type = ClassIDType.Sprite;
            sprite.version = sf.version;
            sprite.m_Name = name;
            sprite.m_Rect = rect;
            sprite.m_PixelsToUnits = 100f;
            sprite.m_Pivot = new Vector2(0.5f, 0.5f);
            sprite.m_RenderDataKey = renderDataKey;
            sprite.m_RD = rd;
            return sprite;
        }

        private static SpriteAtlas CreateSyntheticSpriteAtlas(
            SerializedFile sf,
            long pathId,
            string name,
            long[] packedSpritePathIds,
            (KeyValuePair<Guid, long> Key, long TexturePathId, float X, float Y, float W, float H)[] renderDataEntries)
        {
            var atlas = (SpriteAtlas)RuntimeHelpers.GetUninitializedObject(typeof(SpriteAtlas));
            atlas.assetsFile = sf;
            atlas.m_PathID = pathId;
            atlas.type = ClassIDType.SpriteAtlas;
            atlas.version = sf.version;
            atlas.m_Name = name;
            atlas.m_PackedSprites = packedSpritePathIds.Select(pid => new PPtr<Sprite>(0, pid, sf)).ToArray();
            atlas.m_RenderDataMap = new Dictionary<KeyValuePair<Guid, long>, SpriteAtlasData>();

            for (int i = 0; i < renderDataEntries.Length; i++)
            {
                var e = renderDataEntries[i];
                var rect = (Rectf)RuntimeHelpers.GetUninitializedObject(typeof(Rectf));
                rect.x = e.X;
                rect.y = e.Y;
                rect.width = e.W;
                rect.height = e.H;

                var settings = (SpriteSettings)RuntimeHelpers.GetUninitializedObject(typeof(SpriteSettings));
                settings.packed = 1;
                settings.packingMode = SpritePackingMode.Rectangle;
                settings.packingRotation = SpritePackingRotation.None;

                var data = (SpriteAtlasData)RuntimeHelpers.GetUninitializedObject(typeof(SpriteAtlasData));
                data.texture = new PPtr<Texture2D>(0, e.TexturePathId, sf);
                data.alphaTexture = new PPtr<Texture2D>(0, 0, sf);
                data.textureRect = rect;
                data.downscaleMultiplier = 1f;
                data.settingsRaw = settings;
                data.secondaryTextures = Array.Empty<SecondarySpriteTexture>();
                atlas.m_RenderDataMap[e.Key] = data;
            }

            return atlas;
        }

        private static AssetStudio.Font CreateSyntheticFont(string name, byte[] fontData)
        {
            var font = (AssetStudio.Font)RuntimeHelpers.GetUninitializedObject(typeof(AssetStudio.Font));
            font.type = ClassIDType.Font;
            font.version = [2022, 3, 20, 1];
            font.m_Name = name;
            font.m_FontData = fontData;
            font.m_FontSize = 16f;
            font.m_LineSpacing = 20f;
            return font;
        }

        private static TextAsset CreateSyntheticTextAsset(string name, byte[] bytes)
        {
            var ta = (TextAsset)RuntimeHelpers.GetUninitializedObject(typeof(TextAsset));
            ta.type = ClassIDType.TextAsset;
            ta.version = [2022, 3, 20, 1];
            ta.m_Name = name;
            ta.m_Script = bytes;
            ta.m_PathName = string.Empty;
            return ta;
        }

        private static byte[] BuildPcm16MonoWavBytes(int sampleRate, int sampleCount)
        {
            int dataBytes = sampleCount * 2;
            var buffer = new byte[44 + dataBytes];
            Encoding.ASCII.GetBytes("RIFF").CopyTo(buffer, 0);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4, 4), 36 + dataBytes);
            Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(buffer, 8);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(16, 4), 16);
            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(20, 2), 1);
            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(22, 2), 1);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(24, 4), sampleRate);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(28, 4), sampleRate * 2);
            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(32, 2), 2);
            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(34, 2), 16);
            Encoding.ASCII.GetBytes("data").CopyTo(buffer, 36);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(40, 4), dataBytes);
            for (int i = 0; i < sampleCount; i++)
            {
                short sample = (short)(MathF.Sin(i * 0.25f) * 16000f);
                BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(44 + i * 2, 2), sample);
            }

            return buffer;
        }

        private static AudioClip CreateSyntheticAudioClip(string name, byte[] audioBytes, int channels, int frequency, int bitsPerSample)
        {
            var clip = (AudioClip)RuntimeHelpers.GetUninitializedObject(typeof(AudioClip));
            clip.type = ClassIDType.AudioClip;
            clip.version = [4, 0, 0, 0];
            clip.m_Name = name;
            clip.m_Type = FMODSoundType.WAV;
            clip.m_Channels = channels;
            clip.m_Frequency = frequency;
            clip.m_BitsPerSample = bitsPerSample;
            clip.m_Length = frequency > 0 ? (float)(audioBytes.Length / 2.0 / frequency) : 0f;
            clip.m_Size = audioBytes.Length;
            clip.m_Source = string.Empty;
            clip.m_AudioData = new ResourceReader(audioBytes);
            return clip;
        }

        private static VideoClip CreateSyntheticVideoClip(SerializedFile sf, long pathId, string name, byte[] rawBytes)
        {
            var clip = (VideoClip)RuntimeHelpers.GetUninitializedObject(typeof(VideoClip));
            clip.assetsFile = sf;
            clip.m_PathID = pathId;
            clip.type = ClassIDType.VideoClip;
            clip.version = sf.version;
            clip.m_Name = name;
            clip.m_OriginalPath = name + ".mp4";
            var extRes = (StreamedResource)RuntimeHelpers.GetUninitializedObject(typeof(StreamedResource));
            extRes.m_Source = string.Empty;
            extRes.m_Offset = 0;
            extRes.m_Size = rawBytes.Length;
            clip.m_ExternalResources = extRes;
            clip.m_VideoData = new ResourceReader(rawBytes);
            typeof(VideoClip).GetProperty(nameof(VideoClip.m_Width))!.SetValue(clip, 1280u);
            typeof(VideoClip).GetProperty(nameof(VideoClip.m_Height))!.SetValue(clip, 720u);
            typeof(VideoClip).GetProperty(nameof(VideoClip.m_FrameRate))!.SetValue(clip, 30.0);
            typeof(VideoClip).GetProperty(nameof(VideoClip.m_FrameCount))!.SetValue(clip, 150ul);
            return clip;
        }

        private static VideoPlayer CreateSyntheticVideoPlayer(SerializedFile sf, long pathId, long clipPathId, int source, string url)
        {
            var vp = (VideoPlayer)RuntimeHelpers.GetUninitializedObject(typeof(VideoPlayer));
            vp.assetsFile = sf;
            vp.m_PathID = pathId;
            vp.type = ClassIDType.VideoPlayer;
            vp.version = sf.version;
            vp.m_GameObject = new PPtr<GameObject>(0, 0, sf);
            vp.m_VideoClip = new PPtr<VideoClip>(0, clipPathId, sf);
            vp.m_Source = source;
            vp.m_Url = url;
            return vp;
        }

        private static MovieTexture CreateSyntheticMovieTexture(string name, byte[] bytes)
        {
            var mt = (MovieTexture)RuntimeHelpers.GetUninitializedObject(typeof(MovieTexture));
            mt.type = ClassIDType.MovieTexture;
            mt.version = [5, 6, 0, 0];
            mt.m_Name = name;
            mt.m_MovieData = bytes;
            mt.m_Loop = true;
            return mt;
        }

        private static MonoScript CreateSyntheticMonoScript(SerializedFile sf, long pathId, string className, string ns, string assembly)
        {
            var ms = (MonoScript)RuntimeHelpers.GetUninitializedObject(typeof(MonoScript));
            ms.assetsFile = sf;
            ms.m_PathID = pathId;
            ms.type = ClassIDType.MonoScript;
            ms.version = sf.version;
            ms.m_Name = className;
            ms.m_ClassName = className;
            ms.m_Namespace = ns;
            ms.m_AssemblyName = assembly;
            return ms;
        }

        private static MonoBehaviour CreateSyntheticMonoBehaviour(
            SerializedFile sf,
            long pathId,
            string name,
            long scriptPathId,
            long gameObjectPathId)
        {
            var mb = (MonoBehaviour)RuntimeHelpers.GetUninitializedObject(typeof(MonoBehaviour));
            mb.assetsFile = sf;
            mb.m_PathID = pathId;
            mb.type = ClassIDType.MonoBehaviour;
            mb.version = sf.version;
            mb.m_Name = name;
            mb.m_Script = new PPtr<MonoScript>(0, scriptPathId, sf);
            mb.m_GameObject = new PPtr<GameObject>(0, gameObjectPathId, sf);
            return mb;
        }

        private static TerrainData CreateSyntheticTerrainData(SerializedFile sf, long pathId, string name, int gridResolution, bool withHeights)
        {
            var td = (TerrainData)RuntimeHelpers.GetUninitializedObject(typeof(TerrainData));
            td.assetsFile = sf;
            td.m_PathID = pathId;
            td.type = ClassIDType.TerrainData;
            td.version = sf.version;
            td.m_Name = name;
            td.m_SplatDatabase = new TerrainSplatDatabase();
            td.m_SplatDatabase.m_Splats.Add(new TerrainSplatPrototype { tileSize = new Vector2(10f, 10f) });
            td.m_DetailDatabase = new TerrainDetailDatabase();
            td.m_DetailDatabase.m_TreeInstances.Add(new TerrainTreeInstance { position = new Vector3(0.2f, 0f, 0.2f), widthScale = 1f, heightScale = 1f });
            td.m_DetailDatabase.m_TreeInstances.Add(new TerrainTreeInstance { position = new Vector3(0.6f, 0f, 0.6f), widthScale = 1f, heightScale = 1f });
            td.m_Heightmap = new TerrainHeightmap
            {
                m_Resolution = gridResolution,
                m_Width = gridResolution,
                m_Height = gridResolution,
                m_Scale = new Vector3(2f, 10f, 2f),
                m_Heights = withHeights && gridResolution >= 2
                    ? Enumerable.Range(0, gridResolution * gridResolution).Select(i => (short)(i * 500)).ToArray()
                    : Array.Empty<short>()
            };
            return td;
        }

        private static Terrain CreateSyntheticTerrainComponent(SerializedFile sf, long pathId, long terrainDataPathId)
        {
            var terrain = (Terrain)RuntimeHelpers.GetUninitializedObject(typeof(Terrain));
            terrain.assetsFile = sf;
            terrain.m_PathID = pathId;
            terrain.type = ClassIDType.Terrain;
            terrain.version = sf.version;
            terrain.m_Enabled = 1;
            terrain.m_GameObject = new PPtr<GameObject>(0, 0, sf);
            terrain.m_TerrainData = new PPtr<TerrainData>(0, terrainDataPathId, sf);
            terrain.m_MaterialTemplate = new PPtr<Material>(0, 0, sf);
            terrain.m_DrawHeightmap = true;
            return terrain;
        }

        private static Mesh CreateSyntheticSkinnedTriangleMesh(SerializedFile sf, long pathId, string name)
        {
            var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
            mesh.assetsFile = sf;
            mesh.m_PathID = pathId;
            mesh.type = ClassIDType.Mesh;
            mesh.version = sf.version;
            mesh.m_Name = name;
            mesh.m_VertexCount = 3;
            mesh.m_Vertices = [0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f];
            mesh.m_Normals = [0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f];
            mesh.m_UV0 = [0f, 0f, 1f, 0f, 0f, 1f];
            mesh.m_Indices = new List<uint> { 0, 1, 2 };
            typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(mesh, true);
            var sub = (SubMesh)RuntimeHelpers.GetUninitializedObject(typeof(SubMesh));
            sub.firstByte = 0;
            sub.indexCount = 3;
            sub.topology = GfxPrimitiveType.Triangles;
            sub.firstVertex = 0;
            sub.vertexCount = 3;
            mesh.m_SubMeshes = [sub];
            mesh.m_BindPose = [new Matrix4x4 { M00 = 1f, M11 = 1f, M22 = 1f, M33 = 1f }, new Matrix4x4 { M00 = 1f, M11 = 1f, M22 = 1f, M33 = 1f }];
            mesh.m_Shapes = new BlendShapeData
            {
                channels =
                [
                    new MeshBlendShapeChannel { name = "Smile", frameIndex = 0, frameCount = 1 },
                    new MeshBlendShapeChannel { name = "Blink", frameIndex = 1, frameCount = 1 }
                ]
            };
            return mesh;
        }

        private static Material CreateSyntheticMaterial(SerializedFile sf, long pathId, string name)
        {
            var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
            mat.assetsFile = sf;
            mat.m_PathID = pathId;
            mat.type = ClassIDType.Material;
            mat.version = sf.version;
            mat.m_Name = name;
            mat.m_SavedProperties = new UnityPropertySheet();
            return mat;
        }

        private static GameObject CreateSyntheticGameObject(SerializedFile sf, long pathId, string name)
        {
            var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
            go.assetsFile = sf;
            go.m_PathID = pathId;
            go.type = ClassIDType.GameObject;
            go.version = sf.version;
            go.m_Name = name;
            go.m_IsActive = true;
            go.m_Components = Array.Empty<PPtr<Component>>();
            return go;
        }

        private static Transform CreateSyntheticTransform(SerializedFile sf, long pathId, long gameObjectPathId)
        {
            var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
            tr.assetsFile = sf;
            tr.m_PathID = pathId;
            tr.type = ClassIDType.Transform;
            tr.version = sf.version;
            tr.m_GameObject = new PPtr<GameObject>(0, gameObjectPathId, sf);
            tr.m_LocalScale = new Vector3(1f, 1f, 1f);
            tr.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
            tr.m_Children = Array.Empty<PPtr<Transform>>();
            return tr;
        }

        private static SkinnedMeshRenderer CreateSyntheticSkinnedMeshRenderer(
            SerializedFile sf,
            long pathId,
            long meshPathId,
            long[] materialPathIds,
            long[] bonePathIds,
            long rootBonePathId,
            float[] blendShapeWeights)
        {
            var smr = (SkinnedMeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(SkinnedMeshRenderer));
            smr.assetsFile = sf;
            smr.m_PathID = pathId;
            smr.type = ClassIDType.SkinnedMeshRenderer;
            smr.version = sf.version;
            smr.m_GameObject = new PPtr<GameObject>(0, 0, sf);
            smr.m_Mesh = new PPtr<Mesh>(0, meshPathId, sf);
            smr.m_Materials = materialPathIds.Select(pid => new PPtr<Material>(0, pid, sf)).ToArray();
            smr.m_Bones = bonePathIds.Select(pid => new PPtr<Transform>(0, pid, sf)).ToArray();
            smr.m_RootBone = rootBonePathId != 0 ? new PPtr<Transform>(0, rootBonePathId, sf) : null;
            smr.m_BlendShapeWeights = blendShapeWeights;
            return smr;
        }
    }
}
