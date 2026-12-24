#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services.Audio;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.ExternalMiddleware;
using AssetStudio.ExternalMiddleware.Auxiliary;
using AssetStudio.ExternalMiddleware.Criware;
using AssetStudio.ExternalMiddleware.Fmod;
using AssetStudio.ExternalMiddleware.Video;
using AssetStudio.ExternalMiddleware.Wwise;
using AssetStudio.Modding;
using AssetStudio.Multimedia;
using AssetStudio.SpecializedExport;
using FFmpegVideoPlayer.Core;

namespace AssetStudio.Avalonia.Services.Middleware
{
    public interface IExternalMiddlewarePlaybackHost
    {
        bool IsClosed { get; }
        bool HasVideoPlayer { get; }
        bool VideoPlayerHasMediaLoaded { get; }
        bool VideoPlayerIsPlaying { get; }
        string? VideoPlayerCurrentMediaPath { get; }
        long VideoPlayerPositionMs { get; }
        long VideoPlayerDurationMs { get; }
        int VideoPlayerVolume { set; }

        void PostToUi(Action action);
        void StartAudioTimer();
        void StopAudioTimer();
        void SetAudioSliderPermille(double permille);
        double? GetAudioSliderPermille();

        void StartVideoTimer();
        void StopVideoTimer();
        void SetVideoSliderPermille(double permille);
        double? GetVideoSliderPermille();

        Task<bool> OpenVideoAsync(string filePath, CancellationToken cancellationToken);
        void PlayVideo();
        void PauseVideo();
        void StopVideo();
        void SeekVideo(float normalizedPosition);
        void SetVideoFallbackDuration(long durationMs);
        void ResetVideoMedia(Action? onTeardownCompleted);
    }

    public readonly record struct ExternalMiddlewareKeySnapshot(
        ExternalMiddlewareKeyProfileSet EffectiveProfiles,
        ulong? UserDecryptionKey,
        ushort? UserDecryptionSubkey,
        string? FmodDecryptionKey);

    public sealed class ExternalResourceInspectionData
    {
        public required IReadOnlyList<ExternalStreamItemViewModel> Streams { get; init; }
        public required IReadOnlyList<ExternalDiagnosticItemViewModel> Diagnostics { get; init; }
        public required IReadOnlyList<ExternalKeyValueItemViewModel> Metadata { get; init; }
        public required IReadOnlyList<string> Companions { get; init; }
        public required IReadOnlyList<ExternalEventItemViewModel> Events { get; init; }
        public required IReadOnlyList<ExternalKeyValueItemViewModel> Associations { get; init; }
        public required string LicenseSummary { get; init; }
    }

    public readonly record struct ExternalPreviewAvailability(
        bool CanPlaySelectedStream,
        double AudioDurationSeconds,
        string AudioPreviewSummary,
        bool CanPreviewVideo,
        double VideoDurationSeconds,
        string VideoPreviewSummary);

    public sealed record ExternalKeyProfileDisplayState(
        IReadOnlyList<ExternalKeyValueItemViewModel> Entries,
        string StatusText);

    public readonly record struct ExternalAudioPreviewPreparationOutcome(
        ExternalAudioPreviewPreparationResult Result,
        string? StatusText,
        bool UpdateDuration);

    public readonly record struct ExternalVideoPreviewPreparationOutcome(
        ExternalVideoPreviewPreparationResult Result,
        double DurationSeconds,
        string? StatusText,
        bool ClearActivePath);

    public sealed class ExternalMiddlewareSessionService : IDisposable
    {
        public const string FilterAll = "All";
        public const string FilterFmod = "FMOD";
        public const string FilterWwise = "Wwise";
        public const string FilterCriwareAudio = "CRIWARE Audio";
        public const string FilterExternalVideo = "External Video";
        public const string FilterAuxiliary = "Auxiliary";

        private static readonly string[] BuiltInModuleFilterNames =
        {
            FilterAll,
            FilterFmod,
            FilterWwise,
            FilterCriwareAudio,
            FilterExternalVideo,
            FilterAuxiliary
        };

        private static readonly string[] KindFilterChoices =
        {
            FilterAll,
            nameof(ExternalResourceKind.AudioBank),
            nameof(ExternalResourceKind.AudioStream),
            nameof(ExternalResourceKind.AudioCueSheet),
            nameof(ExternalResourceKind.AudioArchive),
            nameof(ExternalResourceKind.Container),
            nameof(ExternalResourceKind.Other),
            nameof(ExternalResourceKind.Unknown)
        };

        private static readonly HashSet<string> DirectVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4",
            ".m4v",
            ".mov",
            ".webm",
            ".mkv",
            ".ogv"
        };

        private static readonly HashSet<string> DirectVideoFormatIds = new(StringComparer.OrdinalIgnoreCase)
        {
            ExternalVideoModule.IsoBmffMp4FormatId,
            ExternalVideoModule.IsoBmffMovFormatId,
            ExternalVideoModule.WebmFormatId,
            ExternalVideoModule.MatroskaFormatId,
            ExternalVideoModule.OggVideoFormatId
        };

        private readonly ExternalMiddlewareRegistry _registry;
        private readonly List<ExternalDiagnostic> _startupDiagnostics = new();
        private readonly object _tempTrackingGate = new();
        private readonly HashSet<string> _trackedTempDirectories = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _tempFileToDirectory = new(StringComparer.OrdinalIgnoreCase);

        private IExternalMiddlewarePlaybackHost? _playbackHost;
        private ExternalMiddlewareViewModel? _attachedViewModel;
        private readonly SemaphoreSlim _pcmLoadGate = new(1, 1);
        private readonly object _pcmGateLifecycleLock = new();
        private int _audioOpsInFlight;
        private bool _pcmGateDisposed;
        private AudioPlaybackService? _audioPlaybackService;
        private IPcmAudioPlayer? _pcmWavePreviewPlayer;
        private CancellationTokenSource? _audioLoadCts;
        private CancellationTokenSource? _videoLoadCts;
        private string? _sessionTempDirectory;
        private string? _loadedAudioStreamKey;
        private bool _isAudioDragging;
        private long _audioDragSeekGeneration;
        private bool _isVideoDragging;
        private long _audioGeneration;
        private long _videoGeneration;
        private int _disposed;

        public ExternalMiddlewareSessionService(ExternalMiddlewareRegistry? registry = null)
        {
            _registry = registry ?? ExternalMiddlewareRegistry.CreateDefault(startupDiagnostics: _startupDiagnostics);
        }

        public ExternalMiddlewareRegistry Registry => _registry;
        public IReadOnlyList<ExternalDiagnostic> StartupDiagnostics => _startupDiagnostics;
        public IReadOnlyList<string> KindFilterOptions => KindFilterChoices;

        public IReadOnlyList<string> BuildModuleFilterOptions()
        {
            var list = new List<string>(BuiltInModuleFilterNames);
            var seen = new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);

            foreach (var module in _registry.Modules)
            {
                string label = MapModuleIdToFilterName(module.ModuleId);
                if (!string.IsNullOrWhiteSpace(label) && seen.Add(label))
                {
                    list.Add(label);
                }
            }

