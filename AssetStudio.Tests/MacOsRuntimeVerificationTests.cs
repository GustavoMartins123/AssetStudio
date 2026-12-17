#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Audio;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.OpenGl;
using Texture2DDecoder;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests;

[Trait("Category", "MacOsRuntime")]
public sealed class MacOsRuntimeVerificationTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    // -------------------------------------------------------------------------
    // Cross-Platform macOS / ARM64 ABI, Loader & GLSL 410 Ceiling Contract Tests
    // -------------------------------------------------------------------------

    [Fact]
    public void MacOsCglPixelFormatAttributes_IncludeOfflineRenderersCoreProfilesAndNullTermination()
    {
        var defaultAttempts = OpenGlOffscreenContext.BuildMacOsCglPixelFormatAttributeAttempts(preferSoftware: false);
        var softwareAttempts = OpenGlOffscreenContext.BuildMacOsCglPixelFormatAttributeAttempts(preferSoftware: true);

        Assert.True(defaultAttempts.Count >= 6);
        Assert.True(softwareAttempts.Count >= 6);

        // Every CGL attribute list must be null-terminated and include OpenGL Profile + AllowOfflineRenderers.
        foreach (var list in defaultAttempts.Concat(softwareAttempts))
        {
            Assert.NotEmpty(list);
            Assert.Equal(0, list[^1]);
            Assert.Contains(OpenGlOffscreenContext.MacOsCglContext.kCGLPFAOpenGLProfile, list);
            Assert.Contains(OpenGlOffscreenContext.MacOsCglContext.kCGLPFAAllowOfflineRenderers, list);
        }

        // Default order: hardware accelerated GL4 Core (0x4100) first, then 3.2 Core (0x3200), then AllRenderers fallback.
        Assert.Equal(OpenGlOffscreenContext.MacOsCglContext.kCGLPFAOpenGLProfile, defaultAttempts[0][0]);
        Assert.Equal(OpenGlOffscreenContext.MacOsCglContext.kCGLOGLPVersion_GL4_Core, defaultAttempts[0][1]);
        Assert.Contains(OpenGlOffscreenContext.MacOsCglContext.kCGLPFAAccelerated, defaultAttempts[0]);

        Assert.Equal(OpenGlOffscreenContext.MacOsCglContext.kCGLOGLPVersion_3_2_Core, defaultAttempts[1][1]);
        Assert.Contains(OpenGlOffscreenContext.MacOsCglContext.kCGLPFAAccelerated, defaultAttempts[1]);

        Assert.Contains(OpenGlOffscreenContext.MacOsCglContext.kCGLPFAAllRenderers, defaultAttempts[2]);
        Assert.DoesNotContain(OpenGlOffscreenContext.MacOsCglContext.kCGLPFAAccelerated, defaultAttempts[2]);

        // Software preference explicitly requests Apple's GenericFloat renderer ID first.
        Assert.Contains(OpenGlOffscreenContext.MacOsCglContext.kCGLPFARendererID, softwareAttempts[0]);
        Assert.Contains(OpenGlOffscreenContext.MacOsCglContext.kCGLRendererGenericFloatID, softwareAttempts[0]);
        Assert.Contains(OpenGlOffscreenContext.MacOsCglContext.kCGLPFAAllRenderers, softwareAttempts[0]);

        // Verify exact Apple CGLTypes.h constants
        Assert.Equal(1, OpenGlOffscreenContext.MacOsCglContext.kCGLPFAAllRenderers);
        Assert.Equal(70, OpenGlOffscreenContext.MacOsCglContext.kCGLPFARendererID);
        Assert.Equal(73, OpenGlOffscreenContext.MacOsCglContext.kCGLPFAAccelerated);
        Assert.Equal(74, OpenGlOffscreenContext.MacOsCglContext.kCGLPFAClosestPolicy);
        Assert.Equal(96, OpenGlOffscreenContext.MacOsCglContext.kCGLPFAAllowOfflineRenderers);
        Assert.Equal(99, OpenGlOffscreenContext.MacOsCglContext.kCGLPFAOpenGLProfile);
        Assert.Equal(0x3200, OpenGlOffscreenContext.MacOsCglContext.kCGLOGLPVersion_3_2_Core);
        Assert.Equal(0x4100, OpenGlOffscreenContext.MacOsCglContext.kCGLOGLPVersion_GL4_Core);
        Assert.Equal(0x00020400, OpenGlOffscreenContext.MacOsCglContext.kCGLRendererGenericFloatID);
        Assert.Equal("/System/Library/Frameworks/OpenGL.framework/OpenGL", OpenGlOffscreenContext.MacOsCglContext.OpenGlFramework);
    }

    [Fact]
    public void CoreAudioAbi_StructSizesAndFieldOffsets_MatchAppleArm64AndX64Headers()
    {
        // AudioStreamBasicDescription (CoreAudioTypes.h): 40 bytes on both 32-bit and 64-bit Apple ABIs
        Assert.Equal(40, Marshal.SizeOf<CoreAudioPcmSink.AudioStreamBasicDescription>());
        Assert.Equal(0, (int)Marshal.OffsetOf<CoreAudioPcmSink.AudioStreamBasicDescription>(nameof(CoreAudioPcmSink.AudioStreamBasicDescription.SampleRate)));
        Assert.Equal(8, (int)Marshal.OffsetOf<CoreAudioPcmSink.AudioStreamBasicDescription>(nameof(CoreAudioPcmSink.AudioStreamBasicDescription.FormatID)));
        Assert.Equal(12, (int)Marshal.OffsetOf<CoreAudioPcmSink.AudioStreamBasicDescription>(nameof(CoreAudioPcmSink.AudioStreamBasicDescription.FormatFlags)));
        Assert.Equal(16, (int)Marshal.OffsetOf<CoreAudioPcmSink.AudioStreamBasicDescription>(nameof(CoreAudioPcmSink.AudioStreamBasicDescription.BytesPerPacket)));
        Assert.Equal(20, (int)Marshal.OffsetOf<CoreAudioPcmSink.AudioStreamBasicDescription>(nameof(CoreAudioPcmSink.AudioStreamBasicDescription.FramesPerPacket)));
        Assert.Equal(24, (int)Marshal.OffsetOf<CoreAudioPcmSink.AudioStreamBasicDescription>(nameof(CoreAudioPcmSink.AudioStreamBasicDescription.BytesPerFrame)));
        Assert.Equal(28, (int)Marshal.OffsetOf<CoreAudioPcmSink.AudioStreamBasicDescription>(nameof(CoreAudioPcmSink.AudioStreamBasicDescription.ChannelsPerFrame)));
        Assert.Equal(32, (int)Marshal.OffsetOf<CoreAudioPcmSink.AudioStreamBasicDescription>(nameof(CoreAudioPcmSink.AudioStreamBasicDescription.BitsPerChannel)));
        Assert.Equal(36, (int)Marshal.OffsetOf<CoreAudioPcmSink.AudioStreamBasicDescription>(nameof(CoreAudioPcmSink.AudioStreamBasicDescription.Reserved)));

        // AudioObjectPropertyAddress (AudioHardwareBase.h): 12 bytes
        Assert.Equal(12, Marshal.SizeOf<CoreAudioPcmSink.AudioObjectPropertyAddress>());
        Assert.Equal(0, (int)Marshal.OffsetOf<CoreAudioPcmSink.AudioObjectPropertyAddress>(nameof(CoreAudioPcmSink.AudioObjectPropertyAddress.Selector)));
        Assert.Equal(4, (int)Marshal.OffsetOf<CoreAudioPcmSink.AudioObjectPropertyAddress>(nameof(CoreAudioPcmSink.AudioObjectPropertyAddress.Scope)));
        Assert.Equal(8, (int)Marshal.OffsetOf<CoreAudioPcmSink.AudioObjectPropertyAddress>(nameof(CoreAudioPcmSink.AudioObjectPropertyAddress.Element)));

        // AudioQueueBuffer (AudioQueue.h): 56 bytes on 64-bit LP64 (Apple Silicon arm64 & Intel x64)
        if (IntPtr.Size == 8)
        {
            Assert.Equal(56, Marshal.SizeOf<CoreAudioPcmSink.AudioQueueBuffer>());
            Assert.Equal(0, (int)Marshal.OffsetOf<CoreAudioPcmSink.AudioQueueBuffer>(nameof(CoreAudioPcmSink.AudioQueueBuffer.AudioDataBytesCapacity)));
            Assert.Equal(8, (int)Marshal.OffsetOf<CoreAudioPcmSink.AudioQueueBuffer>(nameof(CoreAudioPcmSink.AudioQueueBuffer.AudioData)));
            Assert.Equal(16, (int)Marshal.OffsetOf<CoreAudioPcmSink.AudioQueueBuffer>(nameof(CoreAudioPcmSink.AudioQueueBuffer.AudioDataByteSize)));
            Assert.Equal(24, (int)Marshal.OffsetOf<CoreAudioPcmSink.AudioQueueBuffer>(nameof(CoreAudioPcmSink.AudioQueueBuffer.UserData)));
            Assert.Equal(32, (int)Marshal.OffsetOf<CoreAudioPcmSink.AudioQueueBuffer>(nameof(CoreAudioPcmSink.AudioQueueBuffer.PacketDescriptionCapacity)));
            Assert.Equal(40, (int)Marshal.OffsetOf<CoreAudioPcmSink.AudioQueueBuffer>(nameof(CoreAudioPcmSink.AudioQueueBuffer.PacketDescriptions)));
            Assert.Equal(48, (int)Marshal.OffsetOf<CoreAudioPcmSink.AudioQueueBuffer>(nameof(CoreAudioPcmSink.AudioQueueBuffer.PacketDescriptionCount)));
        }

        // Verify ASBD construction for 16-bit signed and 8-bit unsigned WAV PCM
        var asbd16 = CoreAudioPcmSink.CreateAsbd(new PcmWaveFormat(48000, 2, 16));
        Assert.Equal(48000.0, asbd16.SampleRate);
        Assert.Equal(CoreAudioPcmSink.AudioFormatLinearPcm, asbd16.FormatID);
        Assert.Equal(CoreAudioPcmSink.LinearPcmFormatFlagIsSignedInteger | CoreAudioPcmSink.LinearPcmFormatFlagIsPacked, asbd16.FormatFlags);
        Assert.Equal(4u, asbd16.BytesPerFrame);
        Assert.Equal(1u, asbd16.FramesPerPacket);
        Assert.Equal(2u, asbd16.ChannelsPerFrame);
        Assert.Equal(16u, asbd16.BitsPerChannel);

        var asbd8 = CoreAudioPcmSink.CreateAsbd(new PcmWaveFormat(22050, 1, 8));
        Assert.Equal(CoreAudioPcmSink.LinearPcmFormatFlagIsPacked, asbd8.FormatFlags);
        Assert.Equal(1u, asbd8.BytesPerFrame);
        Assert.Equal(8u, asbd8.BitsPerChannel);

        // Verify official Apple framework paths and FourCCs
        Assert.Equal("/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox", CoreAudioPcmSink.AudioToolboxFramework);
        Assert.Equal("/System/Library/Frameworks/CoreAudio.framework/CoreAudio", CoreAudioPcmSink.CoreAudioFramework);
        Assert.Equal(0x644F7574u, CoreAudioPcmSink.AudioHardwarePropertyDefaultOutputDevice); // 'dOut'
        Assert.Equal(0x676C6F62u, CoreAudioPcmSink.AudioObjectPropertyScopeGlobal); // 'glob'
    }

    [Fact]
    public void OpenAlMacOsLibraryResolution_PrefersEnvThenBundledThenSystemFrameworkThenHomebrew()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "AssetStudio.app", "Contents", "MacOS");
        var arm64 = OpenAlContextManager.GetMacOsLibraryCandidates(baseDir, Architecture.Arm64, envOverride: "/custom/libopenal.dylib");

        Assert.Equal("/custom/libopenal.dylib", arm64[0]);

        int archIdx = IndexOfEndingWith(arm64, Path.Combine("arm64", "libopenal.1.dylib"));
        int flatIdx = IndexOfExact(arm64, Path.Combine(baseDir, "libopenal.1.dylib"));
        int fwBundleIdx = IndexOfEndingWith(arm64, Path.Combine("Frameworks", "libopenal.1.dylib"));
        int sysFwIdx = IndexOfExact(arm64, "/System/Library/Frameworks/OpenAL.framework/OpenAL");
        int brewArmIdx = IndexOfExact(arm64, "/opt/homebrew/opt/openal-soft/lib/libopenal.1.dylib");
        int brewIntelIdx = IndexOfExact(arm64, "/usr/local/opt/openal-soft/lib/libopenal.1.dylib");
        int dyldIdx = IndexOfExact(arm64, "libopenal.1.dylib");

        Assert.True(archIdx > 0);
        Assert.True(archIdx < flatIdx);
        Assert.True(flatIdx < fwBundleIdx);
        Assert.True(fwBundleIdx < sysFwIdx);
        Assert.True(sysFwIdx < brewArmIdx);
        Assert.True(brewArmIdx < brewIntelIdx);
        Assert.True(brewIntelIdx < dyldIdx);

        // x64 uses x64 subfolder
        var x64 = OpenAlContextManager.GetMacOsLibraryCandidates(baseDir, Architecture.X64);
        Assert.Contains(x64, p => p.EndsWith(Path.Combine("x64", "libopenal.1.dylib"), StringComparison.Ordinal));
    }

    [Fact]
    public void Texture2DDecoderNativeLoader_MacOsArm64AndX64Candidates_CoverArchFlatRidAndAppBundleFrameworks()
    {
        Assert.Equal("libTexture2DDecoderNative.dylib", TextureDecoderNativeLoader.GetLibraryFileName(OSPlatform.OSX));
        Assert.Equal("libTexture2DDecoderNative.so", TextureDecoderNativeLoader.GetLibraryFileName(OSPlatform.Linux));
        Assert.Equal("Texture2DDecoderNative.dll", TextureDecoderNativeLoader.GetLibraryFileName(OSPlatform.Windows));

        var appMacOsDir = Path.Combine(Path.GetTempPath(), "AssetStudio.app", "Contents", "MacOS");
        var arm64Candidates = TextureDecoderNativeLoader.GetCandidatePaths(appMacOsDir, OSPlatform.OSX, Architecture.Arm64);
        Assert.Equal(4, arm64Candidates.Count);
        Assert.Equal(Path.Combine(appMacOsDir, "arm64", "libTexture2DDecoderNative.dylib"), arm64Candidates[0]);
        Assert.Equal(Path.Combine(appMacOsDir, "libTexture2DDecoderNative.dylib"), arm64Candidates[1]);
        Assert.Equal(Path.Combine(appMacOsDir, "runtimes", "osx-arm64", "native", "libTexture2DDecoderNative.dylib"), arm64Candidates[2]);
        Assert.Equal(Path.GetFullPath(Path.Combine(appMacOsDir, "..", "Frameworks", "libTexture2DDecoderNative.dylib")), arm64Candidates[3]);

        var x64Candidates = TextureDecoderNativeLoader.GetCandidatePaths(appMacOsDir, OSPlatform.OSX, Architecture.X64);
        Assert.Equal(4, x64Candidates.Count);
        Assert.Equal(Path.Combine(appMacOsDir, "x64", "libTexture2DDecoderNative.dylib"), x64Candidates[0]);
        Assert.Equal(Path.Combine(appMacOsDir, "runtimes", "osx-x64", "native", "libTexture2DDecoderNative.dylib"), x64Candidates[2]);

        // Non-macOS does not probe ../Frameworks
        var linuxCandidates = TextureDecoderNativeLoader.GetCandidatePaths(appMacOsDir, OSPlatform.Linux, Architecture.Arm64);
        Assert.Equal(3, linuxCandidates.Count);
        Assert.DoesNotContain(linuxCandidates, p => p.Contains("Frameworks", StringComparison.Ordinal));
    }

    [Fact]
    public void Texture2DDecoderNative_CmakeAndSimdDispatch_GuardX86IntrinsicsForMacOsArm64()
    {
        var repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
        var cmakePath = Path.Combine(repoRoot, "Texture2DDecoderNative", "CMakeLists.txt");
        var simdHeaderPath = Path.Combine(repoRoot, "Texture2DDecoderNative", "simd_dispatch.h");
        var simdCppPath = Path.Combine(repoRoot, "Texture2DDecoderNative", "simd_dispatch.cpp");

        var cmake = File.ReadAllText(cmakePath);
        Assert.Contains("MACOSX_RPATH ON", cmake, StringComparison.Ordinal);
        Assert.Contains("INSTALL_NAME_DIR \"@rpath\"", cmake, StringComparison.Ordinal);
        Assert.DoesNotContain("-msse", cmake, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("-mavx", cmake, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("-march=native", cmake, StringComparison.OrdinalIgnoreCase);

        var simdHeader = File.ReadAllText(simdHeaderPath);
        Assert.Contains("#define T2D_ARCH_X86 0", simdHeader, StringComparison.Ordinal);
        Assert.Contains("#define T2D_SIMD_X86 0", simdHeader, StringComparison.Ordinal);

        var simdCpp = File.ReadAllText(simdCppPath);
        Assert.Contains("#if T2D_SIMD_X86", simdCpp, StringComparison.Ordinal);
        Assert.Contains("return SimdLevel::Scalar;", simdCpp, StringComparison.Ordinal);
    }

    [Fact]
    public void Glsl410CoreCeiling_DxbcTranslatorEmitsStrictGlsl410WithoutGl42Or43Constructs()
    {
        var profile = GlslTargetProfile.OpenGl41Core;
        Assert.Equal(410, profile.GlslVersion);
        Assert.False(profile.UseClipControlZeroToOne);
        Assert.False(profile.SupportsShaderStorageBuffers);
        Assert.False(profile.SupportsComputeShaders);
        Assert.False(profile.SupportsVertexLayerOutput);
        Assert.False(profile.SupportsTextureQueryLevels);

        // Translate a shader using SV_RenderTargetArrayIndex + f16tof32 + structured buffer SRV -> GLSL 410 Core
        var vsBytes = BuildGlsl410ProbeLayerVs();
        var psBytes = BuildGlsl410ProbeStructuredHalfPs();

        var translated = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(
            VertexBytecode: vsBytes,
            FragmentBytecode: psBytes,
            Profile: profile,
            ForceLayerArrayOutput: true));

        Assert.True(translated.UsesSynthesizedLayerGeometryShader);
        Assert.NotNull(translated.Geometry);
        Assert.NotNull(translated.Fragment);

        foreach (string src in new[] { translated.Vertex.GlslSource, translated.Geometry!.GlslSource, translated.Fragment!.GlslSource })
        {
            Assert.StartsWith("#version 410 core", src, StringComparison.Ordinal);
            Assert.DoesNotContain("std430", src, StringComparison.Ordinal);
            Assert.DoesNotContain("binding =", src, StringComparison.Ordinal);
            Assert.DoesNotContain("unpackHalf2x16", src, StringComparison.Ordinal);
            Assert.DoesNotContain("packHalf2x16", src, StringComparison.Ordinal);
            Assert.DoesNotContain("textureQueryLevels", src, StringComparison.Ordinal);
            Assert.DoesNotContain("GL_ARB_shader_viewport_layer_array", src, StringComparison.Ordinal);
        }

        // Structured SRV on GL 4.1 must lower to usamplerBuffer (TBO) and software f16 helper
        Assert.Contains("uniform usamplerBuffer", translated.Fragment!.GlslSource, StringComparison.Ordinal);
        Assert.Contains("dxbc_f16tof32", translated.Fragment.GlslSource, StringComparison.Ordinal);
        Assert.Single(translated.StorageBuffers);
        Assert.True(translated.StorageBuffers[0].UsesTextureBuffer);

        // Compute shader translation must cleanly reject GLSL 410 profile (forcing CPU DxbcComputeInterpreter fallback)
        Assert.Throws<NotSupportedException>(() => DxbcToGlslTranslator.TranslateCompute(
            new DxbcComputeTranslationRequest(Array.Empty<byte>(), profile)));
    }

    [Fact]
    public void MacOsRuntimeVerifier_CliOptionParsingAndReportGeneration_RoundTripJsonAndMarkdown()
    {
        Assert.False(MacOsRuntimeVerifier.IsRequested(Array.Empty<string>()));
        Assert.False(MacOsRuntimeVerifier.IsRequested(["--help"]));
        Assert.True(MacOsRuntimeVerifier.IsRequested(["--verify-macos-runtime"]));

        Assert.True(MacOsRuntimeVerifier.TryParseOptions(
            ["--verify-macos-runtime", "--report=out.md", "--report-json", "out.json", "--report-md=extra.md", "--headless", "--json", "--allow-non-macos"],
            out var parsed,
            out var error));
        Assert.Null(error);
        Assert.Equal("out.md", parsed.ReportPath);
        Assert.Equal("out.json", parsed.ReportJsonPath);
        Assert.Equal("extra.md", parsed.ReportMarkdownPath);
        Assert.True(parsed.Headless);
        Assert.True(parsed.PrintJsonToStdout);
        Assert.True(parsed.AllowNonMacOs);

        // Reject invalid flags and missing values
        Assert.False(MacOsRuntimeVerifier.TryParseOptions(["--verify-macos-runtime", "--bogus"], out _, out var unknownErr));
        Assert.Contains("--bogus", unknownErr!, StringComparison.Ordinal);
        Assert.False(MacOsRuntimeVerifier.TryParseOptions(["--verify-macos-runtime", "--report"], out _, out var missingErr));
        Assert.Contains("--report", missingErr!, StringComparison.Ordinal);

        // Report aggregation & exit code semantics
        var host = new MacOsRuntimeHostInfo("Darwin 24.0.0", "Unix 24.0.0", true, "Arm64", "Arm64", "osx-arm64", ".NET 10.0", "/app");
        var passChecks = new[]
        {
            new MacOsRuntimeCheckResult("cgl-opengl-41", "CGL", MacOsRuntimeVerifier.StatusPassed, 15, "GL 4.1 ok", null, new Dictionary<string, object?> { ["renderer"] = "Apple M3" }),
            new MacOsRuntimeCheckResult("coreaudio", "CoreAudio", MacOsRuntimeVerifier.StatusSkippedNoAudioDevice, 2, "Headless", null, new Dictionary<string, object?> { ["hasDefaultOutputDevice"] = false })
        };
        var skippedReport = MacOsRuntimeVerifier.BuildReport(passChecks, headlessMode: true, hostOverride: host);
        Assert.True(skippedReport.Passed);
        Assert.Equal(0, skippedReport.ExitCode);
        Assert.Equal("passed-with-skips", skippedReport.OverallStatus);

        var failChecks = passChecks.Append(
            new MacOsRuntimeCheckResult("openal", "OpenAL", MacOsRuntimeVerifier.StatusFailed, 4, "Boom", "dlopen failed", new Dictionary<string, object?>())).ToArray();
        var failedReport = MacOsRuntimeVerifier.BuildReport(failChecks, headlessMode: false, hostOverride: host);
        Assert.False(failedReport.Passed);
        Assert.Equal(1, failedReport.ExitCode);
        Assert.Equal("failed", failedReport.OverallStatus);

        // Write & parse JSON and Markdown reports on disk
        var tempDir = Path.Combine(Path.GetTempPath(), $"as_macos_verify_test_{Guid.NewGuid():N}");
        try
        {
            var jsonPath = Path.Combine(tempDir, "nested", "report.json");
            var mdPath = Path.Combine(tempDir, "nested", "report.md");
            var autoMdPath = Path.Combine(tempDir, "auto.markdown");
            MacOsRuntimeVerifier.WriteReports(skippedReport, new MacOsRuntimeVerifyOptions(
                ReportPath: autoMdPath,
                ReportJsonPath: jsonPath,
                ReportMarkdownPath: mdPath));

            Assert.True(File.Exists(jsonPath));
            Assert.True(File.Exists(mdPath));
            Assert.True(File.Exists(autoMdPath));

            using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("passed-with-skips", doc.RootElement.GetProperty("overallStatus").GetString());
            Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
            Assert.Equal(0, doc.RootElement.GetProperty("exitCode").GetInt32());
            Assert.Equal("osx-arm64", doc.RootElement.GetProperty("host").GetProperty("runtimeIdentifier").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("checks").GetArrayLength());

            var md = File.ReadAllText(mdPath);
            Assert.Contains("# AssetStudio macOS Runtime Verification Report", md, StringComparison.Ordinal);
            Assert.Contains("`cgl-opengl-41`", md, StringComparison.Ordinal);
            Assert.Contains("`skipped-no-audio-device`", md, StringComparison.Ordinal);
            Assert.Contains("Apple M3", md, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void OpenGl41CoreProfile_DxbcOffscreenRenderAndReadback_PassesOnCurrentOpenGlHost()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        var result = MacOsRuntimeVerifier.VerifyDxbcGlsl410OffscreenRender(forceGl41Profile: true);
        _output.WriteLine($"DXBC-to-GLSL {result.GlslVersion} probe RGBA=({result.CenterR},{result.CenterG},{result.CenterB},{result.CenterA})");
        Assert.Equal(410, result.GlslVersion);
        Assert.False(result.UsesNativeGlCompute);
        Assert.InRange(result.CenterR, (byte)58, (byte)70);
        Assert.InRange(result.CenterG, (byte)185, (byte)198);
        Assert.InRange(result.CenterB, (byte)122, (byte)134);
        Assert.Equal((byte)255, result.CenterA);
    }

    // -------------------------------------------------------------------------
    // Live macOS Runtime Verification Tests (Exercised on Real Mac & macOS CI)
    // -------------------------------------------------------------------------

    [Fact]
    public void MacOsLive_CglOpenGl41ContextDxbcRenderAndContextRestore_Passes()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var result = MacOsRuntimeVerifier.RunCglOpenGl41Check();
        _output.WriteLine($"{result.Id}: {result.Status} — {result.Summary} (error={result.Error})");
        Assert.Equal(MacOsRuntimeVerifier.StatusPassed, result.Status);
        Assert.Null(result.Error);
        Assert.Equal("CGL Core", result.Details["contextApi"]);
        Assert.Equal(true, result.Details["smokeDrawVerified"]);
        Assert.Equal(true, result.Details["dxbcGlsl410RenderVerified"]);
        Assert.Equal(true, result.Details["contextRestoreVerified"]);
    }

    [Fact]
    public void MacOsLive_ShaderFactorySelectsOpenGlAndProbesVulkanSafely()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var result = MacOsRuntimeVerifier.RunShaderFactoryCheck();
        _output.WriteLine($"{result.Id}: {result.Status} — {result.Summary} (error={result.Error})");
        Assert.Equal(MacOsRuntimeVerifier.StatusPassed, result.Status);
        Assert.Null(result.Error);
        Assert.Equal(nameof(ShaderPreviewBackendKind.OpenGL), result.Details["preferredBackend"]);
    }

    [Fact]
    public void MacOsLive_CoreAudioAudioQueue_VerifiesLifecycleOrReportsNoAudioDevice()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var result = MacOsRuntimeVerifier.RunCoreAudioCheck();
        _output.WriteLine($"{result.Id}: {result.Status} — {result.Summary} (error={result.Error})");
        Assert.True(
            result.Status is MacOsRuntimeVerifier.StatusPassed or MacOsRuntimeVerifier.StatusSkippedNoAudioDevice,
            $"CoreAudio runtime check failed: {result.Error ?? result.Summary}");
        Assert.Equal(true, result.Details["frameworkLoaded"]);
    }

    [Fact]
    public void MacOsLive_OpenAlBackend_VerifiesLifecycleOrReportsNoAudioDevice()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var result = MacOsRuntimeVerifier.RunOpenAlCheck();
        _output.WriteLine($"{result.Id}: {result.Status} — {result.Summary} (error={result.Error})");
        Assert.True(
            result.Status is MacOsRuntimeVerifier.StatusPassed or MacOsRuntimeVerifier.StatusSkippedNoAudioDevice,
            $"OpenAL runtime check failed: {result.Error ?? result.Summary}");
    }

    [Fact]
    public void MacOsLive_Texture2DDecoderNativeDylib_DecodesBc1Bc7AstcAndEtc2()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var result = MacOsRuntimeVerifier.RunTextureDecoderNativeCheck();
        _output.WriteLine($"{result.Id}: {result.Status} — {result.Summary} (error={result.Error})");
        Assert.Equal(MacOsRuntimeVerifier.StatusPassed, result.Status);
        Assert.Null(result.Error);
        Assert.Equal(true, result.Details["bc1Verified"]);
        Assert.Equal(true, result.Details["bc7Verified"]);
        Assert.Equal(true, result.Details["astcVerified"]);
        Assert.Equal(true, result.Details["etc2Verified"]);
    }

    [Fact]
    public void MacOsRuntimeVerifier_OutOfProcessCliInvocation_RejectsInvalidArgsAndNonMacOsGuard()
    {
        var badArgResult = RunAvaloniaProbeProcess(["--verify-macos-runtime", "--unknown-flag"]);
        Assert.Equal(2, badArgResult.ExitCode);
        Assert.Contains("--unknown-flag", badArgResult.StdErr, StringComparison.Ordinal);

        if (!OperatingSystem.IsMacOS())
        {
            var nonMacResult = RunAvaloniaProbeProcess(["--verify-macos-runtime"]);
            Assert.Equal(2, nonMacResult.ExitCode);
            Assert.Contains("must be run on macOS", nonMacResult.StdErr, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void MacOsLive_AvaloniaNativeGuiInit_SucceedsOrSkipsWhenHeadless()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        // Run out-of-process so Program.Main executes on macOS Thread 0 (the OS main thread required by
        // AppKit / NSWindow) and never mutates process-global Application.Current inside the xUnit host.
        bool isCi = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"));
        var tempDir = Path.Combine(Path.GetTempPath(), $"as_macos_gui_probe_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var reportJsonPath = Path.Combine(tempDir, "report.json");
        try
        {
            var args = new List<string> { "--verify-macos-runtime", "--report-json", reportJsonPath };
            if (isCi)
            {
                args.Add("--headless");
            }

            var proc = RunAvaloniaProbeProcess(args);
            _output.WriteLine($"Avalonia probe exited {proc.ExitCode}; stderr: {proc.StdErr}");
            Assert.True(
                File.Exists(reportJsonPath),
                $"Expected probe JSON report at '{reportJsonPath}' (exit={proc.ExitCode}, stdout={proc.StdOut}, stderr={proc.StdErr}).");

            using var doc = JsonDocument.Parse(File.ReadAllText(reportJsonPath));
            var checks = doc.RootElement.GetProperty("checks");
            JsonElement? guiCheck = null;
            foreach (var check in checks.EnumerateArray())
            {
                if (string.Equals(check.GetProperty("id").GetString(), "avalonia-gui-init", StringComparison.Ordinal))
                {
                    guiCheck = check;
                    break;
                }
            }

            Assert.True(guiCheck.HasValue, "Probe report did not contain an 'avalonia-gui-init' check entry.");
            var status = guiCheck.Value.GetProperty("status").GetString();
            var summary = guiCheck.Value.GetProperty("summary").GetString();
            var error = guiCheck.Value.TryGetProperty("error", out var errProp) && errProp.ValueKind != JsonValueKind.Null
                ? errProp.GetString()
                : null;
            _output.WriteLine($"avalonia-gui-init: {status} — {summary} (error={error})");

            if (isCi)
            {
                Assert.True(
                    status is MacOsRuntimeVerifier.StatusPassed or MacOsRuntimeVerifier.StatusSkippedHeadless,
                    $"Avalonia macOS GUI init check failed under CI: {error ?? summary}");
            }
            else
            {
                Assert.Equal(MacOsRuntimeVerifier.StatusPassed, status);
                Assert.Null(error);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private readonly record struct ProcessRunResult(int ExitCode, string StdOut, string StdErr);

    private static ProcessRunResult RunAvaloniaProbeProcess(IReadOnlyList<string> arguments)
    {
        var apphostName = OperatingSystem.IsWindows() ? "AssetStudio.Avalonia.exe" : "AssetStudio.Avalonia";
        var apphostPath = Path.Combine(AppContext.BaseDirectory, apphostName);
        var dllPath = Path.Combine(AppContext.BaseDirectory, "AssetStudio.Avalonia.dll");

        var psi = new ProcessStartInfo
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (File.Exists(apphostPath))
        {
            psi.FileName = apphostPath;
        }
        else
        {
            Assert.True(File.Exists(dllPath), $"Could not locate '{apphostPath}' or '{dllPath}' in test output directory.");
            psi.FileName = "dotnet";
            psi.ArgumentList.Add(dllPath);
        }

        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{psi.FileName}'.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit(60_000))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"AssetStudio.Avalonia runtime probe timed out after 60s.");
        }

        return new ProcessRunResult(process.ExitCode, stdoutTask.GetAwaiter().GetResult(), stderrTask.GetAwaiter().GetResult());
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static int IndexOfExact(IReadOnlyList<string> list, string expected)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], expected, StringComparison.Ordinal))
            {
                return i;
            }
        }
        return -1;
    }

    private static int IndexOfEndingWith(IReadOnlyList<string> list, string suffix)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].EndsWith(suffix, StringComparison.Ordinal))
            {
                return i;
            }
        }
        return -1;
    }

    private sealed record SigSpec(string Name, uint Index, DxbcSystemValue Sv, DxbcComponentType CompType, uint Register, byte Mask);

    private static byte[] BuildGlsl410ProbeLayerVs()
    {
        var inputs = new List<SigSpec>
        {
            new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF)
        };
        var outputs = new List<SigSpec>
        {
            new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
            new("SV_RenderTargetArrayIndex", 0, DxbcSystemValue.RenderTargetArrayIndex, DxbcComponentType.UInt32, 1, 0x1)
        };
        var body = new List<uint>();
        EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 0, 0xF)]);
        EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
        EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 1, 0x1), (uint)DxbcSystemValue.RenderTargetArrayIndex]);
        EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Input, 0)]);
        EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0x1), OpImm1(1u)]);
        EmitInst(body, DxbcOpcode.Ret, 0, []);
        return AssembleDxbc(DxbcShaderStage.Vertex, 5, 0, inputs, outputs, body);
    }

    private static byte[] BuildGlsl410ProbeStructuredHalfPs()
    {
        var inputs = new List<SigSpec>
        {
            new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF)
        };
        var outputs = new List<SigSpec>
        {
            new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)
        };
        var body = new List<uint>();
        EmitInst(body, DxbcOpcode.DclTemps, 0, [2u]);
        EmitInst(body, DxbcOpcode.DclResourceStructured, 0, [OpSimple(DxbcOperandType.Resource, 0), 4u]);
        EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
        // r0.x = ld_structured t0[0].offset(0)
        EmitInst(body, DxbcOpcode.LdStructured, 0, [OpReg(DxbcOperandType.Temp, 0, 0x1), OpImm1(0u), OpImm1(0u), OpSrc(DxbcOperandType.Resource, 0)]);
        // r1.x = f16tof32(r0.x)
        EmitInst(body, DxbcOpcode.F16toF32, 0, [OpReg(DxbcOperandType.Temp, 1, 0x1), OpSrcSelect(DxbcOperandType.Temp, 0, 0)]);
        EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrcSelect(DxbcOperandType.Temp, 1, 0)]);
        EmitInst(body, DxbcOpcode.Ret, 0, []);
        return AssembleDxbc(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
    }

    private static uint[] OpReg(DxbcOperandType type, uint reg, byte mask) =>
        [2u | ((uint)mask << 4) | ((uint)type << 12) | (1u << 20), reg];

    private static uint[] OpSrc(DxbcOperandType type, uint reg) =>
        [2u | (1u << 2) | (0xE4u << 4) | ((uint)type << 12) | (1u << 20), reg];

    private static uint[] OpSrcSelect(DxbcOperandType type, uint reg, uint lane) =>
        [2u | (2u << 2) | (lane << 4) | ((uint)type << 12) | (1u << 20), reg];

    private static uint[] OpSimple(DxbcOperandType type, uint slot) =>
        [0u | ((uint)type << 12) | (1u << 20), slot];

    private static uint[] OpImm1(uint value) =>
        [1u | ((uint)DxbcOperandType.Immediate32 << 12), value];

    private static void EmitInst(List<uint> body, uint opcode, uint controls, params object[] parts)
    {
        var words = new List<uint> { 0u };
        foreach (var p in parts)
        {
            if (p is uint u) words.Add(u);
            else if (p is uint[] arr) words.AddRange(arr);
        }
        words[0] = (opcode & 0x7FFu) | ((controls & 0x1FFFu) << 11) | ((uint)words.Count << 24);
        body.AddRange(words);
    }

    private static byte[] AssembleDxbc(DxbcShaderStage stage, int major, int minor, List<SigSpec> inputs, List<SigSpec> outputs, List<uint> body)
    {
        var chunks = new List<(string FourCc, byte[] Payload)>();
        if (inputs.Count > 0) chunks.Add(("ISGN", BuildSigChunk(inputs)));
        if (outputs.Count > 0) chunks.Add(("OSGN", BuildSigChunk(outputs)));

        var shex = new byte[(2 + body.Count) * 4];
        BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan(0), ((uint)stage << 16) | ((uint)major << 4) | (uint)minor);
        BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan(4), (uint)(2 + body.Count));
        for (int i = 0; i < body.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan((2 + i) * 4), body[i]);
        }
        chunks.Add((major >= 5 ? "SHEX" : "SHDR", shex));

        int headerSize = 32 + chunks.Count * 4;
        int totalSize = headerSize + chunks.Sum(c => 8 + c.Payload.Length);
        var result = new byte[totalSize];
        Encoding.ASCII.GetBytes("DXBC", result.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(20), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(24), (uint)totalSize);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(28), (uint)chunks.Count);

        int cursor = headerSize;
        for (int i = 0; i < chunks.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(32 + i * 4), (uint)cursor);
            Encoding.ASCII.GetBytes(chunks[i].FourCc, result.AsSpan(cursor, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(cursor + 4), (uint)chunks[i].Payload.Length);
            chunks[i].Payload.CopyTo(result.AsSpan(cursor + 8));
            cursor += 8 + chunks[i].Payload.Length;
        }
        return result;
    }

    private static byte[] BuildSigChunk(List<SigSpec> specs)
    {
        var stringTable = new List<byte>();
        var offsets = new int[specs.Count];
        int entriesEnd = 8 + specs.Count * 24;
        for (int i = 0; i < specs.Count; i++)
        {
            offsets[i] = entriesEnd + stringTable.Count;
            stringTable.AddRange(Encoding.ASCII.GetBytes(specs[i].Name));
            stringTable.Add(0);
        }
        while ((entriesEnd + stringTable.Count) % 4 != 0) stringTable.Add(0);

        var data = new byte[entriesEnd + stringTable.Count];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0), (uint)specs.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 8u);
        for (int i = 0; i < specs.Count; i++)
        {
            int pos = 8 + i * 24;
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 0), (uint)offsets[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 4), specs[i].Index);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 8), (uint)specs[i].Sv);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 12), (uint)specs[i].CompType);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 16), specs[i].Register);
            data[pos + 20] = specs[i].Mask;
            data[pos + 21] = specs[i].Mask;
        }
        stringTable.CopyTo(data, entriesEnd);
        return data;
    }
}
