#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using AssetStudio;
using AssetStudio.ExternalMiddleware;
using AssetStudio.SpecializedExport;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class ExternalMiddlewareCoreTests
    {
        [Fact]
        public void Detect_PrefersSignatureMatchOverExtensionOnlyMatch()
        {
            var extOnlyModule = new StubMiddlewareModule(
                moduleId: "ext-only",
                displayName: "Extension Only",
                extensions: new[] { ".bank" },
                detectFunc: input => input.Extension == ".bank"
                    ? new ExternalDetectionResult
                    {
                        IsMatch = true,
                        ModuleId = "ext-only",
                        FormatId = "generic.bank",
                        DisplayName = "Generic Bank",
                        Kind = ExternalResourceKind.AudioBank,
                        Confidence = 0.90,
                        MatchedBySignature = false,
                        MatchedByExtension = true,
                        Evidence = new[] { "extension:.bank" }
                    }
                    : ExternalDetectionResult.NoMatch("ext-only"));

            var sigModule = new StubMiddlewareModule(
                moduleId: "sig-aware",
                displayName: "Signature Aware",
                extensions: new[] { ".bank" },
                detectFunc: input =>
                {
                    var span = input.HeaderSignatureBytes.Span;
                    bool hasRiff = span.Length >= 4
                        && span[0] == (byte)'R' && span[1] == (byte)'I'
                        && span[2] == (byte)'F' && span[3] == (byte)'F';
                    return hasRiff
                        ? new ExternalDetectionResult
                        {
                            IsMatch = true,
                            ModuleId = "sig-aware",
                            FormatId = "riff.bank",
                            DisplayName = "RIFF Bank",
                            Kind = ExternalResourceKind.AudioBank,
                            Confidence = 0.85,
                            MatchedBySignature = true,
                            MatchedByExtension = input.Extension == ".bank",
                            Evidence = new[] { "signature:RIFF" }
                        }
                        : ExternalDetectionResult.NoMatch("sig-aware");
                });

            var registry = new ExternalMiddlewareRegistry(new IExternalMiddlewareModule[] { extOnlyModule, sigModule });

            var input = new ExternalDiscoveryInput
            {
                FilePath = "C:\\game\\StreamingAssets\\Master.bank",
                Extension = ".bank",
                FileSizeBytes = 1024,
                HeaderSignatureBytes = Encoding.ASCII.GetBytes("RIFF\x00\x00\x00\x00FEV ")
            };

            var match = registry.Detect(input, out var diagnostics);

            Assert.NotNull(match);
            Assert.Empty(diagnostics);
            Assert.Equal("sig-aware", match!.ModuleId);
            Assert.True(match.MatchedBySignature);
        }

        [Fact]
        public void ResourceLimits_DefaultValuesAreGenerousAndEnforceSafetyBudgets()
        {
            var defaults = ExternalResourceLimits.Default;
            Assert.True(defaults.MaxContainerSizeBytes >= 2L * 1024 * 1024 * 1024);
            Assert.True(defaults.MaxEntryCount >= 100_000);
            Assert.True(defaults.MaxNestingDepth >= 16);
            Assert.True(defaults.MaxMediaDurationSeconds >= 86_400.0);

            var tight = new ExternalResourceLimits
            {
                MaxContainerSizeBytes = 1024,
                MaxDecompressedBytes = 4096,
                MaxDecompressionRatio = 10.0,
                MaxNestingDepth = 3,
                MaxEntryCount = 5,
                MaxMediaDurationSeconds = 30.0
            };

            // Within limits passes cleanly
            tight.EnsureWithinSizeLimit(1024, "bank");
            tight.EnsureWithinDecompressedSizeLimit(4000, compressedBytes: 500, "stream");
            tight.EnsureWithinNestingLimit(3, "nested");
            tight.EnsureWithinEntryLimit(5, "table");
            tight.EnsureWithinDurationLimit(30.0, "clip");

            // Oversized container
            var sizeEx = Assert.Throws<ExternalResourceLimitException>(() => tight.EnsureWithinSizeLimit(1025, "bank"));
            Assert.Equal(ExternalResourceLimitKind.ContainerSizeBytes, sizeEx.LimitKind);

            // Negative size
            Assert.Throws<ExternalResourceLimitException>(() => tight.EnsureWithinSizeLimit(-1, "bank"));

            // Decompression bomb by absolute bytes
            var decompBytesEx = Assert.Throws<ExternalResourceLimitException>(() => tight.EnsureWithinDecompressedSizeLimit(4097, compressedBytes: 2048, "bomb"));
            Assert.Equal(ExternalResourceLimitKind.DecompressedBytes, decompBytesEx.LimitKind);

            // Decompression bomb by ratio
            var ratioEx = Assert.Throws<ExternalResourceLimitException>(() => tight.EnsureWithinDecompressedSizeLimit(2000, compressedBytes: 100, "bomb"));
            Assert.Equal(ExternalResourceLimitKind.DecompressionRatio, ratioEx.LimitKind);

            // Excessive nesting depth
            var nestEx = Assert.Throws<ExternalResourceLimitException>(() => tight.EnsureWithinNestingLimit(4, "nested"));
            Assert.Equal(ExternalResourceLimitKind.NestingDepth, nestEx.LimitKind);

            // Excessive entry count
            var entryEx = Assert.Throws<ExternalResourceLimitException>(() => tight.EnsureWithinEntryLimit(6, "entries"));
            Assert.Equal(ExternalResourceLimitKind.EntryCount, entryEx.LimitKind);

            // Excessive duration & NaN
            var durEx = Assert.Throws<ExternalResourceLimitException>(() => tight.EnsureWithinDurationLimit(30.5, "audio"));
            Assert.Equal(ExternalResourceLimitKind.MediaDurationSeconds, durEx.LimitKind);
            Assert.Throws<ExternalResourceLimitException>(() => tight.EnsureWithinDurationLimit(double.NaN, "audio"));
        }

        [Fact]
        public void Registry_IsolatesThrowingModuleWithoutAffectingHealthyModules()
        {
            var throwingModule = new StubMiddlewareModule(
                moduleId: "broken-module",
                displayName: "Broken Module",
                extensions: new[] { ".bank" },
                detectFunc: _ => throw new InvalidOperationException("Simulated detector crash"));

            var healthyModule = new StubMiddlewareModule(
                moduleId: "healthy-module",
                displayName: "Healthy Module",
                extensions: new[] { ".bank" },
                detectFunc: input => new ExternalDetectionResult
                {
                    IsMatch = true,
                    ModuleId = "healthy-module",
                    FormatId = "healthy.bank",
                    DisplayName = "Healthy Bank",
                    Kind = ExternalResourceKind.AudioBank,
                    Confidence = 0.95,
                    MatchedBySignature = true,
                    MatchedByExtension = true
                },
                readFunc: (input, _) => new ExternalContainerReadResult
                {
                    Success = true,
                    Resource = new ExternalResourceDescriptor
                    {
                        ResourceId = input.FileName,
                        ModuleId = "healthy-module",
                        FormatId = "healthy.bank",
                        DisplayName = input.FileName,
                        Kind = ExternalResourceKind.AudioBank,
                        FilePath = input.FilePath,
                        FileSizeBytes = input.FileSizeBytes,
                        DetectionConfidence = 0.95
                    }
                });

            var registry = new ExternalMiddlewareRegistry(new IExternalMiddlewareModule[] { throwingModule, healthyModule });
            var input = new ExternalDiscoveryInput
            {
                FilePath = "C:\\project\\StreamingAssets\\Audio.bank",
                Extension = ".bank",
                FileSizeBytes = 256
            };

            var readResult = registry.InspectInput(input, ExternalResourceLimits.Default);

            Assert.True(readResult.Success);
            Assert.NotNull(readResult.Resource);
            Assert.Equal("healthy-module", readResult.Resource!.ModuleId);
            Assert.Contains(readResult.Diagnostics, d => d.Code == "EXT_MODULE_DETECTION_ERROR");
        }

        [Fact]
        public void Registry_ReturnsCompleteCapabilityAndLicenseMatrix()
        {
            var module = new StubMiddlewareModule(
                moduleId: "sample-audio",
                displayName: "Sample Audio Middleware",
                extensions: new[] { ".bnk", ".wem", ".BNK" },
                licenseInfo: new ExternalModuleLicenseInfo(
                    ModuleName: "Sample Audio Middleware",
                    LicenseSpdx: "MIT",
                    Redistributable: true,
                    RequiresExternalSdk: false,
                    Notes: "Pure managed clean-room reader.",
                    UsesNativeCode: false),
                capabilities: ExternalModuleCapability.Detection
                    | ExternalModuleCapability.ContainerInspection
                    | ExternalModuleCapability.AudioDecoding
                    | ExternalModuleCapability.AudioPreview
                    | ExternalModuleCapability.AudioExport
                    | ExternalModuleCapability.MetadataExport,
                decoder: new SyntheticPcmDecoder());

            var registry = new ExternalMiddlewareRegistry(new[] { module });
            var matrix = registry.GetCapabilityAndLicenseMatrix();

            Assert.Single(matrix);
            var entry = matrix[0];
            Assert.Equal("sample-audio", entry.ModuleId);
            Assert.Equal("MIT", entry.LicenseInfo.LicenseSpdx);
            Assert.True(entry.LicenseInfo.Redistributable);
            Assert.False(entry.LicenseInfo.RequiresExternalSdk);
            Assert.False(entry.LicenseInfo.UsesNativeCode);
            Assert.True(entry.HasDetector);
            Assert.True(entry.HasContainerReader);
            Assert.True(entry.HasAudioDecoder);
            Assert.True(entry.HasPreviewer);
            Assert.True(entry.HasExporter);
            Assert.Equal(new[] { ".bnk", ".wem" }, entry.SupportedExtensions);
        }

        [Fact]
        public void CreateDefault_RegistersBuiltInFmodWwiseAndCriwareModulesWithCompleteLicenseMatrix()
        {
            var startupDiagnostics = new List<ExternalDiagnostic>();
            var registry = ExternalMiddlewareRegistry.CreateDefault(startupDiagnostics: startupDiagnostics);

            Assert.Empty(startupDiagnostics);

            var matrix = registry.GetCapabilityAndLicenseMatrix();
            var byId = matrix.ToDictionary(m => m.ModuleId, StringComparer.OrdinalIgnoreCase);

            string[] expectedIds = { "fmod-audio", "wwise-audio", "criware-audio" };
            foreach (string id in expectedIds)
            {
                Assert.True(byId.ContainsKey(id), $"Expected built-in module '{id}' to be registered by CreateDefault().");
                var entry = byId[id];
                Assert.Equal("MIT", entry.LicenseInfo.LicenseSpdx);
                Assert.True(entry.LicenseInfo.Redistributable);
                Assert.False(entry.LicenseInfo.RequiresExternalSdk);
                Assert.False(entry.LicenseInfo.UsesNativeCode);
                Assert.True(entry.HasDetector);
                Assert.True(entry.HasContainerReader);
                Assert.True(entry.HasAudioDecoder);
                Assert.True(entry.HasPreviewer);
                Assert.True(entry.HasExporter);
                Assert.NotEmpty(entry.SupportedExtensions);
            }

            Assert.Contains(".bank", byId["fmod-audio"].SupportedExtensions);
            Assert.Contains(".bnk", byId["wwise-audio"].SupportedExtensions);
            Assert.Contains(".wem", byId["wwise-audio"].SupportedExtensions);
            Assert.Contains(".acb", byId["criware-audio"].SupportedExtensions);
            Assert.Contains(".awb", byId["criware-audio"].SupportedExtensions);
        }

        [Fact]
        public void ProjectAssociationService_ScoresEvidenceAndRejectsWeakMatches()
        {
            var resources = new[]
            {
                new ExternalResourceDescriptor
                {
                    ResourceId = "StreamingAssets/Audio/Master.bank",
                    ModuleId = "fmod",
                    FormatId = "fmod.bank",
                    DisplayName = "Master.bank",
                    Kind = ExternalResourceKind.AudioBank,
                    FilePath = "C:\\Project\\StreamingAssets\\Audio\\Master.bank",
                    RelativePath = "StreamingAssets/Audio/Master.bank",
                    CompanionPaths = new[] { "C:\\Project\\StreamingAssets\\Audio\\Master.strings.bank" }
                },
                new ExternalResourceDescriptor
                {
                    ResourceId = "StreamingAssets/Audio/Bgm.awb",
                    ModuleId = "criware",
                    FormatId = "criware.awb",
                    DisplayName = "Bgm.awb",
                    Kind = ExternalResourceKind.AudioArchive,
                    FilePath = "C:\\Project\\StreamingAssets\\Audio\\Bgm.awb",
                    RelativePath = "StreamingAssets/Audio/Bgm.awb",
                    CompanionPaths = new[] { "C:\\Project\\StreamingAssets\\Audio\\Bgm.acb" }
                }
            };

            var unityAssets = new[]
            {
                new ExternalUnityAssetReference
                {
                    AssetPath = "Assets/Config/AudioManifest.json",
                    AssetName = "AudioManifest",
                    AssetType = nameof(TextAsset),
                    PathId = 101,
                    TextPreview = "{ \"banks\": [ \"StreamingAssets/Audio/Master.bank\" ] }"
                },
                new ExternalUnityAssetReference
                {
                    AssetPath = "Assets/Scenes/Main.unity",
                    AssetName = "CriAtomLoader",
                    AssetType = nameof(MonoBehaviour),
                    PathId = 202,
                    ReferencedStrings = new[] { "Bgm.acb" }
                },
                new ExternalUnityAssetReference
                {
                    AssetPath = "Assets/UI/Button.prefab",
                    AssetName = "UI",
                    AssetType = nameof(MonoBehaviour),
                    PathId = 303,
                    ReferencedStrings = new[] { "UnrelatedValue" }
                }
            };

            var service = new ExternalProjectAssociationService();
            var associations = service.Associate(resources, unityAssets);

            Assert.Equal(2, associations.Count);

            var masterAssoc = associations.Single(a => a.ExternalResourcePath.EndsWith("Master.bank", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(ExternalAssociationEvidenceKind.TextAssetReference, masterAssoc.EvidenceKind);
            Assert.True(masterAssoc.Confidence >= 0.90);
            Assert.NotEmpty(masterAssoc.EvidenceDetails);

            var bgmAssoc = associations.Single(a => a.ExternalResourcePath.EndsWith("Bgm.awb", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(ExternalAssociationEvidenceKind.CompanionBankReference, bgmAssoc.EvidenceKind);
            Assert.True(bgmAssoc.Confidence >= 0.70);

            var attached = service.AttachAssociations(resources, associations);
            Assert.Single(attached[0].Associations);
            Assert.Single(attached[1].Associations);
        }

        [Fact]
        public void PreviewerAndExporter_HandleProtectedUndecodableAndLoopingStreamsGracefully()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "AssetStudio_ExtMwTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string dummyBankPath = Path.Combine(tempDir, "TestAudio.bank");
                File.WriteAllBytes(dummyBankPath, Encoding.ASCII.GetBytes("RIFF\x10\x00\x00\x00TEST"));

                var decoder = new SyntheticPcmDecoder();
                var previewer = new DefaultExternalResourcePreviewer(decoder);
                var exporter = new DefaultExternalResourceExporter(decoder);

                var decodableLoopStream = new ExternalStreamDescriptor
                {
                    Id = "stream-1",
                    Name = "LoopTrack",
                    Codec = "PCM16",
                    Channels = 1,
                    SampleRate = 8000,
                    BitsPerSample = 16,
                    DurationSeconds = 2.0,
                    SampleCount = 16000,
                    IsLooping = true,
                    LoopStart = 1000,
                    LoopEnd = 12000,
                    IsDecodable = true,
                    IsEncrypted = false
                };

                var encryptedStream = new ExternalStreamDescriptor
                {
                    Id = "stream-2",
                    Name = "ProtectedTrack",
                    Codec = "HCA-ENC",
                    Channels = 2,
                    SampleRate = 48000,
                    IsEncrypted = true,
                    IsDecodable = false,
                    ProtectionStatus = ExternalProtectionStatus.Encrypted
                };

                var unsupportedStream = new ExternalStreamDescriptor
                {
                    Id = "stream-3",
                    Name = "UnsupportedTrack",
                    Codec = "PROPRIETARY_X",
                    Channels = 2,
                    SampleRate = 44100,
                    IsEncrypted = false,
                    IsDecodable = false,
                    UnsupportedReason = "Proprietary codec requires external SDK."
                };

                var input = ExternalDiscoveryInput.FromFile(dummyBankPath);

                // Preview bounded duration trims 2.0s stream down to 0.5s
                var previewOk = previewer.CreatePreview(
                    input,
                    decodableLoopStream,
                    new ExternalPreviewOptions { MaxDurationSeconds = 0.5, MaxPreviewBytes = 1024 * 1024 });
                Assert.True(previewOk.Success);
                Assert.True(previewOk.IsTruncated);
                Assert.NotNull(previewOk.WavBytes);
                Assert.InRange(previewOk.PreviewDurationSeconds, 0.45, 0.55);

                // Preview rejects encrypted stream cleanly without bypassing protection
                var previewEnc = previewer.CreatePreview(input, encryptedStream);
                Assert.False(previewEnc.Success);
                Assert.Contains(previewEnc.Diagnostics, d => d.Code == "EXT_PREVIEW_PROTECTED");

                // Preview rejects unsupported codec with explicit loss diagnostic
                var previewUnsup = previewer.CreatePreview(input, unsupportedStream);
                Assert.False(previewUnsup.Success);
                Assert.Contains(previewUnsup.Diagnostics, d => d.Code == "EXT_PREVIEW_UNSUPPORTED_CODEC");

                // Exporter exports decodable stream with WAV 'smpl' loop chunk, skips protected/unsupported, and writes JSON sidecar
                string outDir = Path.Combine(tempDir, "out");
                var descriptor = new ExternalResourceDescriptor
                {
                    ResourceId = "TestAudio.bank",
                    ModuleId = "test-mod",
                    FormatId = "test.bank",
                    DisplayName = "TestAudio",
                    Kind = ExternalResourceKind.AudioBank,
                    FilePath = dummyBankPath,
                    FileSizeBytes = 16,
                    Streams = new[] { decodableLoopStream, encryptedStream, unsupportedStream }
                };

                var exportResult = exporter.Export(input, descriptor, outDir);
                Assert.True(exportResult.Success);
                Assert.NotNull(exportResult.MetadataSidecarPath);
                Assert.True(File.Exists(exportResult.MetadataSidecarPath!));

                var exportedLoop = exportResult.Streams.Single(s => s.StreamId == "stream-1");
                Assert.True(exportedLoop.Exported);
                Assert.True(exportedLoop.LoopChunkWritten);
                Assert.True(File.Exists(exportedLoop.OutputPath!));

                byte[] exportedWav = File.ReadAllBytes(exportedLoop.OutputPath!);
                Assert.True(AudioMetadataExporter.TryInspectWav(exportedWav, out var wavInfo));
                Assert.True(wavInfo.HasSmplChunk);
                Assert.Equal(1000u, wavInfo.LoopStartSample);
                Assert.Equal(12000u, wavInfo.LoopEndSample);

                var skippedEnc = exportResult.Streams.Single(s => s.StreamId == "stream-2");
                Assert.False(skippedEnc.Exported);
                Assert.Contains("Encrypted", skippedEnc.SkippedReason, StringComparison.OrdinalIgnoreCase);

                var skippedUnsup = exportResult.Streams.Single(s => s.StreamId == "stream-3");
                Assert.False(skippedUnsup.Exported);

                using var sidecarDoc = JsonDocument.Parse(File.ReadAllText(exportResult.MetadataSidecarPath!));
                Assert.Equal(1, sidecarDoc.RootElement.GetProperty("schemaVersion").GetInt32());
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
        public void ScanDirectory_EnforcesNestingAndEntryLimitsSafely()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "AssetStudio_ExtScan_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string deepDir = Path.Combine(tempDir, "a", "b", "c");
                Directory.CreateDirectory(deepDir);
                File.WriteAllBytes(Path.Combine(tempDir, "root.bank"), Encoding.ASCII.GetBytes("RIFF1234"));
                File.WriteAllBytes(Path.Combine(deepDir, "deep.bank"), Encoding.ASCII.GetBytes("RIFF1234"));

                var module = new StubMiddlewareModule(
                    moduleId: "scan-mod",
                    displayName: "Scan Module",
                    extensions: new[] { ".bank" },
                    detectFunc: input => new ExternalDetectionResult
                    {
                        IsMatch = input.Extension == ".bank",
                        ModuleId = "scan-mod",
                        FormatId = "scan.bank",
                        DisplayName = input.FileName,
                        Kind = ExternalResourceKind.AudioBank,
                        Confidence = 0.9,
                        MatchedBySignature = true,
                        MatchedByExtension = true
                    });

                var registry = new ExternalMiddlewareRegistry(new[] { module });
                var report = registry.ScanDirectory(
                    tempDir,
                    new ExternalScanOptions
                    {
                        Limits = new ExternalResourceLimits { MaxNestingDepth = 1 },
                        InspectMatchedContainers = true
                    });

                Assert.Single(report.Resources);
                Assert.Equal("root.bank", report.Resources[0].DisplayName);
                Assert.Contains(report.Diagnostics, d => d.Code == "EXT_LIMIT_EXCEEDED");
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        private sealed class SyntheticPcmDecoder : IExternalAudioDecoder
        {
            public bool CanDecodeCodec(string codec) =>
                string.Equals(codec, "PCM16", StringComparison.OrdinalIgnoreCase);

            public ExternalDecodeResult DecodeStream(
                ExternalDiscoveryInput input,
                ExternalStreamDescriptor stream,
                ExternalDecodeOptions? options = null,
                CancellationToken cancellationToken = default)
            {
                int sampleRate = stream.SampleRate > 0 ? stream.SampleRate : 8000;
                int channels = stream.Channels > 0 ? stream.Channels : 1;
                int sampleCount = stream.SampleCount > 0 ? (int)stream.SampleCount : sampleRate;
                byte[] wav = BuildSilentPcm16Wav(sampleRate, channels, sampleCount);
                return new ExternalDecodeResult
                {
                    Success = true,
                    StreamId = stream.Id,
                    WavBytes = wav,
                    SampleRate = sampleRate,
                    Channels = channels,
                    BitsPerSample = 16,
                    DurationSeconds = (double)sampleCount / sampleRate
                };
            }

            private static byte[] BuildSilentPcm16Wav(int sampleRate, int channels, int sampleCount)
            {
                int frameBytes = channels * 2;
                int dataBytes = sampleCount * frameBytes;
                byte[] wav = new byte[44 + dataBytes];
                var span = wav.AsSpan();
                span[0] = (byte)'R';
                span[1] = (byte)'I';
                span[2] = (byte)'F';
                span[3] = (byte)'F';
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), (uint)(wav.Length - 8));
                span[8] = (byte)'W';
                span[9] = (byte)'A';
                span[10] = (byte)'V';
                span[11] = (byte)'E';
                span[12] = (byte)'f';
                span[13] = (byte)'m';
                span[14] = (byte)'t';
                span[15] = (byte)' ';
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(16, 4), 16u);
                BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(20, 2), 1);
                BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(22, 2), (ushort)channels);
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(24, 4), (uint)sampleRate);
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(28, 4), (uint)(sampleRate * frameBytes));
                BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(32, 2), (ushort)frameBytes);
                BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(34, 2), 16);
                span[36] = (byte)'d';
                span[37] = (byte)'a';
                span[38] = (byte)'t';
                span[39] = (byte)'a';
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(40, 4), (uint)dataBytes);
                return wav;
            }
        }

        private sealed class StubMiddlewareModule : IExternalMiddlewareModule, IExternalResourceDetector, IExternalContainerReader
        {
            private readonly Func<ExternalDiscoveryInput, ExternalDetectionResult>? _detectFunc;
            private readonly Func<ExternalDiscoveryInput, ExternalResourceLimits, ExternalContainerReadResult>? _readFunc;

            public StubMiddlewareModule(
                string moduleId,
                string displayName,
                IReadOnlyCollection<string> extensions,
                Func<ExternalDiscoveryInput, ExternalDetectionResult>? detectFunc = null,
                Func<ExternalDiscoveryInput, ExternalResourceLimits, ExternalContainerReadResult>? readFunc = null,
                ExternalModuleLicenseInfo? licenseInfo = null,
                ExternalModuleCapability capabilities = ExternalModuleCapability.Detection | ExternalModuleCapability.ContainerInspection,
                IExternalAudioDecoder? decoder = null)
            {
                ModuleId = moduleId;
                DisplayName = displayName;
                SupportedExtensions = extensions;
                _detectFunc = detectFunc;
                _readFunc = readFunc;
                LicenseInfo = licenseInfo ?? new ExternalModuleLicenseInfo(displayName, "MIT", true, false, "Test stub.");
                Capabilities = capabilities;
                AudioDecoder = decoder;
            }

            public string ModuleId { get; }
            public string DisplayName { get; }
            public ExternalModuleLicenseInfo LicenseInfo { get; }
            public ExternalModuleCapability Capabilities { get; }
            public IExternalResourceDetector? Detector => this;
            public IExternalContainerReader? ContainerReader => this;
            public IExternalAudioDecoder? AudioDecoder { get; }
            public IExternalResourcePreviewer? Previewer => null;
            public IExternalResourceExporter? Exporter => null;
            public IReadOnlyCollection<string> SupportedExtensions { get; }

            public ExternalDetectionResult Detect(ExternalDiscoveryInput input) =>
                _detectFunc != null ? _detectFunc(input) : ExternalDetectionResult.NoMatch(ModuleId);

            public ExternalContainerReadResult ReadContainer(
                ExternalDiscoveryInput input,
                ExternalResourceLimits limits,
                CancellationToken cancellationToken = default)
            {
                if (_readFunc != null)
                {
                    return _readFunc(input, limits);
                }

                return new ExternalContainerReadResult
                {
                    Success = true,
                    Resource = new ExternalResourceDescriptor
                    {
                        ResourceId = input.FileName,
                        ModuleId = ModuleId,
                        FormatId = ModuleId + ".stub",
                        DisplayName = input.FileName,
                        Kind = ExternalResourceKind.AudioBank,
                        FilePath = input.FilePath,
                        FileSizeBytes = input.FileSizeBytes,
                        DetectionConfidence = 0.9
                    }
                };
            }
        }
    }
}