            return list;
        }

        public string MapModuleIdToFilterName(string moduleId)
        {
            if (string.Equals(moduleId, FmodAudioModule.DefaultModuleId, StringComparison.OrdinalIgnoreCase))
            {
                return FilterFmod;
            }

            if (string.Equals(moduleId, WwiseAudioModule.DefaultModuleId, StringComparison.OrdinalIgnoreCase))
            {
                return FilterWwise;
            }

            if (string.Equals(moduleId, CriwareAudioModule.DefaultModuleId, StringComparison.OrdinalIgnoreCase))
            {
                return FilterCriwareAudio;
            }

            if (string.Equals(moduleId, ExternalVideoModule.DefaultModuleId, StringComparison.OrdinalIgnoreCase))
            {
                return FilterExternalVideo;
            }

            if (string.Equals(moduleId, AuxiliaryDataModule.DefaultModuleId, StringComparison.OrdinalIgnoreCase))
            {
                return FilterAuxiliary;
            }

            var registered = _registry.GetModule(moduleId);
            if (registered != null && !string.IsNullOrWhiteSpace(registered.DisplayName))
            {
                return registered.DisplayName;
            }

            return moduleId;
        }

        public Task<ExternalDiscoveryReport> ScanDirectoryAsync(
            string rootDirectory,
            bool recursive,
            bool probeUnknownExtensions,
            CancellationToken cancellationToken)
        {
            var options = new ExternalScanOptions
            {
                Recursive = recursive,
                InspectMatchedContainers = true,
                ProbeUnknownExtensions = probeUnknownExtensions
            };

            return Task.Run(
                () => _registry.ScanDirectory(rootDirectory, options, cancellationToken),
                cancellationToken);
        }

        public IReadOnlyList<ExternalResourceItemViewModel> BuildResourceItems(ExternalDiscoveryReport report)
        {
            var orderedResources = report.Resources
                .OrderBy(r => r.ModuleId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.RelativePath ?? r.FilePath, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var items = new List<ExternalResourceItemViewModel>(orderedResources.Length);
            for (int i = 0; i < orderedResources.Length; i++)
            {
                var res = orderedResources[i];
                string moduleName = MapModuleIdToFilterName(res.ModuleId);
                items.Add(new ExternalResourceItemViewModel(res, moduleName));
            }

            return items;
        }

        public IReadOnlyList<ExternalModuleMatrixItemViewModel> BuildModuleMatrix(
            IReadOnlyList<ExternalModuleMatrixEntry>? entries = null)
        {
            var source = entries ?? _registry.GetCapabilityAndLicenseMatrix();
            var result = new List<ExternalModuleMatrixItemViewModel>(source.Count);
            for (int i = 0; i < source.Count; i++)
            {
                result.Add(new ExternalModuleMatrixItemViewModel(source[i]));
            }

            return result;
        }

        public static IReadOnlyList<ExternalResourceItemViewModel> FilterResources(
            IReadOnlyList<ExternalResourceItemViewModel> allResources,
            string moduleFilter,
            string kindFilter,
            string searchText)
        {
            string query = searchText.Trim();
            var filtered = new List<ExternalResourceItemViewModel>(allResources.Count);
            for (int i = 0; i < allResources.Count; i++)
            {
                var item = allResources[i];
                if (!MatchesModuleFilter(item, moduleFilter))
                {
                    continue;
                }

                if (!MatchesKindFilter(item, kindFilter))
                {
                    continue;
                }

                if (!MatchesSearch(item, query))
                {
                    continue;
                }

                filtered.Add(item);
            }

            return filtered;
        }

        public static ulong? TryParseUserDecryptionKey(string? text)
        {
            return ExternalMiddlewareKeyProfileSet.TryParseUInt64Key(text ?? string.Empty, out ulong parsed)
                ? parsed
                : null;
        }

        public static ushort? TryParseUserDecryptionSubkey(string? text)
        {
            return ExternalMiddlewareKeyProfileSet.TryParseUInt16Subkey(text ?? string.Empty, out ushort parsed)
                ? parsed
                : null;
        }

        public static string? TryNormalizeFmodDecryptionKey(string? text)
        {
            string trimmed = (text ?? string.Empty).Trim();
            return string.IsNullOrEmpty(trimmed) ? null : trimmed;
        }

        public static ExternalMiddlewareKeyProfileSet BuildEffectiveKeyProfiles(
            ExternalMiddlewareKeyProfileSet baseProfiles,
            string? userKeyText,
            string? userSubkeyText,
            string? fmodKeyText)
        {
            ExternalMiddlewareKeyProfileSet effective = baseProfiles;
            ulong? inlineHcaKey = TryParseUserDecryptionKey(userKeyText);
            ushort? inlineHcaSubkey = TryParseUserDecryptionSubkey(userSubkeyText);
            if (inlineHcaKey.HasValue)
            {
                effective = effective.WithCriwareHcaKey(new CriwareHcaKeyProfile
                {
                    Name = "inline_hca_key",
                    Pattern = "*",
                    KeyCode = inlineHcaKey.Value,
                    SubKey = inlineHcaSubkey
                });
            }

            string? inlineFmodKey = TryNormalizeFmodDecryptionKey(fmodKeyText);
            if (!string.IsNullOrEmpty(inlineFmodKey)
                && ExternalMiddlewareKeyProfileSet.TryParseFmodKeyBytes(inlineFmodKey, out _, out _))
            {
                effective = effective.WithFmodFsbKey(new FmodFsbKeyProfile
                {
                    Name = "inline_fmod_key",
                    Pattern = "*",
                    FsbKey = inlineFmodKey,
                    CipherMode = FmodFsbCipherMode.Auto
                });
            }

            return effective;
        }

        public static ExternalMiddlewareKeySnapshot CreateKeySnapshot(
            ExternalMiddlewareKeyProfileSet baseProfiles,
            string? userKeyText,
            string? userSubkeyText,
            string? fmodKeyText)
        {
            ulong? userKey = TryParseUserDecryptionKey(userKeyText);
            ushort? userSubkey = TryParseUserDecryptionSubkey(userSubkeyText);
            string? fmodKey = TryNormalizeFmodDecryptionKey(fmodKeyText);
            var effective = BuildEffectiveKeyProfiles(baseProfiles, userKeyText, userSubkeyText, fmodKeyText);
            return new ExternalMiddlewareKeySnapshot(effective, userKey, userSubkey, fmodKey);
        }

        public void SyncKeyProfilesToModules(ExternalMiddlewareKeyProfileSet effectiveProfiles)
        {
            var moduleProfiles = effectiveProfiles.HasAnyKeys ? effectiveProfiles : null;
            if (_registry.GetModule(CriwareAudioModule.DefaultModuleId) is CriwareAudioModule criModule)
            {
                criModule.KeyProfiles = moduleProfiles;
            }

            if (_registry.GetModule(FmodAudioModule.DefaultModuleId) is FmodAudioModule fmodModule)
            {
                fmodModule.KeyProfiles = moduleProfiles;
            }

            if (_registry.GetModule(WwiseAudioModule.DefaultModuleId) is WwiseAudioModule wwiseModule)
            {
                wwiseModule.KeyProfiles = moduleProfiles;
            }
        }

        public static ExternalKeyProfileDisplayState BuildKeyProfileDisplayState(
            ExternalMiddlewareKeyProfileSet effectiveProfiles)
        {
            var entries = new List<ExternalKeyValueItemViewModel>();
            for (int i = 0; i < effectiveProfiles.CriwareHcaKeys.Count; i++)
            {
                var p = effectiveProfiles.CriwareHcaKeys[i];
                string sub = p.SubKey.HasValue ? $", subKey=0x{p.SubKey.Value:X4}" : string.Empty;
                string scope = string.IsNullOrWhiteSpace(p.Pattern) ? "*" : p.Pattern;
                entries.Add(new ExternalKeyValueItemViewModel(
                    $"CRIWARE HCA ({p.Name})",
                    $"pattern={scope}, key=0x{p.KeyCode:X16}{sub}"));
            }

            for (int i = 0; i < effectiveProfiles.FmodFsbKeys.Count; i++)
            {
                var p = effectiveProfiles.FmodFsbKeys[i];
                string scope = string.IsNullOrWhiteSpace(p.Pattern) ? "*" : p.Pattern;
                entries.Add(new ExternalKeyValueItemViewModel(
                    $"FMOD FSB5 ({p.Name})",
                    $"pattern={scope}, mode={p.CipherMode}"));
            }

            for (int i = 0; i < effectiveProfiles.SeededFnvXorProfiles.Count; i++)
            {
                var p = effectiveProfiles.SeededFnvXorProfiles[i];
                string scope = string.IsNullOrWhiteSpace(p.Pattern) ? "*" : p.Pattern;
                entries.Add(new ExternalKeyValueItemViewModel(
                    $"Wwise Seeded-FNV-XOR ({p.Name})",
                    $"pattern={scope}, magic={p.MagicHex ?? "-"}"));
            }

            for (int i = 0; i < effectiveProfiles.XxteaTextProfiles.Count; i++)
            {
                var p = effectiveProfiles.XxteaTextProfiles[i];
                string scope = string.IsNullOrWhiteSpace(p.Pattern) ? "*" : p.Pattern;
                entries.Add(new ExternalKeyValueItemViewModel(
                    $"XXTEA Text ({p.Name})",
                    $"pattern={scope}, base64={p.ExpectBase64}"));
            }

            string statusText;
            if (effectiveProfiles.HasAnyKeys)
            {
                var parts = new List<string>(4)
                {
                    $"{effectiveProfiles.CriwareHcaKeys.Count} CRIWARE HCA",
                    $"{effectiveProfiles.FmodFsbKeys.Count} FMOD FSB5"
                };
                if (effectiveProfiles.SeededFnvXorProfiles.Count > 0)
                {
                    parts.Add($"{effectiveProfiles.SeededFnvXorProfiles.Count} Wwise PCK");
                }
                if (effectiveProfiles.XxteaTextProfiles.Count > 0)
                {
                    parts.Add($"{effectiveProfiles.XxteaTextProfiles.Count} XXTEA Text");
                }
                statusText = $"Active key profiles: {string.Join(", ", parts)}.";
            }
            else
            {
                statusText = "No key profiles active.";
            }

            return new ExternalKeyProfileDisplayState(entries, statusText);
        }

        public static (ExternalMiddlewareKeyProfileSet MergedProfiles, int AddedProfiles) MergeLoadedDecryptionProfileFiles(
            ExternalMiddlewareKeyProfileSet currentProfiles)
        {
            var filePaths = DecryptionHelper.GetLoadedProfileFilePaths();
            if (filePaths.Count == 0)
            {
                return (currentProfiles, 0);
            }

            ExternalMiddlewareKeyProfileSet merged = currentProfiles;
            int addedProfiles = 0;

            for (int i = 0; i < filePaths.Count; i++)
            {
                string path = filePaths[i];
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    continue;
                }

                if (ExternalMiddlewareKeyProfileSet.TryLoadFromFile(path, out var parsed, out _)
                    && parsed != null
                    && parsed.HasAnyKeys)
                {
                    merged = merged.Merge(parsed);
                    addedProfiles += parsed.TotalProfileCount;
                }
            }

            return (merged, addedProfiles);
        }

        public static bool HasMatchingKeyForResource(
            ExternalResourceDescriptor resource,
            ExternalStreamDescriptor stream,
            ExternalMiddlewareKeySnapshot keys)
        {
            var effective = keys.EffectiveProfiles;
            string? matchPath = resource.FilePath ?? resource.RelativePath ?? resource.DisplayName;

            if (string.Equals(resource.ModuleId, CriwareAudioModule.DefaultModuleId, StringComparison.OrdinalIgnoreCase))
            {
                bool isHca = stream.Codec.Equals("HCA", StringComparison.OrdinalIgnoreCase)
                    || stream.Codec.Equals("HCA-MX", StringComparison.OrdinalIgnoreCase);
                return isHca && (keys.UserDecryptionKey.HasValue || effective.ResolveCriwareHcaKeys(matchPath).Count > 0);
            }

            if (string.Equals(resource.ModuleId, FmodAudioModule.DefaultModuleId, StringComparison.OrdinalIgnoreCase))
            {
                return !string.IsNullOrEmpty(keys.FmodDecryptionKey) || effective.ResolveFmodFsbKeys(matchPath).Count > 0;
            }

            if (string.Equals(resource.ModuleId, WwiseAudioModule.DefaultModuleId, StringComparison.OrdinalIgnoreCase))
            {
                return effective.ResolveSeededFnvXorProfiles(matchPath).Count > 0;
            }

            if (IsCriUsmResource(resource))
            {
                return keys.UserDecryptionKey.HasValue;
            }

            return keys.UserDecryptionKey.HasValue;
        }

        public ExternalResourceInspectionData InspectSelectedResource(
            ExternalResourceItemViewModel resourceItem,
            ExternalMiddlewareKeySnapshot keys)
        {
            var descriptor = resourceItem.Descriptor;
            var module = _registry.GetModule(descriptor.ModuleId);
            bool hasUserKey = keys.UserDecryptionKey.HasValue;
            bool moduleCanPreviewAudio = module != null && (module.Previewer != null || module.AudioDecoder != null);
            bool directVideo = IsDirectStandardVideoResource(descriptor)
                && !descriptor.IsEncrypted
                && descriptor.ProtectionStatus == ExternalProtectionStatus.None;
            bool isUsm = IsCriUsmResource(descriptor)
                && ((!descriptor.IsEncrypted && descriptor.ProtectionStatus == ExternalProtectionStatus.None) || hasUserKey);

            var streams = new List<ExternalStreamItemViewModel>(descriptor.Streams.Count);
            for (int i = 0; i < descriptor.Streams.Count; i++)
            {
                var stream = descriptor.Streams[i];
                bool streamProtected = stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None;
                bool isUsmAudio = IsCriUsmResource(descriptor) && ExternalVideoModule.SupportsUsmAudioPreview(descriptor, stream);
                bool hasKeyForStream = HasMatchingKeyForResource(descriptor, stream, keys);
                bool isFmodEncryptedOpaque = string.Equals(descriptor.ModuleId, FmodAudioModule.DefaultModuleId, StringComparison.OrdinalIgnoreCase)
                    && streamProtected
                    && hasKeyForStream;

                bool canAudio = ((!streamProtected
                        && stream.IsDecodable
                        && moduleCanPreviewAudio
                        && (module!.AudioDecoder == null || module.AudioDecoder.CanDecodeCodec(stream.Codec)))
                    || (hasKeyForStream
                        && streamProtected
                        && moduleCanPreviewAudio
                        && (isFmodEncryptedOpaque || (module!.AudioDecoder != null && module.AudioDecoder.CanDecodeCodec(stream.Codec))))
                    || (isUsmAudio && (!streamProtected || hasUserKey)));

                bool canVideo = (!streamProtected || (isUsm && hasUserKey))
                    && (directVideo || (isUsm && !IsSubtitleTrack(stream)));

                streams.Add(new ExternalStreamItemViewModel(descriptor, stream, canAudio, canVideo));
            }

            var diagnostics = new List<ExternalDiagnosticItemViewModel>(descriptor.Diagnostics.Count);
            for (int i = 0; i < descriptor.Diagnostics.Count; i++)
            {
                diagnostics.Add(new ExternalDiagnosticItemViewModel(descriptor.Diagnostics[i]));
            }

            var metadata = new List<ExternalKeyValueItemViewModel>(10 + descriptor.Metadata.Count)
            {
                new("Display Name", resourceItem.DisplayName),
                new("Module", $"{resourceItem.ModuleDisplayName} ({descriptor.ModuleId})"),
                new("Format", descriptor.FormatId),
                new("Kind", descriptor.Kind.ToString()),
                new("File Path", descriptor.FilePath)
            };
            if (!string.IsNullOrWhiteSpace(descriptor.RelativePath))
            {
                metadata.Add(new ExternalKeyValueItemViewModel("Relative Path", descriptor.RelativePath));
            }
            metadata.Add(new ExternalKeyValueItemViewModel("File Size", resourceItem.FileSizeText));
            metadata.Add(new ExternalKeyValueItemViewModel("Protection", descriptor.ProtectionStatus.ToString()));
            metadata.Add(new ExternalKeyValueItemViewModel("Confidence", descriptor.DetectionConfidence.ToString("0.00", CultureInfo.InvariantCulture)));

            foreach (var kv in descriptor.Metadata.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                metadata.Add(new ExternalKeyValueItemViewModel(kv.Key, kv.Value));
            }

            var companions = new List<string>(descriptor.CompanionPaths.Count);
            for (int i = 0; i < descriptor.CompanionPaths.Count; i++)
            {
                companions.Add(descriptor.CompanionPaths[i]);
            }

            var events = new List<ExternalEventItemViewModel>(descriptor.Events.Count);
            for (int i = 0; i < descriptor.Events.Count; i++)
            {
                events.Add(new ExternalEventItemViewModel(descriptor.Events[i]));
            }

            var associations = new List<ExternalKeyValueItemViewModel>(descriptor.Associations.Count);
            for (int i = 0; i < descriptor.Associations.Count; i++)
            {
                var assoc = descriptor.Associations[i];
                string val = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{assoc.UnityAssetType}: {assoc.UnityAssetName} ({assoc.EvidenceKind}, {assoc.Confidence:0.00})");
                associations.Add(new ExternalKeyValueItemViewModel(assoc.UnityAssetPath, val));
            }

            string licenseSummary;
            if (module != null)
            {
                var lic = module.LicenseInfo;
                licenseSummary =
                    $"{lic.ModuleName} | License: {lic.LicenseSpdx} | {(lic.Redistributable ? "Redistributable" : "Restricted")} | {(lic.UsesNativeCode ? "Native" : "Pure Managed C#")} | {(lic.RequiresExternalSdk ? "Requires External SDK" : "No External SDK")}{Environment.NewLine}{lic.Notes}";
            }
            else
            {
                licenseSummary = $"Module '{descriptor.ModuleId}' is not currently registered.";
            }

            return new ExternalResourceInspectionData
            {
                Streams = streams,
                Diagnostics = diagnostics,
                Metadata = metadata,
                Companions = companions,
                Events = events,
                Associations = associations,
                LicenseSummary = licenseSummary
            };
        }

        public static IReadOnlyList<ExternalKeyValueItemViewModel> BuildSelectedStreamMetadata(
            ExternalStreamItemViewModel? streamItem)
        {
            if (streamItem == null)
            {
                return Array.Empty<ExternalKeyValueItemViewModel>();
            }

            var s = streamItem.Descriptor;
            var list = new List<ExternalKeyValueItemViewModel>(12 + s.Metadata.Count)
            {
                new("Stream ID", s.Id),
                new("Name", streamItem.Name),
                new("Codec", streamItem.Codec)
            };
            if (s.Channels > 0) list.Add(new ExternalKeyValueItemViewModel("Channels", streamItem.ChannelsText));
            if (s.SampleRate > 0) list.Add(new ExternalKeyValueItemViewModel("Sample Rate", streamItem.SampleRateText));
            if (s.BitsPerSample > 0) list.Add(new ExternalKeyValueItemViewModel("Bit Depth", $"{s.BitsPerSample}-bit"));
            if (s.DurationSeconds > 0d) list.Add(new ExternalKeyValueItemViewModel("Duration", streamItem.DurationText));
            if (s.SampleCount > 0) list.Add(new ExternalKeyValueItemViewModel("Sample Count", s.SampleCount.ToString(CultureInfo.InvariantCulture)));
            if (s.IsLooping) list.Add(new ExternalKeyValueItemViewModel("Loop Points", streamItem.LoopText));
            list.Add(new ExternalKeyValueItemViewModel("Protection", s.ProtectionStatus.ToString()));
            list.Add(new ExternalKeyValueItemViewModel("Decodable", s.IsDecodable ? "Yes" : "No"));
            if (!string.IsNullOrWhiteSpace(s.UnsupportedReason))
            {
                list.Add(new ExternalKeyValueItemViewModel("Note", s.UnsupportedReason));
            }

            foreach (var kv in s.Metadata.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(new ExternalKeyValueItemViewModel(kv.Key, kv.Value));
            }

            return list;
        }

        public static ExternalPreviewAvailability EvaluatePreviewAvailability(
            ExternalResourceItemViewModel? resourceItem,
            ExternalStreamItemViewModel? streamItem)
        {
            if (resourceItem == null)
            {
                return new ExternalPreviewAvailability(
                    CanPlaySelectedStream: false,
                    AudioDurationSeconds: 0d,
                    AudioPreviewSummary: "Select a decodable audio stream to preview.",
                    CanPreviewVideo: false,
                    VideoDurationSeconds: 0d,
                    VideoPreviewSummary: "Select an external video resource (.mp4, .webm, .mkv, .mov, .ogv, or .usm) to preview.");
            }

            bool canPlayAudio;
            double audioDuration;
            string audioSummary;

            if (streamItem != null)
            {
                canPlayAudio = streamItem.CanAudioPreview;
                audioDuration = streamItem.DurationSeconds > 0d ? streamItem.DurationSeconds : 0d;

                if ((streamItem.IsEncrypted || streamItem.ProtectionStatus != ExternalProtectionStatus.None) && !streamItem.CanAudioPreview)
                {
                    audioSummary = $"Protected stream ({streamItem.ProtectionStatus}): audio preview unavailable.";
                }
                else if (streamItem.CanAudioPreview)
                {
                    audioSummary = $"Ready: {streamItem.Name} ({streamItem.Codec}, {streamItem.SampleRateText}, {streamItem.ChannelsText}, {streamItem.DurationText})";
                }
                else if (!string.IsNullOrWhiteSpace(streamItem.UnsupportedReason))
                {
                    audioSummary = streamItem.UnsupportedReason;
                }
                else
                {
                    audioSummary = $"Audio preview not supported for codec '{streamItem.Codec}'.";
                }
            }
            else
            {
                canPlayAudio = false;
                audioDuration = 0d;
                audioSummary = "No streams in selected resource.";
            }

            var resource = resourceItem.Descriptor;
            bool isVideoContainer = IsDirectStandardVideoResource(resource) || IsCriUsmResource(resource);
            if (!isVideoContainer)
            {
                return new ExternalPreviewAvailability(
                    canPlayAudio,
                    audioDuration,
                    audioSummary,
                    CanPreviewVideo: false,
                    VideoDurationSeconds: 0d,
                    VideoPreviewSummary: "Video preview is available for external video containers (.mp4, .m4v, .mov, .webm, .mkv, .ogv, .usm).");
            }

            bool resourceProtected = resource.IsEncrypted || resource.ProtectionStatus != ExternalProtectionStatus.None;
            if (resourceProtected)
            {
                return new ExternalPreviewAvailability(
                    canPlayAudio,
                    audioDuration,
                    audioSummary,
                    CanPreviewVideo: false,
                    VideoDurationSeconds: 0d,
                    VideoPreviewSummary: $"Protected video container ({resource.ProtectionStatus}): video preview unavailable.");
            }

            if (streamItem != null && streamItem.CanVideoPreview)
            {
                double videoDur = ResolveVideoDurationSeconds(resource, streamItem.Descriptor);
                string videoSummary = IsCriUsmResource(resource)
                    ? $"Ready to demux USM track '{streamItem.StreamId}' ({streamItem.Codec}, {streamItem.DetailsText}). Press Play or Prepare."
                    : $"Ready: {resourceItem.DisplayName} ({resource.FormatId}, {streamItem.Codec}, {streamItem.DetailsText}). Press Play.";
                return new ExternalPreviewAvailability(canPlayAudio, audioDuration, audioSummary, true, videoDur, videoSummary);
            }

            if (IsDirectStandardVideoResource(resource))
            {
                double videoDur = ResolveVideoDurationSeconds(resource, streamItem?.Descriptor);
                return new ExternalPreviewAvailability(
                    canPlayAudio,
                    audioDuration,
                    audioSummary,
                    CanPreviewVideo: true,
                    VideoDurationSeconds: videoDur,
                    VideoPreviewSummary: $"Ready: {resourceItem.DisplayName} ({resource.FormatId}). Press Play.");
            }

            if (IsCriUsmResource(resource))
            {
                bool hasDemuxableTrack = resource.Streams.Any(IsDemuxableUsmMediaTrack);
                double videoDur = ResolveVideoDurationSeconds(resource, streamItem?.Descriptor);
                string videoSummary = hasDemuxableTrack
                    ? "Select a video/audio USM track (or press Play to demux primary video track)."
                    : "No demuxable video/audio track found in this USM container.";
                return new ExternalPreviewAvailability(canPlayAudio, audioDuration, audioSummary, hasDemuxableTrack, videoDur, videoSummary);
            }

            return new ExternalPreviewAvailability(
                canPlayAudio,
                audioDuration,
                audioSummary,
                CanPreviewVideo: false,
                VideoDurationSeconds: 0d,
                VideoPreviewSummary: "Video preview is available for external video containers (.mp4, .m4v, .mov, .webm, .mkv, .ogv, .usm).");
        }

        public async Task<ExternalAudioPreviewPreparationOutcome> PrepareAudioPreviewAsync(
            ExternalResourceDescriptor resource,
            ExternalStreamDescriptor stream,
            ExternalMiddlewareKeySnapshot keys,
            Action<string>? reportSummary = null,
            CancellationToken cancellationToken = default)
        {
            bool hasMatchingKey = HasMatchingKeyForResource(resource, stream, keys);
            if ((stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None) && !hasMatchingKey)
            {
                string msg = $"Stream '{stream.Name}' is protected ({stream.ProtectionStatus}) and cannot be previewed.";
                var diag = new ExternalDiagnostic("EXT_PREVIEW_PROTECTED", ExternalDiagnosticSeverity.Warning, msg, stream.Id);
                return new ExternalAudioPreviewPreparationOutcome(
                    new ExternalAudioPreviewPreparationResult
                    {
                        Success = false,
                        StreamId = stream.Id,
                        OriginalDurationSeconds = stream.DurationSeconds,
                        SummaryText = msg,
                        ErrorMessage = msg,
                        Diagnostics = new[] { diag }
                    },
                    StatusText: msg,
                    UpdateDuration: false);
            }

            reportSummary?.Invoke($"Preparing audio preview for '{stream.Name}' ({stream.Codec})...");

            var previewOptions = new ExternalPreviewOptions
            {
                DecryptionKey = keys.UserDecryptionKey,
                DecryptionSubkey = keys.UserDecryptionSubkey,
                FsbDecryptionKey = keys.FmodDecryptionKey,
                KeyProfiles = keys.EffectiveProfiles.HasAnyKeys ? keys.EffectiveProfiles : null
            };

            ExternalPreviewResult previewResult = await Task.Run(
                () => IsCriUsmResource(resource) && ExternalVideoModule.SupportsUsmAudioPreview(resource, stream)
                    ? CriUsmParser.CreateAudioPreview(resource.FilePath, stream.Id, previewOptions, cancellationToken)
                    : _registry.CreatePreview(resource, stream, previewOptions, cancellationToken),
                cancellationToken);

            if (!previewResult.Success || previewResult.WavBytes == null || previewResult.WavBytes.Length == 0)
            {
                string reason = !string.IsNullOrWhiteSpace(previewResult.ErrorMessage)
                    ? previewResult.ErrorMessage
                    : (!string.IsNullOrWhiteSpace(stream.UnsupportedReason)
                        ? stream.UnsupportedReason
                        : $"Audio preview is not available for stream '{stream.Name}' ({stream.Codec}).");
                return new ExternalAudioPreviewPreparationOutcome(
                    new ExternalAudioPreviewPreparationResult
                    {
                        Success = false,
                        StreamId = stream.Id,
                        OriginalDurationSeconds = previewResult.OriginalDurationSeconds > 0
                            ? previewResult.OriginalDurationSeconds
                            : stream.DurationSeconds,
                        SummaryText = reason,
                        ErrorMessage = reason,
                        Diagnostics = previewResult.Diagnostics
                    },
                    StatusText: reason,
                    UpdateDuration: false);
            }

            string ext = DetectAudioPayloadExtension(previewResult.WavBytes);
            double duration = previewResult.PreviewDurationSeconds > 0d
                ? previewResult.PreviewDurationSeconds
                : (stream.DurationSeconds > 0d ? stream.DurationSeconds : 0d);
            int sampleRate = previewResult.SampleRate > 0 ? previewResult.SampleRate : stream.SampleRate;
            int channels = previewResult.Channels > 0 ? previewResult.Channels : stream.Channels;
            int bits = previewResult.BitsPerSample > 0 ? previewResult.BitsPerSample : stream.BitsPerSample;

            string truncatedTag = previewResult.IsTruncated ? " [Bounded Preview]" : string.Empty;
            string summary = string.Create(
                CultureInfo.InvariantCulture,
                $"{stream.Name} | {stream.Codec} -> {ext.TrimStart('.').ToUpperInvariant()} | {sampleRate} Hz, {channels} ch | {FormatDuration(duration)}{truncatedTag}");

            return new ExternalAudioPreviewPreparationOutcome(
                new ExternalAudioPreviewPreparationResult
                {
                    Success = true,
                    StreamId = stream.Id,
                    WavBytes = previewResult.WavBytes,
                    SuggestedExtension = ext,
                    SampleRate = sampleRate,
                    Channels = channels,
                    BitsPerSample = bits,
                    PreviewDurationSeconds = duration,
                    OriginalDurationSeconds = previewResult.OriginalDurationSeconds > 0d ? previewResult.OriginalDurationSeconds : duration,
                    IsTruncated = previewResult.IsTruncated,
                    SummaryText = summary,
                    Diagnostics = previewResult.Diagnostics
                },
                StatusText: $"Audio preview ready: {stream.Name}",
                UpdateDuration: true);
        }

        public async Task<ExternalVideoPreviewPreparationOutcome> PrepareVideoPreviewAsync(
            ExternalResourceItemViewModel resourceItem,
            ExternalStreamItemViewModel? streamItem,
            string tempDir,
            ulong? userKey,
            Action<string>? reportSummary = null,
            CancellationToken cancellationToken = default)
        {
            var resource = resourceItem.Descriptor;
            var stream = streamItem?.Descriptor;

            bool isStandardVideo = IsDirectStandardVideoResource(resource);
            bool isCriUsm = IsCriUsmResource(resource);
            if (!isStandardVideo && !isCriUsm)
            {
                string unsupportedMsg = $"Resource '{resourceItem.DisplayName}' ({resource.FormatId}) is not a previewable video container.";
                var unsupportedDiag = new ExternalDiagnostic("EXT_VIDEO_PREVIEW_UNSUPPORTED", ExternalDiagnosticSeverity.Info, unsupportedMsg, resource.FilePath);
                return new ExternalVideoPreviewPreparationOutcome(
                    new ExternalVideoPreviewPreparationResult
                    {
                        Success = false,
                        SummaryText = unsupportedMsg,
                        ErrorMessage = unsupportedMsg,
                        Diagnostics = new[] { unsupportedDiag }
                    },
                    DurationSeconds: 0d,
                    StatusText: null,
                    ClearActivePath: true);
            }

            bool isProtected = resource.IsEncrypted
                || resource.ProtectionStatus != ExternalProtectionStatus.None
                || (stream != null && (stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None));
            if (isProtected && !(isCriUsm && userKey.HasValue))
            {
                var protection = stream != null && stream.ProtectionStatus != ExternalProtectionStatus.None
                    ? stream.ProtectionStatus
                    : (resource.ProtectionStatus != ExternalProtectionStatus.None
                        ? resource.ProtectionStatus
                        : ExternalProtectionStatus.Encrypted);
                string msg = $"Video resource '{resourceItem.DisplayName}' is protected ({protection}) and cannot be previewed.";
                var diag = new ExternalDiagnostic("EXT_VIDEO_PREVIEW_PROTECTED", ExternalDiagnosticSeverity.Warning, msg, stream?.Id ?? resource.FilePath);
                return new ExternalVideoPreviewPreparationOutcome(
                    new ExternalVideoPreviewPreparationResult
                    {
                        Success = false,
                        TrackId = stream?.Id,
                        SummaryText = msg,
                        ErrorMessage = msg,
                        Diagnostics = new[] { diag }
                    },
                    DurationSeconds: 0d,
                    StatusText: msg,
                    ClearActivePath: true);
            }

            if (string.IsNullOrWhiteSpace(resource.FilePath) || !File.Exists(resource.FilePath))
            {
                string msg = $"Video file does not exist on disk: '{resource.FilePath}'.";
                var diag = new ExternalDiagnostic("EXT_VIDEO_SOURCE_MISSING", ExternalDiagnosticSeverity.Error, msg, resource.FilePath);
                return new ExternalVideoPreviewPreparationOutcome(
                    new ExternalVideoPreviewPreparationResult
                    {
                        Success = false,
                        SummaryText = msg,
                        ErrorMessage = msg,
                        Diagnostics = new[] { diag }
                    },
                    DurationSeconds: 0d,
                    StatusText: msg,
                    ClearActivePath: true);
            }

            if (isStandardVideo)
            {
                double duration = ResolveVideoDurationSeconds(resource, stream);
                string details = streamItem != null && streamItem.DetailsText != "-"
                    ? $" | {streamItem.DetailsText}"
                    : string.Empty;
                string summary = $"{resourceItem.DisplayName} ({resource.FormatId}){details} | Direct container playback";

                return new ExternalVideoPreviewPreparationOutcome(
                    new ExternalVideoPreviewPreparationResult
                    {
                        Success = true,
                        PreviewFilePath = resource.FilePath,
                        IsTemporaryFile = false,
                        TrackId = stream?.Id,
                        SummaryText = summary
                    },
                    DurationSeconds: duration,
                    StatusText: $"Video preview ready: {resourceItem.DisplayName}",
                    ClearActivePath: false);
            }

            if (string.IsNullOrWhiteSpace(tempDir))
            {
                const string msg = "Temporary preview directory cannot be empty for CRIWARE USM demux.";
                return new ExternalVideoPreviewPreparationOutcome(
                    new ExternalVideoPreviewPreparationResult
                    {
                        Success = false,
                        SummaryText = msg,
                        ErrorMessage = msg
                    },
                    DurationSeconds: 0d,
                    StatusText: null,
                    ClearActivePath: false);
            }

            ExternalStreamDescriptor? targetTrack = ResolveUsmPreviewTrack(resource, stream, allowEncrypted: userKey.HasValue, out string? trackError);
            if (targetTrack == null)
            {
                string reason = trackError ?? "CRIWARE USM container has no demuxable video or audio elementary track.";
                var diag = new ExternalDiagnostic("EXT_VIDEO_PREVIEW_UNSUPPORTED_TRACK", ExternalDiagnosticSeverity.Warning, reason, stream?.Id ?? resource.FilePath);
                return new ExternalVideoPreviewPreparationOutcome(
                    new ExternalVideoPreviewPreparationResult
                    {
                        Success = false,
                        TrackId = stream?.Id,
                        SummaryText = reason,
                        ErrorMessage = reason,
                        Diagnostics = new[] { diag }
                    },
                    DurationSeconds: 0d,
                    StatusText: reason,
                    ClearActivePath: true);
            }

            reportSummary?.Invoke($"Demuxing USM track '{targetTrack.Id}' ({targetTrack.Codec})...");

            var videoModule = ResolveExternalVideoModule();
            string workSubDir = Path.Combine(Path.GetFullPath(tempDir), "usm_preview_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(workSubDir);

            VideoStreamExtractionResult extractResult;
            try
            {
                extractResult = await Task.Run(
                    () => videoModule.StreamExtractor.ExtractStreams(
                        resource.FilePath,
                        workSubDir,
                        new VideoStreamExtractionOptions
                        {
                            TrackIds = new[] { targetTrack.Id },
                            WriteMetadataSidecar = false,
                            OverwriteExisting = true,
                            DecryptionKey = userKey
                        },
                        cancellationToken),
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                TryDeleteDirectoryQuietly(workSubDir);
                throw;
            }
            catch (Exception ex)
            {
                TryDeleteDirectoryQuietly(workSubDir);
                string msg = $"Failed to demux USM track '{targetTrack.Id}': {ex.Message}";
                var diag = new ExternalDiagnostic("EXT_VIDEO_PREVIEW_DEMUX_ERROR", ExternalDiagnosticSeverity.Error, msg, targetTrack.Id);
                return new ExternalVideoPreviewPreparationOutcome(
                    new ExternalVideoPreviewPreparationResult
                    {
                        Success = false,
                        TrackId = targetTrack.Id,
                        SummaryText = msg,
                        ErrorMessage = msg,
                        Diagnostics = new[] { diag }
                    },
                    DurationSeconds: 0d,
                    StatusText: msg,
                    ClearActivePath: true);
            }

            var extracted = extractResult.Tracks.FirstOrDefault(t =>
                t.Extracted && !string.IsNullOrWhiteSpace(t.OutputPath) && File.Exists(t.OutputPath));

            if (!extractResult.Success || extracted == null || string.IsNullOrWhiteSpace(extracted.OutputPath))
            {
                TryDeleteDirectoryQuietly(workSubDir);
                string? skippedReason = extractResult.Tracks.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.SkippedReason))?.SkippedReason;
                string reason = !string.IsNullOrWhiteSpace(extractResult.ErrorMessage)
                    ? extractResult.ErrorMessage
                    : (!string.IsNullOrWhiteSpace(skippedReason)
                        ? skippedReason
                        : $"USM track '{targetTrack.Id}' could not be demuxed for preview.");

                var diags = extractResult.Diagnostics.Count > 0
                    ? extractResult.Diagnostics
                    : new[] { new ExternalDiagnostic("EXT_VIDEO_PREVIEW_DEMUX_EMPTY", ExternalDiagnosticSeverity.Warning, reason, targetTrack.Id) };

                return new ExternalVideoPreviewPreparationOutcome(
                    new ExternalVideoPreviewPreparationResult
                    {
                        Success = false,
                        TrackId = targetTrack.Id,
                        SummaryText = reason,
                        ErrorMessage = reason,
                        Diagnostics = diags
                    },
                    DurationSeconds: 0d,
                    StatusText: reason,
                    ClearActivePath: true);
            }

            TrackTempPreviewFile(extracted.OutputPath, workSubDir);

            double usmDuration = targetTrack.DurationSeconds > 0d
                ? targetTrack.DurationSeconds
                : ResolveVideoDurationSeconds(resource, targetTrack);
            string usmSummary = string.Create(
                CultureInfo.InvariantCulture,
                $"{resourceItem.DisplayName} | Demuxed USM track '{targetTrack.Id}' ({targetTrack.Codec}, {FormatByteSize(extracted.OutputSizeBytes)})");

            return new ExternalVideoPreviewPreparationOutcome(
                new ExternalVideoPreviewPreparationResult
                {
                    Success = true,
                    PreviewFilePath = extracted.OutputPath,
                    IsTemporaryFile = true,
                    TempDirectory = workSubDir,
                    TrackId = targetTrack.Id,
                    SummaryText = usmSummary,
                    Diagnostics = extractResult.Diagnostics
                },
                DurationSeconds: usmDuration,
                StatusText: $"USM track demuxed for preview: {targetTrack.Id}",
                ClearActivePath: false);
        }

        public void ReleaseTempPreviewPath(string? filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return;
            }

            string? dirToDelete = null;
            lock (_tempTrackingGate)
            {
                if (_tempFileToDirectory.Remove(filePath, out string? trackedDir))
                {
                    bool stillReferenced = _tempFileToDirectory.Values.Any(d =>
                        string.Equals(d, trackedDir, StringComparison.OrdinalIgnoreCase));
                    if (!stillReferenced)
                    {
                        _trackedTempDirectories.Remove(trackedDir);
                        dirToDelete = trackedDir;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(dirToDelete))
            {
                TryDeleteDirectoryQuietly(dirToDelete);
            }
        }

        public void CleanupTempVideoPreviews()
        {
            string[] dirs;
            lock (_tempTrackingGate)
            {
                dirs = _trackedTempDirectories.ToArray();
                _trackedTempDirectories.Clear();
                _tempFileToDirectory.Clear();
            }

            for (int i = 0; i < dirs.Length; i++)
            {
                TryDeleteDirectoryQuietly(dirs[i]);
            }
        }

        public string EnsureSessionTempDirectory()
        {
            string dir;
            lock (_tempTrackingGate)
            {
                if (string.IsNullOrWhiteSpace(_sessionTempDirectory))
                {
                    string tempRoot = AssetStudio.Storage.TempStorageRouter.Default.ResolveTempDirectory(
                        subFolder: "ExternalMiddleware",
                        requireFreeSpace: false);
                    _sessionTempDirectory = Path.Combine(
                        tempRoot,
                        "AssetStudio_ExtMedia_" + Guid.NewGuid().ToString("N"));
                }

                dir = _sessionTempDirectory;
            }

            Directory.CreateDirectory(dir);
            return dir;
        }

        public Task<ExternalBatchExportSummary> ExportResourcesAsync(
            IReadOnlyList<ExternalResourceItemViewModel> resources,
            string fullRoot,
            bool exportRaw,
            bool exportMetadata,
            bool decodeVideoAudioToWav,
            bool createPerResourceSubfolders,
            ExternalMiddlewareKeySnapshot keys,
            CancellationToken cancellationToken = default)
        {
            return Task.Run(() =>
            {
                var exportedPaths = new List<string>();
                var failures = new List<ExternalExportFailure>();
                var diagnostics = new List<ExternalDiagnostic>();
                var reservedSubfolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int succeededResources = 0;
                int skippedStreams = 0;

                for (int i = 0; i < resources.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var item = resources[i];
                    var descriptor = item.Descriptor;
                    string targetDir = fullRoot;

                    if (createPerResourceSubfolders)
                    {
                        string folderSegment = DefaultExternalResourceExporter.SanitizeFileNameSegment(
                            !string.IsNullOrWhiteSpace(item.DisplayName) ? item.DisplayName : $"resource_{i:D3}");
                        string candidateName = folderSegment;
                        int suffix = 1;
                        while (!reservedSubfolders.Add(candidateName))
                        {
                            candidateName = $"{folderSegment}_{suffix++}";
                        }

                        targetDir = SafePathValidator.ResolveSafeOutputPath(fullRoot, candidateName);
                    }

                    var singleOutcome = ExportSingleResourceIsolated(
                        descriptor,
                        targetDir,
                        exportRaw,
                        exportMetadata,
                        decodeVideoAudioToWav,
                        keys,
                        cancellationToken);

                    if (singleOutcome.Diagnostics.Count > 0)
                    {
                        diagnostics.AddRange(singleOutcome.Diagnostics);
                    }

                    if (singleOutcome.ExportedPaths.Count > 0)
                    {
                        exportedPaths.AddRange(singleOutcome.ExportedPaths);
                    }

                    skippedStreams += singleOutcome.SkippedStreams;

                    if (singleOutcome.Success)
                    {
                        succeededResources++;
                    }
                    else
                    {
                        failures.Add(new ExternalExportFailure(
                            item.DisplayName,
                            descriptor.FilePath,
                            singleOutcome.ErrorMessage ?? "Export failed."));
                    }
                }

                string message = failures.Count == 0
                    ? $"Exported {exportedPaths.Count} file(s) from {succeededResources}/{resources.Count} resource(s)."
                    : $"Exported {exportedPaths.Count} file(s) from {succeededResources}/{resources.Count} resource(s) with {failures.Count} failure(s).";

                return new ExternalBatchExportSummary
                {
                    Success = failures.Count == 0,
                    OutputDirectory = fullRoot,
                    ProcessedResourceCount = resources.Count,
                    SucceededResourceCount = succeededResources,
                    FailedResourceCount = failures.Count,
                    ExportedFileCount = exportedPaths.Count,
                    SkippedStreamCount = skippedStreams,
                    ExportedFilePaths = exportedPaths,
                    Failures = failures,
                    Diagnostics = diagnostics,
                    SummaryMessage = message,
                    ErrorMessage = failures.Count > 0 ? failures[0].ErrorMessage : null
                };
            }, cancellationToken);
        }

        public Task<ExternalSingleStreamExportResult> ExportSingleStreamAsync(
            ExternalResourceDescriptor resource,
            ExternalStreamDescriptor stream,
            string outputDir,
            bool decodeVideoAudioToWav,
            ExternalMiddlewareKeySnapshot keys,
            CancellationToken cancellationToken = default)
        {
            return Task.Run(
                () => ExportSingleStreamInternal(resource, stream, outputDir, decodeVideoAudioToWav, keys, cancellationToken),
                cancellationToken);
        }

        public void AttachPlaybackHost(IExternalMiddlewarePlaybackHost host, ExternalMiddlewareViewModel viewModel)
        {
            ArgumentNullException.ThrowIfNull(host);
            ArgumentNullException.ThrowIfNull(viewModel);

            _playbackHost = host;
            _attachedViewModel = viewModel;
        }

        public void HandlePreviewSelectionChanged(ExternalMiddlewareViewModel viewModel)
        {
            ResetAudioPlayback(viewModel);
            ResetVideoPlayback(viewModel, releaseTemporaryFile: true);
        }

        public void HandleAudioVolumeChanged(ExternalMiddlewareViewModel viewModel, double sliderValue)
        {
            int vol = Math.Clamp((int)Math.Round(sliderValue), 0, 100);
            viewModel.AudioVolume = vol;
            _audioPlaybackService?.SetVolume(vol);
        }

        public void BeginAudioSeekDrag()
        {
            _isAudioDragging = true;
            var service = _audioPlaybackService;
            double? sliderValue = _playbackHost?.GetAudioSliderPermille();
            if (service != null && service.DurationMs > 0 && sliderValue.HasValue)
            {
                long targetMs = Math.Clamp(
                    (long)Math.Round(service.DurationMs * (sliderValue.Value / 1000.0)),
                    0L,
                    service.DurationMs);
                _audioDragSeekGeneration = service.BeginUserSeek(targetMs);
            }
        }

        public void CompleteAudioSeekDrag(ExternalMiddlewareViewModel viewModel)
        {
            _isAudioDragging = false;
            long dragGen = _audioDragSeekGeneration;
            _audioDragSeekGeneration = 0L;

            var service = _audioPlaybackService;
            double? sliderValue = _playbackHost?.GetAudioSliderPermille();
            if (service == null || service.DurationMs <= 0 || !sliderValue.HasValue)
            {
                if (dragGen != 0L)
                {
                    service?.CancelUserSeek(dragGen);
                }

                return;
            }

            long targetMs = Math.Clamp(
                (long)Math.Round(service.DurationMs * (sliderValue.Value / 1000.0)),
                0L,
                service.DurationMs);
            viewModel.AudioPositionSeconds = targetMs / 1000.0;
            try
            {
                service.Seek(targetMs);
            }
            catch
            {
            }
        }

        public void HandleAudioSeekValueChanged(ExternalMiddlewareViewModel viewModel, double sliderValue)
        {
            var service = _audioPlaybackService;
            if (service == null || service.DurationMs <= 0)
            {
                return;
            }

            long targetMs = Math.Clamp(
                (long)Math.Round(service.DurationMs * (sliderValue / 1000.0)),
                0L,
                service.DurationMs);
            viewModel.AudioPositionSeconds = targetMs / 1000.0;

            if (_isAudioDragging)
            {
                _audioDragSeekGeneration = service.BeginUserSeek(targetMs);
            }
            else
            {
                try
                {
                    service.Seek(targetMs);
                }
                catch
                {
                }
            }
        }

        public void HandleAudioTimerTick(ExternalMiddlewareViewModel viewModel)
        {
            var service = _audioPlaybackService;
            if (service == null)
            {
                return;
            }

            var snapshot = service.Poll();
            if (!snapshot.HasBackend)
            {
                return;
            }

            if (snapshot.IsEnded)
            {
                StopAudioPlayback(viewModel);
                return;
            }

            if (!_isAudioDragging)
            {
                double posSec = snapshot.PositionMs / 1000.0;
                double? durSec = snapshot.DurationMs > 0 ? snapshot.DurationMs / 1000.0 : null;
                viewModel.UpdateAudioPlaybackState(snapshot.IsPlaying, !snapshot.IsPlaying && viewModel.IsAudioPaused, posSec, durSec);

                if (snapshot.DurationMs > 0)
                {
                    _playbackHost?.SetAudioSliderPermille(Math.Clamp((double)snapshot.PositionMs / snapshot.DurationMs * 1000.0, 0.0, 1000.0));
                }
            }
        }

        public async Task ToggleAudioPlayPauseAsync(ExternalMiddlewareViewModel viewModel)
        {
            var service = _audioPlaybackService;
            string? currentKey = BuildCurrentAudioStreamKey(viewModel);

            if (service != null
                && service.HasActiveBackend
                && !string.IsNullOrEmpty(currentKey)
                && string.Equals(_loadedAudioStreamKey, currentKey, StringComparison.Ordinal)
                && (viewModel.IsAudioPlaying || viewModel.IsAudioPaused))
            {
                if (service.IsPlaying)
                {
                    service.Pause();
                    _playbackHost?.StopAudioTimer();
                    viewModel.UpdateAudioPlaybackState(isPlaying: false, isPaused: true, viewModel.AudioPositionSeconds);
                }
                else
                {
                    service.SetVolume(viewModel.AudioVolume);
                    service.Resume();
                    _playbackHost?.StartAudioTimer();
                    viewModel.UpdateAudioPlaybackState(isPlaying: true, isPaused: false, viewModel.AudioPositionSeconds);
                }

                return;
            }

            await StartAudioPreviewPlaybackAsync(viewModel);
        }

        public void StopAudioPlayback(ExternalMiddlewareViewModel viewModel)
        {
            _isAudioDragging = false;
            _audioDragSeekGeneration = 0L;
            _playbackHost?.StopAudioTimer();
            try
            {
                _audioPlaybackService?.Stop();
            }
            catch
            {
            }

            _playbackHost?.SetAudioSliderPermille(0);
            viewModel.ResetAudioPlaybackState();
        }

        public void ResetAudioPlayback(ExternalMiddlewareViewModel viewModel)
        {
            Interlocked.Increment(ref _audioGeneration);
            CancelCts(ref _audioLoadCts);
            _loadedAudioStreamKey = null;
            _isAudioDragging = false;
            _audioDragSeekGeneration = 0L;
            _playbackHost?.StopAudioTimer();
            try
            {
                _audioPlaybackService?.Reset();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Logger.Debug($"External middleware audio service reset failed: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }

            if (_pcmWavePreviewPlayer is IStreamingPcmAudioPlayer streamingPlayer)
            {
                var gateAcquired = false;
                try
                {
                    gateAcquired = _pcmLoadGate.Wait(0);
                    if (gateAcquired && _audioPlaybackService is not { HasActiveBackend: true })
                    {
                        streamingPlayer.ReleaseMedia();
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Logger.Debug($"External middleware PCM player media release failed: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                }
                finally
                {
                    if (gateAcquired)
                    {
                        try
                        {
                            _pcmLoadGate.Release();
                        }
                        catch (ObjectDisposedException)
                        {
                            // Gate may already be disposed during teardown.
                        }
                    }
                }
            }

            _playbackHost?.SetAudioSliderPermille(0);
            viewModel.ResetAudioPlaybackState();
        }

        public void HandleVideoVolumeChanged(ExternalMiddlewareViewModel viewModel, double sliderValue)
        {
            int vol = Math.Clamp((int)Math.Round(sliderValue), 0, 100);
            viewModel.VideoVolume = vol;
            var host = _playbackHost;
            if (host != null && host.HasVideoPlayer)
            {
                host.VideoPlayerVolume = vol;
            }
        }

        public void BeginVideoSeekDrag()
        {
            _isVideoDragging = true;
        }

        public void CompleteVideoSeekDrag()
        {
            _isVideoDragging = false;
            var host = _playbackHost;
            if (host == null || !host.HasVideoPlayer || !host.VideoPlayerHasMediaLoaded)
            {
                return;
            }

            double? sliderValue = host.GetVideoSliderPermille();
            if (!sliderValue.HasValue)
            {
                return;
            }

            float pct = (float)Math.Clamp(sliderValue.Value / 1000.0, 0.0, 1.0);
            host.SeekVideo(pct);
        }

        public void HandleVideoSeekValueChanged(ExternalMiddlewareViewModel viewModel, double sliderValue)
        {
            var host = _playbackHost;
            if (host == null || !host.HasVideoPlayer || !host.VideoPlayerHasMediaLoaded)
            {
                return;
            }

            long playerDurationMs = host.VideoPlayerDurationMs;
            double durationSec = playerDurationMs > 0
                ? playerDurationMs / 1000.0
                : viewModel.VideoDurationSeconds;
            if (durationSec > 0d)
            {
                viewModel.VideoPositionSeconds = Math.Clamp(durationSec * (sliderValue / 1000.0), 0d, durationSec);
            }

            if (!_isVideoDragging)
            {
                float pct = (float)Math.Clamp(sliderValue / 1000.0, 0.0, 1.0);
                host.SeekVideo(pct);
            }
        }

        public void HandleVideoTimerTick(ExternalMiddlewareViewModel viewModel)
        {
            var host = _playbackHost;
            if (host == null || !host.HasVideoPlayer || !host.VideoPlayerHasMediaLoaded)
            {
                return;
            }

            long durationMs = host.VideoPlayerDurationMs;
            long posMs = host.VideoPlayerPositionMs;
            double durationSec = durationMs > 0 ? durationMs / 1000.0 : viewModel.VideoDurationSeconds;
            double posSec = Math.Max(0d, posMs / 1000.0);

            if (!_isVideoDragging)
            {
                bool isPlaying = host.VideoPlayerIsPlaying;
                viewModel.UpdateVideoPlaybackState(
                    isPlaying,
                    !isPlaying && viewModel.IsVideoPaused,
                    posSec,
                    durationSec > 0d ? durationSec : null);

                if (durationSec > 0d)
                {
                    host.SetVideoSliderPermille(Math.Clamp(posSec / durationSec * 1000.0, 0.0, 1000.0));
                }
            }
        }

        public void HandleVideoMediaEnded(ExternalMiddlewareViewModel viewModel)
        {
            StopVideoPlayback(viewModel);
        }

        public async Task ToggleVideoPlayPauseAsync(ExternalMiddlewareViewModel viewModel)
        {
            var host = _playbackHost;
            if (host == null || !host.HasVideoPlayer)
            {
                return;
            }

            if (host.VideoPlayerIsPlaying)
            {
                host.PauseVideo();
                host.StopVideoTimer();
                viewModel.UpdateVideoPlaybackState(isPlaying: false, isPaused: true, viewModel.VideoPositionSeconds);
                return;
            }

            bool hasLoaded = host.VideoPlayerHasMediaLoaded
                && !string.IsNullOrWhiteSpace(viewModel.ActiveVideoPreviewPath)
                && string.Equals(host.VideoPlayerCurrentMediaPath, viewModel.ActiveVideoPreviewPath, StringComparison.OrdinalIgnoreCase);

            if (!hasLoaded)
            {
                await EnsureVideoPreviewPreparedAndOpenedAsync(viewModel, autoPlay: true);
                return;
            }

            host.VideoPlayerVolume = viewModel.VideoVolume;
            host.PlayVideo();
            host.StartVideoTimer();
            viewModel.UpdateVideoPlaybackState(isPlaying: true, isPaused: false, viewModel.VideoPositionSeconds);
        }

        public async Task<bool> EnsureVideoPreviewPreparedAndOpenedAsync(
            ExternalMiddlewareViewModel viewModel,
            bool autoPlay)
        {
            var host = _playbackHost;
            if (host == null || !host.HasVideoPlayer || !viewModel.CanPreviewVideo)
            {
                return false;
            }

            long gen = Interlocked.Increment(ref _videoGeneration);
            var loadCts = ReplaceCts(ref _videoLoadCts, out var token);

            try
            {
                viewModel.IsVideoLoading = true;
                string? previousTempPath = viewModel.ActiveVideoPreviewIsTemporary ? viewModel.ActiveVideoPreviewPath : null;
                if (!string.IsNullOrWhiteSpace(previousTempPath))
                {
                    host.ResetVideoMedia(() => viewModel.ReleaseTempPreviewPath(previousTempPath));
                }

                var prepared = await viewModel.PrepareVideoPreviewAsync(EnsureSessionTempDirectory(), token);
                if (host.IsClosed || token.IsCancellationRequested || gen != Volatile.Read(ref _videoGeneration))
                {
                    if (prepared.IsTemporaryFile)
                    {
                        viewModel.ReleaseTempPreviewPath(prepared.PreviewFilePath);
                    }

                    return false;
                }

                if (!prepared.Success || string.IsNullOrWhiteSpace(prepared.PreviewFilePath))
                {
                    return false;
                }

                bool opened;
                try
                {
                    opened = await host.OpenVideoAsync(prepared.PreviewFilePath, token);
                }
                catch
                {
                    if (prepared.IsTemporaryFile)
                    {
                        host.ResetVideoMedia(() => viewModel.ReleaseTempPreviewPath(prepared.PreviewFilePath));
                    }
                    throw;
                }
                if (host.IsClosed || token.IsCancellationRequested || gen != Volatile.Read(ref _videoGeneration))
                {
                    host.ResetVideoMedia(() =>
                    {
                        if (prepared.IsTemporaryFile)
                        {
                            viewModel.ReleaseTempPreviewPath(prepared.PreviewFilePath);
                        }
                    });
                    return false;
                }

                if (!opened || !host.VideoPlayerHasMediaLoaded)
                {
                    host.ResetVideoMedia(() =>
                    {
                        if (prepared.IsTemporaryFile)
                        {
                            viewModel.ReleaseTempPreviewPath(prepared.PreviewFilePath);
                        }
                    });
                    viewModel.StatusText = prepared.IsTemporaryFile
                        ? $"Demuxed USM track '{prepared.TrackId}' to temp file, but FFmpeg could not decode this raw elementary stream directly."
                        : $"FFmpeg could not open '{Path.GetFileName(prepared.PreviewFilePath)}' for video playback.";
                    return false;
                }

                host.VideoPlayerVolume = viewModel.VideoVolume;
                long durationMs = host.VideoPlayerDurationMs;
                double durationSec = durationMs > 0 ? durationMs / 1000.0 : viewModel.VideoDurationSeconds;
                if (durationMs <= 0 && durationSec > 0d)
                {
                    host.SetVideoFallbackDuration((long)Math.Round(durationSec * 1000.0));
                }

                host.SetVideoSliderPermille(0);
                if (autoPlay)
                {
                    host.PlayVideo();
                    host.StartVideoTimer();
                    viewModel.UpdateVideoPlaybackState(isPlaying: true, isPaused: false, 0d, durationSec > 0d ? durationSec : null);
                }
                else
                {
                    viewModel.UpdateVideoPlaybackState(isPlaying: false, isPaused: false, 0d, durationSec > 0d ? durationSec : null);
                }

                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            finally
            {
                ReleaseCtsIfCurrent(ref _videoLoadCts, loadCts);
                if (!host.IsClosed && gen == Volatile.Read(ref _videoGeneration))
                {
                    viewModel.IsVideoLoading = false;
                }
            }
        }

        public void StopVideoPlayback(ExternalMiddlewareViewModel viewModel)
        {
            _isVideoDragging = false;
            _playbackHost?.StopVideoTimer();
            try
            {
                _playbackHost?.StopVideo();
            }
            catch
            {
            }

            _playbackHost?.SetVideoSliderPermille(0);
            viewModel.ResetVideoPlaybackState(clearActivePath: false);
        }

        public void ResetVideoPlayback(ExternalMiddlewareViewModel viewModel, bool releaseTemporaryFile)
        {
            Interlocked.Increment(ref _videoGeneration);
            CancelCts(ref _videoLoadCts);
            _isVideoDragging = false;
            _playbackHost?.StopVideoTimer();

            string? tempPath = releaseTemporaryFile && viewModel.ActiveVideoPreviewIsTemporary
                ? viewModel.ActiveVideoPreviewPath
                : null;

            _playbackHost?.SetVideoSliderPermille(0);
            viewModel.ResetVideoPlaybackState(clearActivePath: releaseTemporaryFile);

            var host = _playbackHost;
            if (host != null && host.HasVideoPlayer)
            {
                try
                {
                    host.ResetVideoMedia(() =>
                    {
                        if (!string.IsNullOrWhiteSpace(tempPath))
                        {
                            viewModel.ReleaseTempPreviewPath(tempPath);
                        }
                    });
                }
                catch
                {
                    if (!string.IsNullOrWhiteSpace(tempPath))
                    {
                        viewModel.ReleaseTempPreviewPath(tempPath);
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(tempPath))
            {
                viewModel.ReleaseTempPreviewPath(tempPath);
            }
        }

        public void CleanupPlaybackAndTempFiles()
        {
            Interlocked.Increment(ref _audioGeneration);
            Interlocked.Increment(ref _videoGeneration);
            CancelCts(ref _audioLoadCts);
            CancelCts(ref _videoLoadCts);

            var host = _playbackHost;
            _playbackHost = null;
            _attachedViewModel = null;

            host?.StopAudioTimer();
            host?.StopVideoTimer();

            var audioService = Interlocked.Exchange(ref _audioPlaybackService, null);
            if (audioService != null)
            {
                audioService.PlaybackEnded -= OnAudioPlaybackServiceEnded;
                audioService.Dispose();
            }

            var pcmPlayer = Interlocked.Exchange(ref _pcmWavePreviewPlayer, null);
            if (pcmPlayer != null)
            {
                try
                {
                    pcmPlayer.Dispose();
                }
                catch
                {
                }
            }

            var dirsToDelete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            lock (_tempTrackingGate)
            {
                if (!string.IsNullOrWhiteSpace(_sessionTempDirectory))
                {
                    dirsToDelete.Add(_sessionTempDirectory);
                    _sessionTempDirectory = null;
                }

                foreach (var trackedDir in _trackedTempDirectories)
                {
                    if (!string.IsNullOrWhiteSpace(trackedDir))
                    {
                        dirsToDelete.Add(trackedDir);
                    }
                }

                _trackedTempDirectories.Clear();
                _tempFileToDirectory.Clear();
            }

            int tempDirsDeleted = 0;
            CancellationTokenSource? fallbackDeleteCts = null;
            void DeleteAllTempDirs()
            {
                if (Interlocked.Exchange(ref tempDirsDeleted, 1) != 0)
                {
                    return;
                }

                if (fallbackDeleteCts != null)
                {
                    try
                    {
                        fallbackDeleteCts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }

                foreach (var dir in dirsToDelete)
                {
                    TryDeleteDirectoryQuietly(dir);
                }
            }

            if (host != null && host.HasVideoPlayer && dirsToDelete.Count > 0)
            {
                fallbackDeleteCts = new CancellationTokenSource();
                var localFallbackCts = fallbackDeleteCts;
                AsyncTaskObserver.Observe(
                    Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(TimeSpan.FromSeconds(5), localFallbackCts.Token).ConfigureAwait(false);
                            DeleteAllTempDirs();
                        }
                        catch (OperationCanceledException)
                        {
                        }
                        finally
                        {
                            localFallbackCts.Dispose();
                        }
                    }),
                    "ExternalMiddlewareSessionService.TempDirFallbackCleanup");

                try
                {
                    host.ResetVideoMedia(DeleteAllTempDirs);
                }
                catch
                {
                    DeleteAllTempDirs();
                }
            }
            else if (host != null && host.HasVideoPlayer)
            {
                try
                {
                    host.ResetVideoMedia(DeleteAllTempDirs);
                }
                catch
                {
                    DeleteAllTempDirs();
                }
            }
            else
            {
                DeleteAllTempDirs();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            CleanupPlaybackAndTempFiles();
            TryDisposePcmLoadGateIfIdle();
        }

        private void TryDisposePcmLoadGateIfIdle()
        {
            bool shouldDispose = false;
            lock (_pcmGateLifecycleLock)
            {
                if (Volatile.Read(ref _disposed) != 0 && _audioOpsInFlight == 0 && !_pcmGateDisposed)
                {
                    _pcmGateDisposed = true;
                    shouldDispose = true;
                }
            }

            if (shouldDispose)
            {
                try
                {
                    _pcmLoadGate.Dispose();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        public static string BuildSummaryBadge(ExternalDiscoveryReport report, int shownCount)
        {
            int totalResources = report.Resources.Count;
            int totalStreams = report.Resources.Sum(r => r.Streams.Count);
            if (shownCount != totalResources)
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"Showing {shownCount} / {totalResources} resources ({totalStreams} streams) | {report.ScannedFileCount} scanned");
            }

            return string.Create(
                CultureInfo.InvariantCulture,
                $"{totalResources} resources ({totalStreams} streams) | {report.ScannedFileCount} scanned | {report.Diagnostics.Count} diagnostics");
        }

        public static string BuildFailureReportText(ExternalBatchExportSummary summary)
        {
            var sb = new StringBuilder();
            sb.AppendLine(summary.SummaryMessage);
            sb.AppendLine($"Output: {summary.OutputDirectory}");
            if (summary.Failures.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Failures:");
                int maxToShow = Math.Min(10, summary.Failures.Count);
                for (int i = 0; i < maxToShow; i++)
                {
                    var f = summary.Failures[i];
                    sb.AppendLine($"- {f.ResourceName}: {f.ErrorMessage}");
                }

                if (summary.Failures.Count > maxToShow)
                {
                    sb.AppendLine($"... and {summary.Failures.Count - maxToShow} more.");
                }
            }

            return sb.ToString().TrimEnd();
        }

        public static string FormatByteSize(long bytes)
        {
            if (bytes < 0)
            {
                return "0 B";
            }

            if (bytes < 1024)
            {
                return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
            }

            double kb = bytes / 1024.0;
            if (kb < 1024.0)
            {
                return string.Create(CultureInfo.InvariantCulture, $"{kb:0.0} KB");
            }

            double mb = kb / 1024.0;
            if (mb < 1024.0)
            {
                return string.Create(CultureInfo.InvariantCulture, $"{mb:0.00} MB");
            }

            double gb = mb / 1024.0;
            return string.Create(CultureInfo.InvariantCulture, $"{gb:0.00} GB");
        }

        public static string FormatDuration(double seconds)
        {
            if (seconds <= 0d || double.IsNaN(seconds) || double.IsInfinity(seconds))
            {
                return "-";
            }

            if (seconds < 1.0)
            {
                return string.Create(CultureInfo.InvariantCulture, $"{seconds:0.###} s");
            }

            var ts = TimeSpan.FromSeconds(seconds);
            if (ts.TotalHours >= 1.0)
            {
                return string.Create(CultureInfo.InvariantCulture, $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}");
            }

            return string.Create(CultureInfo.InvariantCulture, $"{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 100}");
        }

        public static string FormatTimestamp(double seconds)
        {
            if (seconds <= 0d || double.IsNaN(seconds) || double.IsInfinity(seconds))
            {
                return "00:00.0";
            }

            var ts = TimeSpan.FromSeconds(seconds);
            if (ts.TotalHours >= 1.0)
            {
                return string.Create(CultureInfo.InvariantCulture, $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}");
            }

            return string.Create(CultureInfo.InvariantCulture, $"{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 100}");
        }

        private AudioPlaybackService EnsureAudioPlaybackService(
            IExternalMiddlewarePlaybackHost host,
            int initialVolume)
        {
            if (_audioPlaybackService != null)
            {
                return _audioPlaybackService;
            }

            var factories = AudioPlaybackService.CreateDefaultFactories(
                getOrCreatePcmPlayer: () => _pcmWavePreviewPlayer ??= PlatformAudioBackendFactory.Default.TryCreatePcmPlayer(
                    msg => Logger.Warning($"External middleware audio preview: {msg}")),
                pcmLoadGate: _pcmLoadGate,
                createFFmpegPlayer: () => CreateAudioMediaPlayer(host),
                log: msg => Logger.Warning($"External middleware audio preview: {msg}"));

            var service = new AudioPlaybackService(
                factories,
                dispatchToUi: action => host.PostToUi(action),
                log: msg => Logger.Warning($"External middleware audio preview: {msg}"));
            service.SetVolume(initialVolume);
            service.PlaybackEnded += OnAudioPlaybackServiceEnded;
            _audioPlaybackService = service;
            return service;
        }

        private static FFmpegMediaPlayer? CreateAudioMediaPlayer(IExternalMiddlewarePlaybackHost host)
        {
            try
            {
                return new FFmpegMediaPlayer(
                    action => host.PostToUi(action),
                    (sr, ch) => PlatformAudioBackendFactory.Default.TryCreateStreamingPlayer(
                        sr,
                        ch,
                        msg => Logger.Warning($"External middleware audio stream sink: {msg}")));
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to create FFmpeg audio player: {ex.Message}");
                return null;
            }
        }

        private void OnAudioPlaybackServiceEnded(object? sender, EventArgs e)
        {
            var vm = _attachedViewModel;
            if (vm != null)
            {
                StopAudioPlayback(vm);
            }
        }

        private async Task StartAudioPreviewPlaybackAsync(ExternalMiddlewareViewModel viewModel)
        {
            var host = _playbackHost;
            if (host == null || host.IsClosed)
            {
                return;
            }

            string? streamKey = BuildCurrentAudioStreamKey(viewModel);
            if (string.IsNullOrEmpty(streamKey))
            {
                return;
            }

            lock (_pcmGateLifecycleLock)
            {
                if (Volatile.Read(ref _disposed) != 0 || _pcmGateDisposed)
                {
                    return;
                }

                _audioOpsInFlight++;
            }

            long gen = Interlocked.Increment(ref _audioGeneration);
            var loadCts = ReplaceCts(ref _audioLoadCts, out var token);

            try
            {
                viewModel.IsAudioLoading = true;
                var service = EnsureAudioPlaybackService(host, viewModel.AudioVolume);
                if (!service.IsLoaded(streamKey))
                {
                    var loadedViaStreaming = await TryLoadStreamingAudioPreviewAsync(viewModel, service, streamKey, token);
                    if (host.IsClosed || token.IsCancellationRequested || gen != Volatile.Read(ref _audioGeneration))
                    {
                        return;
                    }

                    if (!loadedViaStreaming)
                    {
                        var prepared = await viewModel.PrepareAudioPreviewAsync(token);
                        if (host.IsClosed || token.IsCancellationRequested || gen != Volatile.Read(ref _audioGeneration))
                        {
                            return;
                        }

                        if (!prepared.Success || prepared.WavBytes == null || prepared.WavBytes.Length == 0)
                        {
                            return;
                        }

                        byte[] payloadBytes = prepared.WavBytes;
                        string suggestedExt = prepared.SuggestedExtension;
                        long durationMs = prepared.PreviewDurationSeconds > 0d
                            ? (long)Math.Round(prepared.PreviewDurationSeconds * 1000.0)
                            : 0L;
                        string desc = prepared.SummaryText;
                        bool isLinux = RuntimeInformation.IsOSPlatform(OSPlatform.Linux);

                        var loadResult = await service.LoadAsync(
                            streamKey,
                            ct =>
                            {
                                if (string.Equals(suggestedExt, ".wav", StringComparison.OrdinalIgnoreCase))
                                {
                                    long wavDur = AudioPreviewPreparer.TryGetWaveDurationMs(payloadBytes);
                                    long finalDur = wavDur > 0 ? wavDur : durationMs;
                                    return new AudioPreviewSource(payloadBytes, ".wav", finalDur, desc);
                                }

                                return AudioPreviewPreparer.PrepareRawAudioDataForPlayback(
                                    payloadBytes,
                                    suggestedExt,
                                    durationMs,
                                    isLinux,
                                    preferTranscode: false,
                                    cancellationToken: ct);
                            },
                            Composition.ExecutionContextToken.Empty,
                            readCurrentContext: null,
                            externalCancellationToken: token);

                        if (host.IsClosed || token.IsCancellationRequested || gen != Volatile.Read(ref _audioGeneration) || loadResult.Status == AudioPreviewResultStatus.Cancelled)
                        {
                            return;
                        }

                        if (!loadResult.IsSuccess)
                        {
                            viewModel.StatusText = string.IsNullOrWhiteSpace(loadResult.Message)
                                ? "Audio preview backend could not load decoded audio."
                                : loadResult.Message;
                            return;
                        }
                    }

                    _loadedAudioStreamKey = streamKey;
                }

                service.SetVolume(viewModel.AudioVolume);
                var playResult = await service.PlayFromStartAsync(
                    Composition.ExecutionContextToken.Empty,
                    readCurrentContext: null,
                    externalCancellationToken: token);
                if (host.IsClosed || token.IsCancellationRequested || gen != Volatile.Read(ref _audioGeneration) || playResult.Status == AudioPreviewResultStatus.Cancelled)
                {
                    return;
                }

                if (!playResult.IsSuccess)
                {
                    viewModel.StatusText = string.IsNullOrWhiteSpace(playResult.Message)
                        ? "Failed to start audio playback."
                        : playResult.Message;
                    return;
                }

                double finalDurationSec = service.DurationMs > 0
                    ? service.DurationMs / 1000.0
                    : viewModel.AudioDurationSeconds;
                host.SetAudioSliderPermille(0);
                viewModel.UpdateAudioPlaybackState(isPlaying: true, isPaused: false, 0d, finalDurationSec);
                host.StartAudioTimer();
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                ReleaseCtsIfCurrent(ref _audioLoadCts, loadCts);
                if (!host.IsClosed && gen == Volatile.Read(ref _audioGeneration))
                {
                    viewModel.IsAudioLoading = false;
                }

                bool shouldDisposeGate = false;
                lock (_pcmGateLifecycleLock)
                {
                    _audioOpsInFlight--;
                    if (Volatile.Read(ref _disposed) != 0 && _audioOpsInFlight == 0 && !_pcmGateDisposed)
                    {
                        _pcmGateDisposed = true;
                        shouldDisposeGate = true;
                    }
                }

                if (shouldDisposeGate)
                {
                    try
                    {
                        _pcmLoadGate.Dispose();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }
        }

        private async Task<bool> TryLoadStreamingAudioPreviewAsync(
            ExternalMiddlewareViewModel viewModel,
            AudioPlaybackService service,
            string streamKey,
            CancellationToken cancellationToken)
        {
            var resourceItem = viewModel.SelectedResource;
            var streamItem = viewModel.SelectedStream;
            if (resourceItem == null || streamItem == null)
            {
                return false;
            }

            var resource = resourceItem.Descriptor;
            var stream = streamItem.Descriptor;
            if (IsCriUsmResource(resource)
                || string.IsNullOrWhiteSpace(resource.FilePath)
                || !File.Exists(resource.FilePath))
            {
                return false;
            }

            var module = _registry.GetModule(resource.ModuleId);
            if (module?.AudioDecoder is not IExternalStreamingAudioDecoder streamingDecoder)
            {
                return false;
            }

            var keys = CreateKeySnapshot(
                viewModel.KeyProfiles,
                viewModel.UserDecryptionKeyText,
                viewModel.UserDecryptionSubkeyText,
                viewModel.FmodDecryptionKeyText);
            bool hasMatchingKey = HasMatchingKeyForResource(resource, stream, keys);
            if ((stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None) && !hasMatchingKey)
            {
                return false;
            }

            var decodeOptions = new ExternalDecodeOptions
            {
                DecryptionKey = keys.UserDecryptionKey,
                DecryptionSubkey = keys.UserDecryptionSubkey,
                FsbDecryptionKey = keys.FmodDecryptionKey,
                KeyProfiles = keys.EffectiveProfiles.HasAnyKeys ? keys.EffectiveProfiles : null
            };

            var probe = await Task.Run(() =>
            {
                var input = ExternalDiscoveryInput.FromFile(resource.FilePath);
                if (!streamingDecoder.TryOpenPcmStream(
                        input,
                        stream,
                        decodeOptions,
                        out var pcmStream,
                        out _,
                        out _,
                        cancellationToken)
                    || pcmStream == null)
                {
                    return (Available: false, DurationMs: 0L, SampleRate: 0, Channels: 0);
                }

                using (pcmStream)
                {
                    var sampleRate = pcmStream.SampleRate > 0 ? pcmStream.SampleRate : stream.SampleRate;
                    var channels = pcmStream.Channels > 0 ? pcmStream.Channels : stream.Channels;
                    var durationMs = pcmStream.TotalFrames > 0 && pcmStream.SampleRate > 0
                        ? (long)Math.Round(pcmStream.TotalFrames * 1000.0 / pcmStream.SampleRate)
                        : (stream.DurationSeconds > 0d ? (long)Math.Round(stream.DurationSeconds * 1000.0) : 0L);
                    return (Available: true, DurationMs: durationMs, SampleRate: sampleRate, Channels: channels);
                }
            }, cancellationToken);

            if (!probe.Available)
            {
                return false;
            }

            string summary = string.Create(
                CultureInfo.InvariantCulture,
                $"{stream.Name} | {stream.Codec} -> PCM | {probe.SampleRate} Hz, {probe.Channels} ch | {FormatDuration(probe.DurationMs / 1000.0)}");

            var loadResult = await service.LoadAsync(
                streamKey,
                loadToken => new AudioPreviewSource(Array.Empty<byte>(), ".wav", probe.DurationMs, summary)
                {
                    OpenPcmStream = () =>
                    {
                        if (loadToken.IsCancellationRequested || !File.Exists(resource.FilePath))
                        {
                            return null;
                        }

                        var streamInput = ExternalDiscoveryInput.FromFile(resource.FilePath);
                        return streamingDecoder.TryOpenPcmStream(
                            streamInput,
                            stream,
                            decodeOptions,
                            out var opened,
                            out _,
                            out _)
                            ? opened
                            : null;
                    },
                    PreferStreaming = true
                },
                Composition.ExecutionContextToken.Empty,
                readCurrentContext: null,
                externalCancellationToken: cancellationToken);

            return loadResult.IsSuccess;
        }

        private static string? BuildCurrentAudioStreamKey(ExternalMiddlewareViewModel viewModel)
        {
            var res = viewModel.SelectedResource;
            var stream = viewModel.SelectedStream;
            if (res == null || stream == null)
            {
                return null;
            }

            return $"{res.Descriptor.FilePath}|{stream.StreamId}";
        }

        private (bool Success, List<string> ExportedPaths, int SkippedStreams, List<ExternalDiagnostic> Diagnostics, string? ErrorMessage)
            ExportSingleResourceIsolated(
                ExternalResourceDescriptor descriptor,
                string targetDir,
                bool exportRaw,
                bool exportMetadata,
                bool decodeVideoAudioToWav,
                ExternalMiddlewareKeySnapshot keys,
                CancellationToken cancellationToken)
        {
            var exportedPaths = new List<string>();
            var diagnostics = new List<ExternalDiagnostic>();
            int skippedStreams = 0;

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(descriptor.FilePath) || !File.Exists(descriptor.FilePath))
                {
                    string missingMsg = $"Source file not found: '{descriptor.FilePath}'.";
                    diagnostics.Add(new ExternalDiagnostic(
                        "EXT_EXPORT_SOURCE_MISSING",
                        ExternalDiagnosticSeverity.Error,
                        missingMsg,
                        descriptor.FilePath));
                    return (false, exportedPaths, skippedStreams, diagnostics, missingMsg);
                }

                Directory.CreateDirectory(targetDir);

                if (IsCriUsmResource(descriptor))
                {
                    var videoModule = ResolveExternalVideoModule();
                    var demuxResult = videoModule.StreamExtractor.ExtractStreams(
                        descriptor.FilePath,
                        targetDir,
                        new VideoStreamExtractionOptions
                        {
                            WriteMetadataSidecar = exportMetadata,
                            OverwriteExisting = false,
                            DecodeAudioToWav = decodeVideoAudioToWav,
                            DecryptionKey = keys.UserDecryptionKey
                        },
                        cancellationToken);

                    if (demuxResult.Diagnostics.Count > 0)
                    {
                        diagnostics.AddRange(demuxResult.Diagnostics);
                    }

                    if (!demuxResult.Success)
                    {
                        return (false, exportedPaths, skippedStreams, diagnostics, demuxResult.ErrorMessage ?? "USM demux export failed.");
                    }

                    for (int t = 0; t < demuxResult.Tracks.Count; t++)
                    {
                        var track = demuxResult.Tracks[t];
                        if (track.Extracted && !string.IsNullOrWhiteSpace(track.OutputPath) && File.Exists(track.OutputPath))
                        {
                            exportedPaths.Add(track.OutputPath);
                            if (!string.IsNullOrWhiteSpace(track.DecodedAudioOutputPath) && File.Exists(track.DecodedAudioOutputPath))
                            {
                                exportedPaths.Add(track.DecodedAudioOutputPath);
                            }
                        }
                        else if (!track.Extracted)
                        {
                            skippedStreams++;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(demuxResult.MetadataSidecarPath) && File.Exists(demuxResult.MetadataSidecarPath))
                    {
                        exportedPaths.Add(demuxResult.MetadataSidecarPath);
                    }
                }
                else
                {
                    var exportResult = _registry.ExportResource(
                        descriptor,
                        targetDir,
                        new ExternalExportOptions
                        {
                            WriteMetadataSidecar = exportMetadata,
                            InjectWavSmplLoopChunk = true,
                            OverwriteExisting = false,
                            DecryptionKey = keys.UserDecryptionKey,
                            DecryptionSubkey = keys.UserDecryptionSubkey,
                            FsbDecryptionKey = keys.FmodDecryptionKey,
                            KeyProfiles = keys.EffectiveProfiles.HasAnyKeys ? keys.EffectiveProfiles : null
                        },
                        cancellationToken);

                    if (exportResult.Diagnostics.Count > 0)
                    {
                        diagnostics.AddRange(exportResult.Diagnostics);
                    }

                    if (!exportResult.Success)
                    {
                        return (false, exportedPaths, skippedStreams, diagnostics, exportResult.ErrorMessage ?? "Resource export failed.");
                    }

                    for (int s = 0; s < exportResult.Streams.Count; s++)
                    {
                        var entry = exportResult.Streams[s];
                        if (entry.Exported && !string.IsNullOrWhiteSpace(entry.OutputPath) && File.Exists(entry.OutputPath))
                        {
                            exportedPaths.Add(entry.OutputPath);
                        }
                        else if (!entry.Exported)
                        {
                            skippedStreams++;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(exportResult.MetadataSidecarPath) && File.Exists(exportResult.MetadataSidecarPath))
                    {
                        exportedPaths.Add(exportResult.MetadataSidecarPath);
                    }
                }

                if (exportRaw)
                {
                    var reserved = SafePathValidator.CreateReservedPathSet();
                    string rawName = Path.GetFileName(descriptor.FilePath);
                    string stem = DefaultExternalResourceExporter.SanitizeFileNameSegment(Path.GetFileNameWithoutExtension(rawName));
                    string ext = Path.GetExtension(rawName);
                    string safeRawName = string.IsNullOrEmpty(ext) ? stem + ".bin" : stem + ext;
                    string rawTarget = SafePathValidator.ReserveUniqueSafeOutputPath(
                        targetDir,
                        safeRawName,
                        reserved,
                        checkExistingOnDisk: true);
                    File.Copy(descriptor.FilePath, rawTarget, overwrite: false);
                    exportedPaths.Add(rawTarget);
                }

                return (true, exportedPaths, skippedStreams, diagnostics, null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                string err = $"Export failed for '{descriptor.DisplayName}': {ex.Message}";
                diagnostics.Add(new ExternalDiagnostic("EXT_UI_EXPORT_ERROR", ExternalDiagnosticSeverity.Error, err, descriptor.FilePath));
                return (false, exportedPaths, skippedStreams, diagnostics, err);
            }
        }

        private ExternalSingleStreamExportResult ExportSingleStreamInternal(
            ExternalResourceDescriptor resource,
            ExternalStreamDescriptor stream,
            string outputDir,
            bool decodeVideoAudioToWav,
            ExternalMiddlewareKeySnapshot keys,
            CancellationToken cancellationToken)
        {
            bool hasMatchingKey = HasMatchingKeyForResource(resource, stream, keys);
            if ((stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None) && !hasMatchingKey)
            {
                string msg = $"Protected stream '{stream.Name}' ({stream.ProtectionStatus}) was not decoded or exported.";
                return new ExternalSingleStreamExportResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    ErrorMessage = msg,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic("EXT_EXPORT_PROTECTED", ExternalDiagnosticSeverity.Warning, msg, stream.Id)
                    }
                };
            }

            if (string.IsNullOrWhiteSpace(resource.FilePath) || !File.Exists(resource.FilePath))
            {
                string msg = $"Source file not found: '{resource.FilePath}'.";
                return new ExternalSingleStreamExportResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    ErrorMessage = msg,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic("EXT_EXPORT_SOURCE_MISSING", ExternalDiagnosticSeverity.Error, msg, resource.FilePath)
                    }
                };
            }

            string fullRoot = Path.GetFullPath(outputDir);
            Directory.CreateDirectory(fullRoot);

            if (IsCriUsmResource(resource))
            {
                var videoModule = ResolveExternalVideoModule();
                var extract = videoModule.StreamExtractor.ExtractStreams(
                    resource.FilePath,
                    fullRoot,
                    new VideoStreamExtractionOptions
                    {
                        TrackIds = new[] { stream.Id },
                        WriteMetadataSidecar = false,
                        OverwriteExisting = false,
                        DecodeAudioToWav = decodeVideoAudioToWav,
                        DecryptionKey = keys.UserDecryptionKey
                    },
                    cancellationToken);

                var entry = extract.Tracks.FirstOrDefault(t =>
                    string.Equals(t.TrackId, stream.Id, StringComparison.OrdinalIgnoreCase));

                if (!extract.Success || entry == null || !entry.Extracted || string.IsNullOrWhiteSpace(entry.OutputPath))
                {
                    string reason = !string.IsNullOrWhiteSpace(extract.ErrorMessage)
                        ? extract.ErrorMessage
                        : (!string.IsNullOrWhiteSpace(entry?.SkippedReason)
                            ? entry.SkippedReason
                            : $"USM stream '{stream.Id}' could not be extracted.");
                    return new ExternalSingleStreamExportResult
                    {
                        Success = false,
                        StreamId = stream.Id,
                        ErrorMessage = reason,
                        Diagnostics = extract.Diagnostics
                    };
                }

                string chosenPath = decodeVideoAudioToWav
                    && !string.IsNullOrWhiteSpace(entry.DecodedAudioOutputPath)
                    && File.Exists(entry.DecodedAudioOutputPath)
                    ? entry.DecodedAudioOutputPath
                    : entry.OutputPath;
                long chosenSize = string.Equals(chosenPath, entry.DecodedAudioOutputPath, StringComparison.OrdinalIgnoreCase)
                    ? entry.DecodedAudioSizeBytes
                    : entry.OutputSizeBytes;

                return new ExternalSingleStreamExportResult
                {
                    Success = true,
                    StreamId = stream.Id,
                    OutputPath = chosenPath,
                    OutputSizeBytes = chosenSize,
                    Diagnostics = extract.Diagnostics
                };
            }

            var module = _registry.GetModule(resource.ModuleId);
            if (module == null || module.AudioDecoder == null)
            {
                string reason = !string.IsNullOrWhiteSpace(stream.UnsupportedReason)
                    ? stream.UnsupportedReason
                    : $"Module '{resource.ModuleId}' does not provide a stream decoder; use 'Export Selected' with Raw Copy to export the container.";
                return new ExternalSingleStreamExportResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    ErrorMessage = reason,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic("EXT_EXPORT_NO_STREAM_DECODER", ExternalDiagnosticSeverity.Loss, reason, stream.Id)
                    }
                };
            }

            if ((!stream.IsDecodable && !hasMatchingKey)
                || (!stream.IsEncrypted && !module.AudioDecoder.CanDecodeCodec(stream.Codec)))
            {
                string reason = !string.IsNullOrWhiteSpace(stream.UnsupportedReason)
                    ? stream.UnsupportedReason
                    : $"Codec '{stream.Codec}' is not decodable by module '{module.ModuleId}'.";
                return new ExternalSingleStreamExportResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    ErrorMessage = reason,
                    Diagnostics = new[]
                    {
                        new ExternalDiagnostic("EXT_EXPORT_UNSUPPORTED_CODEC", ExternalDiagnosticSeverity.Loss, reason, stream.Id)
                    }
                };
            }

            var input = ExternalDiscoveryInput.FromFile(resource.FilePath);
            var decodeOptions = new ExternalDecodeOptions
            {
                DecryptionKey = keys.UserDecryptionKey,
                DecryptionSubkey = keys.UserDecryptionSubkey,
                FsbDecryptionKey = keys.FmodDecryptionKey,
                KeyProfiles = keys.EffectiveProfiles.HasAnyKeys ? keys.EffectiveProfiles : null
            };

            string rawStem = !string.IsNullOrWhiteSpace(stream.Name) ? stream.Name : stream.Id;
            if (module.AudioDecoder is IExternalStreamingAudioDecoder streamingDecoder
                && streamingDecoder.TryOpenPcmStream(
                    input,
                    stream,
                    decodeOptions,
                    out var pcmStream,
                    out var streamDiagnostics,
                    out _,
                    cancellationToken)
                && pcmStream != null)
            {
                using (pcmStream)
                {
                    bool streamLoopWritten = false;
                    AudioSmplLoopInfo? loopInfo = null;
                    if (stream.IsLooping
                        && stream.LoopStart.HasValue
                        && stream.LoopEnd.HasValue
                        && stream.LoopStart.Value >= 0
                        && stream.LoopEnd.Value >= stream.LoopStart.Value
                        && stream.LoopEnd.Value <= uint.MaxValue)
                    {
                        loopInfo = new AudioSmplLoopInfo((uint)stream.LoopStart.Value, (uint)stream.LoopEnd.Value);
                        streamLoopWritten = true;
                    }

                    string streamedFileName = DefaultExternalResourceExporter.SanitizeFileNameSegment(rawStem) + ".wav";
                    var streamedReservedPaths = SafePathValidator.CreateReservedPathSet();
                    string streamedTargetPath = SafePathValidator.ReserveUniqueSafeOutputPath(
                        fullRoot,
                        streamedFileName,
                        streamedReservedPaths,
                        checkExistingOnDisk: true);

                    long streamedSize = 0;
                    try
                    {
                        using (var fileStream = new FileStream(
                            streamedTargetPath,
                            FileMode.CreateNew,
                            FileAccess.ReadWrite,
                            FileShare.None,
                            bufferSize: 65536))
                        {
                            pcmStream.WriteToWavStream(fileStream, loopInfo, cancellationToken);
                            streamedSize = fileStream.Length;
                        }
                    }
                    catch
                    {
                        MediaTempFiles.TryDeleteNow(streamedTargetPath);
                        throw;
                    }

                    return new ExternalSingleStreamExportResult
                    {
                        Success = true,
                        StreamId = stream.Id,
                        OutputPath = streamedTargetPath,
                        OutputSizeBytes = streamedSize,
                        LoopChunkWritten = streamLoopWritten,
                        Diagnostics = streamDiagnostics
                    };
                }
            }

            var decoded = module.AudioDecoder.DecodeStream(
                input,
                stream,
                decodeOptions,
                cancellationToken);
            if (!decoded.Success || decoded.WavBytes == null || decoded.WavBytes.Length == 0)
            {
                return new ExternalSingleStreamExportResult
                {
                    Success = false,
                    StreamId = stream.Id,
                    ErrorMessage = decoded.ErrorMessage ?? $"Failed to decode stream '{stream.Name}'.",
                    Diagnostics = decoded.Diagnostics
                };
            }

            byte[] outputBytes = decoded.WavBytes;
            bool loopWritten = false;
            string extension = DetectAudioPayloadExtension(outputBytes);

            if (string.Equals(extension, ".wav", StringComparison.OrdinalIgnoreCase)
                && stream.IsLooping
                && stream.LoopStart.HasValue
                && stream.LoopEnd.HasValue
                && stream.LoopStart.Value >= 0
                && stream.LoopEnd.Value >= stream.LoopStart.Value
                && stream.LoopEnd.Value <= uint.MaxValue
                && AudioMetadataExporter.TryInspectWav(outputBytes, out var wavInfo)
                && !wavInfo.HasSmplChunk)
            {
                int rate = wavInfo.SampleRate > 0 ? wavInfo.SampleRate : stream.SampleRate;
                outputBytes = AudioMetadataExporter.InjectWavSmplChunk(
                    outputBytes,
                    (uint)stream.LoopStart.Value,
                    (uint)stream.LoopEnd.Value,
                    rate);
                loopWritten = true;
            }

            string safeFileName = DefaultExternalResourceExporter.SanitizeFileNameSegment(rawStem) + extension;
            var reservedPaths = SafePathValidator.CreateReservedPathSet();
            string targetPath = SafePathValidator.ReserveUniqueSafeOutputPath(
                fullRoot,
                safeFileName,
                reservedPaths,
                checkExistingOnDisk: true);

            File.WriteAllBytes(targetPath, outputBytes);

            return new ExternalSingleStreamExportResult
            {
                Success = true,
                StreamId = stream.Id,
                OutputPath = targetPath,
                OutputSizeBytes = outputBytes.Length,
                LoopChunkWritten = loopWritten,
                Diagnostics = decoded.Diagnostics
            };
        }

        private void TrackTempPreviewFile(string filePath, string tempSubDirectory)
        {
            lock (_tempTrackingGate)
            {
                _trackedTempDirectories.Add(tempSubDirectory);
                _tempFileToDirectory[filePath] = tempSubDirectory;
            }
        }

        private ExternalVideoModule ResolveExternalVideoModule()
        {
            if (_registry.GetModule(ExternalVideoModule.DefaultModuleId) is ExternalVideoModule registered)
            {
                return registered;
            }

            return new ExternalVideoModule();
        }

        private static ExternalStreamDescriptor? ResolveUsmPreviewTrack(
            ExternalResourceDescriptor resource,
            ExternalStreamDescriptor? selectedStream,
            bool allowEncrypted,
            out string? error)
        {
            error = null;
            if (selectedStream != null)
            {
                if (IsSubtitleTrack(selectedStream))
                {
                    error = $"Selected USM track '{selectedStream.Id}' is a subtitle track; select a video or audio track to preview.";
                    return null;
                }

                if (!allowEncrypted && (selectedStream.IsEncrypted || selectedStream.ProtectionStatus != ExternalProtectionStatus.None))
                {
                    error = $"Selected USM track '{selectedStream.Id}' is protected ({selectedStream.ProtectionStatus}) and cannot be previewed.";
                    return null;
                }

                return selectedStream;
            }

            var videoTrack = resource.Streams.FirstOrDefault(s =>
                (allowEncrypted || (!s.IsEncrypted && s.ProtectionStatus == ExternalProtectionStatus.None))
                && s.Metadata.TryGetValue("trackKind", out var kind)
                && string.Equals(kind, nameof(VideoTrackKind.Video), StringComparison.OrdinalIgnoreCase));
            if (videoTrack != null)
            {
                return videoTrack;
            }

            return allowEncrypted
                ? resource.Streams.FirstOrDefault(s => !IsSubtitleTrack(s))
                : resource.Streams.FirstOrDefault(IsDemuxableUsmMediaTrack);
        }

        private static bool IsDemuxableUsmMediaTrack(ExternalStreamDescriptor stream)
        {
            if (stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None)
            {
                return false;
            }

            return !IsSubtitleTrack(stream);
        }

        private static bool IsSubtitleTrack(ExternalStreamDescriptor stream)
        {
            return stream.Metadata.TryGetValue("trackKind", out var kind)
                && string.Equals(kind, nameof(VideoTrackKind.Subtitle), StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsDirectStandardVideoResource(ExternalResourceDescriptor resource)
        {
            if (DirectVideoFormatIds.Contains(resource.FormatId))
            {
                return true;
            }

            string ext = ExternalDiscoveryInput.NormalizeExtension(resource.FilePath);
            return DirectVideoExtensions.Contains(ext);
        }

        private static bool IsCriUsmResource(ExternalResourceDescriptor resource)
        {
            if (string.Equals(resource.FormatId, ExternalVideoModule.CriUsmFormatId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string ext = ExternalDiscoveryInput.NormalizeExtension(resource.FilePath);
            return string.Equals(ext, ".usm", StringComparison.OrdinalIgnoreCase);
        }

        private static double ResolveVideoDurationSeconds(
            ExternalResourceDescriptor resource,
            ExternalStreamDescriptor? stream)
        {
            if (stream != null && stream.DurationSeconds > 0d)
            {
                return stream.DurationSeconds;
            }

            if (resource.Metadata.TryGetValue("durationSeconds", out var durStr)
                && double.TryParse(durStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
                && parsed > 0d)
            {
                return parsed;
            }

            double maxStream = 0d;
            for (int i = 0; i < resource.Streams.Count; i++)
            {
                if (resource.Streams[i].DurationSeconds > maxStream)
                {
                    maxStream = resource.Streams[i].DurationSeconds;
                }
            }

            return maxStream;
        }

        private static string DetectAudioPayloadExtension(byte[] data)
        {
            if (data.Length >= 4
                && data[0] == (byte)'O'
                && data[1] == (byte)'g'
                && data[2] == (byte)'g'
                && data[3] == (byte)'S')
            {
                return ".ogg";
            }

            return ".wav";
        }

        private static bool MatchesModuleFilter(ExternalResourceItemViewModel item, string filter)
        {
            if (string.IsNullOrWhiteSpace(filter)
                || string.Equals(filter, FilterAll, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return string.Equals(item.ModuleDisplayName, filter, StringComparison.OrdinalIgnoreCase)
                || string.Equals(item.ModuleId, filter, StringComparison.OrdinalIgnoreCase);
        }

        private static bool MatchesKindFilter(ExternalResourceItemViewModel item, string filter)
        {
            if (string.IsNullOrWhiteSpace(filter)
                || string.Equals(filter, FilterAll, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return string.Equals(item.KindText, filter, StringComparison.OrdinalIgnoreCase);
        }

        private static bool MatchesSearch(ExternalResourceItemViewModel item, string query)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return true;
            }

            if (item.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.RelativePath.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.FormatId.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.ModuleId.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.ModuleDisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.KindText.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.ProtectionBadge.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var streams = item.Descriptor.Streams;
            for (int i = 0; i < streams.Count; i++)
            {
                var s = streams[i];
                if (s.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || s.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || s.Codec.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            var events = item.Descriptor.Events;
            for (int i = 0; i < events.Count; i++)
            {
                var e = events[i];
                if (e.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(e.Path) && e.Path.Contains(query, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }

            return false;
        }

        private CancellationTokenSource ReplaceCts(ref CancellationTokenSource? slot, out CancellationToken token)
        {
            var next = new CancellationTokenSource();
            var previous = Interlocked.Exchange(ref slot, next);
            CancelCtsOnly(previous);

            if (Volatile.Read(ref _disposed) != 0)
            {
                Interlocked.CompareExchange(ref slot, null, next);
                CancelCtsOnly(next);
                token = new CancellationToken(canceled: true);
                return next;
            }

            token = next.Token;
            return next;
        }

        private static void ReleaseCtsIfCurrent(ref CancellationTokenSource? slot, CancellationTokenSource expected)
        {
            Interlocked.CompareExchange(ref slot, null, expected);
            try
            {
                expected.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private static void CancelCts(ref CancellationTokenSource? cts)
        {
            var previous = Interlocked.Exchange(ref cts, null);
            CancelCtsOnly(previous);
        }

        private static void CancelCtsOnly(CancellationTokenSource? cts)
        {
            if (cts == null)
            {
                return;
            }

            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private static void TryDeleteDirectoryQuietly(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
