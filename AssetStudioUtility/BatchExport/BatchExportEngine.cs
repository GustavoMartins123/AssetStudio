#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using AssetStudio.Interchange;
using AssetStudio.Security;
using AssetStudio.SpecializedExport;

namespace AssetStudio.BatchExport
{
    public readonly record struct BatchExportProgress(
        int ProcessedCount,
        int TotalCount,
        string CurrentAssetName,
        string CurrentAssetType,
        BatchEntryStatus? LastStatus);

    public sealed class BatchExportRequest
    {
        public string InputPath { get; init; } = string.Empty;
        public string OutputDirectory { get; init; } = string.Empty;
        public string? ManifestPath { get; init; }
        public IBatchDependencyResolver? DependencyResolver { get; init; }
        public TextWriter? ProgressWriter { get; init; }
        public TextWriter? ErrorWriter { get; init; }
        public Action<BatchExportProgress>? ProgressCallback { get; init; }
        public CancellationToken CancellationToken { get; init; } = CancellationToken.None;
    }

    public sealed class BatchExportResult
    {
        public BatchExportManifest Manifest { get; init; } = new();
        public string? ManifestFilePath { get; init; }
        public ExportOutcomeStatus OutcomeStatus { get; init; }
        public long ElapsedMs { get; init; }
        public bool WasCancelled { get; init; }
    }

    /// <summary>
    /// Deterministic, resumable, streaming batch export engine shared by AssetStudio.UseCases, CLI, and GUI.
    /// </summary>
    public sealed class BatchExportEngine
    {
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        public static readonly IReadOnlyList<ClassIDType> AllSupportedTypes = new[]
        {
            ClassIDType.Texture2D,
            ClassIDType.Texture2DArray,
            ClassIDType.Cubemap,
            ClassIDType.TextAsset,
            ClassIDType.Mesh,
            ClassIDType.Sprite,
            ClassIDType.SpriteAtlas,
            ClassIDType.AudioClip,
            ClassIDType.Font,
            ClassIDType.Shader,
            ClassIDType.ComputeShader,
            ClassIDType.MonoBehaviour,
            ClassIDType.VideoClip,
            ClassIDType.AnimationClip,
            ClassIDType.Animator,
            ClassIDType.Material,
            ClassIDType.Avatar,
            ClassIDType.AnimatorController,
            ClassIDType.AnimatorOverrideController
        };

        private static readonly HashSet<ClassIDType> SupportedTypeSet = new(AllSupportedTypes);

        private readonly AssetsManager _assetsManager;
        private readonly ExportPreset _preset;
        private readonly Dictionary<string, string> _sourceFileSha256Cache = new(StringComparer.OrdinalIgnoreCase);
        private AssemblyLoader? _assemblyLoader;
        private Dictionary<uint, string>? _bonePathHash;
        private Dictionary<uint, string>? _morphChannelNames;
        private HashSet<Texture2D>? _knownNormalMaps;

        public BatchExportEngine(AssetsManager assetsManager, ExportPreset preset)
        {
            _assetsManager = assetsManager ?? throw new ArgumentNullException(nameof(assetsManager));
            _preset = (preset ?? throw new ArgumentNullException(nameof(preset))).Clone();
            _preset.EnsureValid();
        }

        public BatchExportResult Execute(BatchExportRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (string.IsNullOrWhiteSpace(request.OutputDirectory))
            {
                throw new ArgumentException("OutputDirectory is required.", nameof(request));
            }

            var sw = Stopwatch.StartNew();
            string fullOutputRoot = Path.GetFullPath(request.OutputDirectory);
            string manifestPath = !string.IsNullOrWhiteSpace(request.ManifestPath)
                ? Path.GetFullPath(request.ManifestPath)
                : SafePathGuard.ResolveSafePath(fullOutputRoot, _preset.Execution.ManifestFileName);
            SafePathGuard.ValidateWritableOutputPath(
                manifestPath,
                rootDirectory: string.IsNullOrWhiteSpace(request.ManifestPath) ? fullOutputRoot : null);

            string optionsFingerprint = _preset.ComputeOptionsFingerprint();
            bool dryRun = _preset.Execution.DryRun;
            bool resumeEnabled = _preset.Execution.ResumeEnabled
                && _preset.Execution.OverwritePolicy != ExportOverwritePolicy.OverwriteAll;

            BatchExportManifest? previousManifest = resumeEnabled
                ? BatchExportManifest.TryLoadFromFile(manifestPath)
                : null;

            bool canReusePreviousManifest = previousManifest != null
                && string.Equals(previousManifest.OptionsFingerprint, optionsFingerprint, StringComparison.Ordinal);

            var previousByKey = BuildPreviousEntryLookup(canReusePreviousManifest ? previousManifest : null);

            var matchedHandles = ExportFilterEvaluator.SelectHandles(
                _assetsManager,
                _preset.Filter,
                request.DependencyResolver,
                SupportedTypeSet);

            var resolver = new ExportPathResolver(fullOutputRoot, _preset.PathLayout);
            var entries = new List<BatchExportManifestEntry>(matchedHandles.Count);

            int exportedCount = 0;
            int resumedSkippedCount = 0;
            int skippedCount = 0;
            int failedCount = 0;
            int plannedCount = 0;
            int collisionCount = 0;
            int formatLossCount = 0;
            int modelsValidatedCount = 0;
            int modelsValidCount = 0;
            int modelsInvalidCount = 0;
            int companionArtifactCount = 0;
            int checkpointCount = 0;
            int completedSinceCheckpoint = 0;
            bool wasCancelled = false;

            var identity = ExportBuildIdentity.Resolve(typeof(BatchExportEngine).Assembly);
            string createdUtc = previousManifest?.CreatedUtc ?? DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            string normalizedInputPath = string.IsNullOrWhiteSpace(request.InputPath) ? string.Empty : Path.GetFullPath(request.InputPath);
            int checkpointInterval = _preset.Execution.ManifestCheckpointInterval;

            byte[] hashBuffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                for (int i = 0; i < matchedHandles.Count; i++)
                {
                    if (request.CancellationToken.IsCancellationRequested)
                    {
                        wasCancelled = true;
                        break;
                    }

                    var handle = matchedHandles[i];
                    string sourceKey = GetSourceKey(handle, request.DependencyResolver);

                    if (!SupportedTypeSet.Contains(handle.Type))
                    {
                        skippedCount++;
                        var skippedEntry = CreateSimpleEntry(
                            handle,
                            sourceKey,
                            string.Empty,
                            handle.Name ?? string.Empty,
                            string.Empty,
                            BatchEntryStatus.Skipped,
                            failureCode: "UnsupportedType",
                            failureMessage: $"Asset type '{handle.Type}' is not supported by batch export.");
                        entries.Add(skippedEntry);
                        ReportProgress(request, i + 1, matchedHandles.Count, handle.Name ?? string.Empty, handle.Type.ToString(), skippedEntry.Status);
                        continue;
                    }

                    try
                    {
                        var obj = handle.RealObject ?? _assetsManager.ResolveHandle(handle);
                        if (obj == null)
                        {
                            skippedCount++;
                            var missingEntry = CreateSimpleEntry(
                                handle,
                                sourceKey,
                                string.Empty,
                                handle.Name ?? string.Empty,
                                string.Empty,
                                BatchEntryStatus.Skipped,
                                failureCode: "ResolveFailed",
                                failureMessage: "Asset handle could not be resolved from its serialized file.");
                            entries.Add(missingEntry);
                            ReportProgress(request, i + 1, matchedHandles.Count, handle.Name ?? string.Empty, handle.Type.ToString(), missingEntry.Status);
                            continue;
                        }

                        string baseName = GetExportBaseName(handle, obj);
                        string sourceSha256 = _preset.Execution.ComputeSourceChecksums
                            ? ComputeSourceSha256(handle, obj, sourceKey, hashBuffer, request.CancellationToken)
                            : string.Empty;

                        var itemEntries = ProcessAsset(
                            handle,
                            obj,
                            sourceKey,
                            sourceSha256,
                            baseName,
                            resolver,
                            fullOutputRoot,
                            previousByKey,
                            dryRun,
                            request);

                        BatchEntryStatus? lastStatus = null;
                        for (int e = 0; e < itemEntries.Count; e++)
                        {
                            var entry = itemEntries[e];
                            entries.Add(entry);
                            lastStatus = entry.Status;

                            if (!string.IsNullOrEmpty(entry.CollisionResolvedFrom))
                            {
                                collisionCount++;
                            }
                            formatLossCount += entry.FormatLosses.Count;

                            if (entry.ModelValidation != null)
                            {
                                modelsValidatedCount++;
                                if (entry.ModelValidation.IsValid)
                                {
                                    modelsValidCount++;
                                }
                                else
                                {
                                    modelsInvalidCount++;
                                }
                            }

                            if (entry.CompanionArtifacts != null)
                            {
                                companionArtifactCount += entry.CompanionArtifacts.Count;
                            }

                            switch (entry.Status)
                            {
                                case BatchEntryStatus.Exported:
                                    exportedCount++;
                                    completedSinceCheckpoint++;
                                    break;
                                case BatchEntryStatus.ResumedSkipped:
                                    resumedSkippedCount++;
                                    break;
                                case BatchEntryStatus.Skipped:
                                    skippedCount++;
                                    break;
                                case BatchEntryStatus.Failed:
                                    failedCount++;
                                    break;
                                case BatchEntryStatus.Planned:
                                    plannedCount++;
                                    break;
                            }
                        }

                        ReportProgress(request, i + 1, matchedHandles.Count, baseName, handle.Type.ToString(), lastStatus);

                        // Incremental atomic checkpoint during long batch runs so a crash or mid-run cancel retains all completed entries.
                        if (!dryRun
                            && checkpointInterval > 0
                            && completedSinceCheckpoint >= checkpointInterval
                            && i + 1 < matchedHandles.Count)
                        {
                            checkpointCount++;
                            completedSinceCheckpoint = 0;
                            var checkpointManifest = BuildManifestSnapshot(
                                identity,
                                optionsFingerprint,
                                normalizedInputPath,
                                fullOutputRoot,
                                dryRun,
                                ExportOutcomeStatus.Cancelled,
                                createdUtc,
                                matchedHandles.Count,
                                exportedCount,
                                resumedSkippedCount,
                                skippedCount,
                                failedCount,
                                plannedCount,
                                collisionCount,
                                formatLossCount,
                                modelsValidatedCount,
                                modelsValidCount,
                                modelsInvalidCount,
                                companionArtifactCount,
                                checkpointCount,
                                entries);
                            checkpointManifest.WriteJson(manifestPath);
                        }

                        if (!_preset.Execution.ContinueOnError && failedCount > 0)
                        {
                            break;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        wasCancelled = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        failedCount++;
                        request.ErrorWriter?.WriteLine($"Failed: {handle.Type} {handle.PathID} ({handle.Name}): {ex.Message}");
                        entries.Add(CreateSimpleEntry(
                            handle,
                            sourceKey,
                            string.Empty,
                            handle.Name ?? string.Empty,
                            string.Empty,
                            BatchEntryStatus.Failed,
                            failureCode: "ExportError",
                            failureMessage: ex.Message));
                        ReportProgress(request, i + 1, matchedHandles.Count, handle.Name ?? string.Empty, handle.Type.ToString(), BatchEntryStatus.Failed);

                        if (!_preset.Execution.ContinueOnError)
                        {
                            break;
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(hashBuffer);
            }

            sw.Stop();
            int effectiveSuccessCount = exportedCount + resumedSkippedCount + plannedCount;
            var outcomeStatus = ExportReport.ComputeOutcomeStatus(
                exportedCount: effectiveSuccessCount,
                skippedCount: skippedCount,
                partialCount: 0,
                failedCount: failedCount,
                cancelledCount: wasCancelled ? Math.Max(1, matchedHandles.Count - entries.Count) : 0,
                wasCancelled: wasCancelled);

            var manifest = BuildManifestSnapshot(
                identity,
                optionsFingerprint,
                normalizedInputPath,
                fullOutputRoot,
                dryRun,
                outcomeStatus,
                createdUtc,
                matchedHandles.Count,
                exportedCount,
                resumedSkippedCount,
                skippedCount,
                failedCount,
                plannedCount,
                collisionCount,
                formatLossCount,
                modelsValidatedCount,
                modelsValidCount,
                modelsInvalidCount,
                companionArtifactCount,
                checkpointCount,
                entries);

            string? writtenManifestPath = null;
            if (!dryRun)
            {
                manifest.WriteJson(manifestPath);
                writtenManifestPath = manifestPath;
            }

            return new BatchExportResult
            {
                Manifest = manifest,
                ManifestFilePath = writtenManifestPath,
                OutcomeStatus = outcomeStatus,
                ElapsedMs = sw.ElapsedMilliseconds,
                WasCancelled = wasCancelled
            };
        }

        public static BatchModelValidationInfo ValidateModelFile(string filePath, ModelExportFormat format)
        {
            switch (format)
            {
                case ModelExportFormat.Glb:
                case ModelExportFormat.Gltf:
                {
                    var val = format == ModelExportFormat.Glb
                        ? Gltf2StructuralValidator.ValidateGlbFile(filePath)
                        : Gltf2StructuralValidator.ValidateGltfFile(filePath);
                    return new BatchModelValidationInfo
                    {
                        Format = format.ToString(),
                        IsValid = val.IsValid,
                        ErrorCount = val.Errors.Count,
                        WarningCount = val.Warnings.Count,
                        MeshCount = val.MeshCount,
                        MaterialCount = val.MaterialCount,
                        TextureCount = val.TextureCount,
                        SkinCount = val.SkinCount,
                        AnimationCount = val.AnimationCount,
                        Errors = new List<string>(val.Errors),
                        Warnings = new List<string>(val.Warnings)
                    };
                }

                case ModelExportFormat.Fbx:
                {
                    var val = FbxFormatValidator.ValidateFile(filePath);
                    return new BatchModelValidationInfo
                    {
                        Format = format.ToString(),
                        IsValid = val.IsValid,
                        ErrorCount = val.Errors.Count,
                        WarningCount = val.Warnings.Count,
                        MeshCount = val.GeometryCount,
                        MaterialCount = val.MaterialCount,
                        TextureCount = val.TextureCount,
                        MaxUvChannels = val.UvLayerCount,
                        SkinCount = val.SkinCount,
                        AnimationCount = val.AnimStackCount,
                        Errors = new List<string>(val.Errors),
                        Warnings = new List<string>(val.Warnings)
                    };
                }

                case ModelExportFormat.Usda:
                case ModelExportFormat.Usdz:
                {
                    var val = format == ModelExportFormat.Usdz
                        ? UsdFormatValidator.ValidateUsdzFile(filePath)
                        : UsdFormatValidator.ValidateUsdaFile(filePath);
                    return new BatchModelValidationInfo
                    {
                        Format = format.ToString(),
                        IsValid = val.IsValid,
                        ErrorCount = val.Errors.Count,
                        WarningCount = val.Warnings.Count,
                        MeshCount = val.MeshCount,
                        MaterialCount = val.MaterialCount,
                        TextureCount = val.TextureEntryCount,
                        Errors = new List<string>(val.Errors),
                        Warnings = new List<string>(val.Warnings)
                    };
                }

                default:
                    return new BatchModelValidationInfo
                    {
                        Format = format.ToString(),
                        IsValid = false,
                        ErrorCount = 1,
                        Errors = new List<string> { $"Unsupported model validation format '{format}'." }
                    };
            }
        }

        public static BatchModelValidationInfo? BuildModelValidationInfo(InterchangeExportReport report)
        {
            ArgumentNullException.ThrowIfNull(report);
            var sum = report.ExportedSummary;

            if (report.GltfValidation != null)
            {
                var v = report.GltfValidation;
                return new BatchModelValidationInfo
                {
                    Format = report.Format.ToString(),
                    IsValid = v.IsValid,
                    ErrorCount = v.Errors.Count,
                    WarningCount = v.Warnings.Count,
                    MeshCount = Math.Max(v.MeshCount, sum.MeshCount),
                    TriangleCount = sum.TriangleCount,
                    MaterialCount = Math.Max(v.MaterialCount, sum.MaterialCount),
                    TextureCount = Math.Max(v.TextureCount, sum.TextureCount),
                    MaxUvChannels = sum.MaxUvChannels,
                    SkinCount = v.SkinCount,
                    AnimationCount = v.AnimationCount,
                    Errors = new List<string>(v.Errors),
                    Warnings = new List<string>(v.Warnings)
                };
            }

            if (report.FbxValidation != null)
            {
                var v = report.FbxValidation;
                return new BatchModelValidationInfo
                {
                    Format = report.Format.ToString(),
                    IsValid = v.IsValid,
                    ErrorCount = v.Errors.Count,
                    WarningCount = v.Warnings.Count,
                    MeshCount = Math.Max(v.GeometryCount, sum.MeshCount),
                    TriangleCount = sum.TriangleCount,
                    MaterialCount = Math.Max(v.MaterialCount, sum.MaterialCount),
                    TextureCount = Math.Max(v.TextureCount, sum.TextureCount),
                    MaxUvChannels = Math.Max(sum.MaxUvChannels, v.UvLayerCount),
                    SkinCount = v.SkinCount,
                    AnimationCount = v.AnimStackCount,
                    Errors = new List<string>(v.Errors),
                    Warnings = new List<string>(v.Warnings)
                };
            }

            if (report.UsdValidation != null)
            {
                var v = report.UsdValidation;
                return new BatchModelValidationInfo
                {
                    Format = report.Format.ToString(),
                    IsValid = v.IsValid,
                    ErrorCount = v.Errors.Count,
                    WarningCount = v.Warnings.Count,
                    MeshCount = Math.Max(v.MeshCount, sum.MeshCount),
                    TriangleCount = sum.TriangleCount,
                    MaterialCount = Math.Max(v.MaterialCount, sum.MaterialCount),
                    TextureCount = Math.Max(v.TextureEntryCount, sum.TextureCount),
                    MaxUvChannels = sum.MaxUvChannels,
                    SkinCount = 0,
                    AnimationCount = 0,
                    Errors = new List<string>(v.Errors),
                    Warnings = new List<string>(v.Warnings)
                };
            }

            return null;
        }

        private BatchExportManifest BuildManifestSnapshot(
            ExportBuildIdentity identity,
            string optionsFingerprint,
            string inputPath,
            string fullOutputRoot,
            bool dryRun,
            ExportOutcomeStatus outcomeStatus,
            string createdUtc,
            int totalMatched,
            int exportedCount,
            int resumedSkippedCount,
            int skippedCount,
            int failedCount,
            int plannedCount,
            int collisionCount,
            int formatLossCount,
            int modelsValidatedCount,
            int modelsValidCount,
            int modelsInvalidCount,
            int companionArtifactCount,
            int checkpointCount,
            List<BatchExportManifestEntry> entries)
        {
            return new BatchExportManifest
            {
                SchemaVersion = BatchExportManifest.CurrentSchemaVersion,
                PresetName = _preset.Name,
                PresetSchemaVersion = _preset.SchemaVersion,
                OptionsFingerprint = optionsFingerprint,
                ExporterVersion = identity.DisplayVersion,
                CommitHash = identity.CommitHash,
                BuildChannel = identity.BuildChannel,
                InputPath = inputPath,
                OutputDirectory = fullOutputRoot,
                DryRun = dryRun,
                OutcomeStatus = outcomeStatus,
                CreatedUtc = createdUtc,
                UpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                Summary = new BatchExportManifestSummary
                {
                    TotalMatched = totalMatched,
                    ExportedCount = exportedCount,
                    ResumedSkippedCount = resumedSkippedCount,
                    SkippedCount = skippedCount,
                    FailedCount = failedCount,
                    PlannedCount = plannedCount,
                    CollisionCount = collisionCount,
                    FormatLossCount = formatLossCount,
                    ModelsValidatedCount = modelsValidatedCount,
                    ModelsValidCount = modelsValidCount,
                    ModelsInvalidCount = modelsInvalidCount,
                    CompanionArtifactCount = companionArtifactCount,
                    CheckpointCount = checkpointCount
                },
                Entries = entries
            };
        }

        private static void ReportProgress(
            BatchExportRequest request,
            int processedCount,
            int totalCount,
            string assetName,
            string assetType,
            BatchEntryStatus? lastStatus)
        {
            request.ProgressCallback?.Invoke(new BatchExportProgress(
                processedCount,
                totalCount,
                assetName,
                assetType,
                lastStatus));
        }

        private string ComputeSourceSha256(
            AssetHandle handle,
            Object obj,
            string sourceKey,
            byte[] reusableBuffer,
            CancellationToken cancellationToken)
        {
            try
            {
                // 1. Exact serialized object byte slice from its open SerializedFile reader (zero allocation, per-asset accuracy).
                var stream = handle.SourceFile?.reader?.BaseStream;
                if (stream != null
                    && stream.CanRead
                    && stream.CanSeek
                    && handle.ByteStart >= 0
                    && handle.ByteSize > 0
                    && handle.ByteStart + handle.ByteSize <= stream.Length)
                {
                    return BatchExportManifest.ComputeStreamSliceSha256(
                        stream,
                        handle.ByteStart,
                        handle.ByteSize,
                        reusableBuffer,
                        cancellationToken);
                }

                // 2. Cached per-physical-file SHA-256 so we never re-hash the same huge container file repeatedly.
                if (!string.IsNullOrWhiteSpace(handle.OriginalPath) && File.Exists(handle.OriginalPath))
                {
                    string fullOriginal = Path.GetFullPath(handle.OriginalPath);
                    if (!_sourceFileSha256Cache.TryGetValue(fullOriginal, out string? fileHash))
                    {
                        fileHash = BatchExportManifest.ComputeFileSha256(fullOriginal, cancellationToken);
                        _sourceFileSha256Cache[fullOriginal] = fileHash;
                    }
                    return fileHash;
                }

                // 3. Purely in-memory synthetic object fallback.
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                string meta = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{sourceKey}|{handle.Type}|{handle.Name}|{handle.ByteSize}|{handle.UnityVersion}");
                hasher.AppendData(Utf8NoBom.GetBytes(meta));
                if (obj is TextAsset ta && ta.m_Script != null && ta.m_Script.Length > 0)
                {
                    hasher.AppendData(ta.m_Script);
                }
                return Convert.ToHexStringLower(hasher.GetHashAndReset());
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return string.Empty;
            }
        }

        private List<BatchExportManifestEntry> ProcessAsset(
            AssetHandle handle,
            Object obj,
            string sourceKey,
            string sourceSha256,
            string baseName,
            ExportPathResolver resolver,
            string fullOutputRoot,
            Dictionary<(string SourceKey, string OutputRelativePath, int? SliceIndex), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            BatchExportRequest request)
        {
            TextWriter? progressWriter = request.ProgressWriter;
            switch (obj)
            {
                case Texture2D tex2d:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportTexture2D(handle, tex2d, sourceKey, sourceSha256, baseName, resolver, fullOutputRoot, previousByKey, dryRun, progressWriter, request.CancellationToken)
                    };

                case Cubemap cube:
                    return ExportTextureSlices(handle, Texture2DArrayConverter.FromCubemap(cube), sourceKey, sourceSha256, baseName, resolver, fullOutputRoot, previousByKey, dryRun, progressWriter, request.CancellationToken);

                case Texture2DArray texArray:
                    return ExportTextureSlices(handle, new Texture2DArrayConverter(texArray), sourceKey, sourceSha256, baseName, resolver, fullOutputRoot, previousByKey, dryRun, progressWriter, request.CancellationToken);

                case Sprite sprite:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportSprite(handle, sprite, sourceKey, sourceSha256, baseName, resolver, fullOutputRoot, previousByKey, dryRun, progressWriter, request.CancellationToken)
                    };

                case SpriteAtlas spriteAtlas:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportSpriteAtlas(handle, spriteAtlas, sourceKey, sourceSha256, baseName, resolver, fullOutputRoot, previousByKey, dryRun, progressWriter, request.CancellationToken)
                    };

                case TextAsset textAsset:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportTextAsset(handle, textAsset, sourceKey, sourceSha256, baseName, resolver, fullOutputRoot, previousByKey, dryRun, progressWriter, request.CancellationToken)
                    };

                case Mesh mesh:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportMesh(handle, mesh, sourceKey, sourceSha256, baseName, resolver, fullOutputRoot, previousByKey, dryRun, progressWriter, request.CancellationToken)
                    };

                case AudioClip clip:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportAudioClip(handle, clip, sourceKey, sourceSha256, baseName, resolver, fullOutputRoot, previousByKey, dryRun, progressWriter, request.CancellationToken)
                    };

                case Font font:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportFont(handle, font, sourceKey, sourceSha256, baseName, resolver, fullOutputRoot, previousByKey, dryRun, progressWriter, request.CancellationToken)
                    };

                case Shader shader:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportShader(handle, shader, sourceKey, sourceSha256, baseName, resolver, fullOutputRoot, previousByKey, dryRun, progressWriter, request.CancellationToken)
                    };

                case ComputeShader computeShader:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportComputeShader(handle, computeShader, sourceKey, sourceSha256, baseName, resolver, fullOutputRoot, previousByKey, dryRun, progressWriter, request.CancellationToken)
                    };

                case MonoBehaviour behaviour:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportMonoBehaviour(handle, behaviour, sourceKey, sourceSha256, baseName, resolver, fullOutputRoot, previousByKey, dryRun, request)
                    };

                case VideoClip video:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportVideoClip(handle, video, sourceKey, sourceSha256, baseName, resolver, fullOutputRoot, previousByKey, dryRun, progressWriter, request.CancellationToken)
                    };

                case AnimationClip animClip:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportAnimationClip(handle, animClip, sourceKey, sourceSha256, baseName, resolver, fullOutputRoot, previousByKey, dryRun, progressWriter, request.CancellationToken)
                    };

                case Animator animator:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportAnimator(handle, animator, sourceKey, sourceSha256, baseName, resolver, fullOutputRoot, previousByKey, dryRun, progressWriter, request.CancellationToken)
                    };

                case Material material:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportSingleFile(
                            handle,
                            sourceKey,
                            sourceSha256,
                            baseName,
                            ".mat",
                            sliceIndex: null,
                            resolver,
                            fullOutputRoot,
                            previousByKey,
                            dryRun,
                            progressWriter,
                            conversions: new List<string> { "Material->UnityYaml(.mat)" },
                            losses: new List<BatchFormatLoss>(),
                            writeToPath: path =>
                            {
                                if (!AssetExportHelper.ExportMaterialToFile(material, baseName, Path.GetDirectoryName(path)!, path, _preset.Format.ImageFormat))
                                {
                                    throw new InvalidDataException($"Could not export Material '{baseName}'.");
                                }
                            },
                            cancellationToken: request.CancellationToken)
                    };

                case Avatar avatar:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportSingleFile(
                            handle,
                            sourceKey,
                            sourceSha256,
                            baseName,
                            ".asset",
                            sliceIndex: null,
                            resolver,
                            fullOutputRoot,
                            previousByKey,
                            dryRun,
                            progressWriter,
                            conversions: new List<string> { "Avatar->UnityYaml(.asset)" },
                            losses: new List<BatchFormatLoss>(),
                            writeToPath: path =>
                            {
                                if (!AssetExportHelper.ExportAvatar(avatar, path))
                                {
                                    throw new InvalidDataException($"Could not export Avatar '{baseName}'.");
                                }
                            },
                            cancellationToken: request.CancellationToken)
                    };

                case AnimatorController controller:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportSingleFile(
                            handle,
                            sourceKey,
                            sourceSha256,
                            baseName,
                            ".controller",
                            sliceIndex: null,
                            resolver,
                            fullOutputRoot,
                            previousByKey,
                            dryRun,
                            progressWriter,
                            conversions: new List<string> { "AnimatorController->UnityYaml(.controller)" },
                            losses: new List<BatchFormatLoss>(),
                            writeToPath: path =>
                            {
                                if (!AssetExportHelper.ExportAnimatorController(controller, path))
                                {
                                    throw new InvalidDataException($"Could not export AnimatorController '{baseName}'.");
                                }
                            },
                            cancellationToken: request.CancellationToken)
                    };

                case AnimatorOverrideController overrideController:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportSingleFile(
                            handle,
                            sourceKey,
                            sourceSha256,
                            baseName,
                            ".overrideController",
                            sliceIndex: null,
                            resolver,
                            fullOutputRoot,
                            previousByKey,
                            dryRun,
                            progressWriter,
                            conversions: new List<string> { "AnimatorOverrideController->UnityYaml(.overrideController)" },
                            losses: new List<BatchFormatLoss>(),
                            writeToPath: path =>
                            {
                                if (!AssetExportHelper.ExportAnimatorOverrideController(overrideController, path))
                                {
                                    throw new InvalidDataException($"Could not export AnimatorOverrideController '{baseName}'.");
                                }
                            },
                            cancellationToken: request.CancellationToken)
                    };

                default:
                    return new List<BatchExportManifestEntry>
                    {
                        CreateSimpleEntry(handle, sourceKey, sourceSha256, baseName, string.Empty, BatchEntryStatus.Skipped, "UnsupportedType", $"Unsupported object runtime type '{obj.GetType().Name}'.")
                    };
            }
        }

        private BatchExportManifestEntry ExportTexture2D(
            AssetHandle handle,
            Texture2D tex2d,
            string sourceKey,
            string sourceSha256,
            string baseName,
            ExportPathResolver resolver,
            string fullOutputRoot,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter,
            CancellationToken cancellationToken)
        {
            var fmt = _preset.Format.ImageFormat;
            var conversions = new List<string> { $"Texture2D:{tex2d.m_TextureFormat}->{fmt}" };
            var losses = CollectTextureFormatLosses(tex2d.m_TextureFormat, fmt, _preset.Format.WebpLossless);

            return ExportSingleFile(
                handle,
                sourceKey,
                sourceSha256,
                baseName,
                fmt.GetFileExtension(),
                sliceIndex: null,
                resolver,
                fullOutputRoot,
                previousByKey,
                dryRun,
                progressWriter,
                conversions,
                losses,
                writeToPath: path =>
                {
                    bool isNormal = false;
                    if (_preset.Format.UnpackNormalMaps)
                    {
                        _knownNormalMaps ??= AssetExportHelper.BuildKnownNormalMapLookup(_assetsManager.assetsFileList);
                        isNormal = _knownNormalMaps.Contains(tex2d);
                    }

                    using var image = tex2d.ConvertToImage(
                        flip: true,
                        unpackNormalMap: _preset.Format.UnpackNormalMaps,
                        forceNormalMapUnpack: isNormal);
                    if (image == null)
                    {
                        string streamPath = tex2d.m_StreamData?.path ?? string.Empty;
                        string msg = string.IsNullOrEmpty(streamPath)
                            ? $"Texture2D '{baseName}' ({tex2d.m_TextureFormat}) could not be decoded."
                            : $"Texture2D '{baseName}' could not be decoded (streamed resource: {streamPath}).";
                        throw new SkipExportException(string.IsNullOrEmpty(streamPath) ? "DecodeFailed" : "MissingStreamedResource", msg);
                    }

                    EnsureParentDirectory(path);
                    using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024);
                    image.WriteToStream(stream, fmt, _preset.Format.WebpQuality, _preset.Format.WebpLossless);
                },
                cancellationToken: cancellationToken);
        }

        private List<BatchExportManifestEntry> ExportTextureSlices(
            AssetHandle handle,
            Texture2DArrayConverter converter,
            string sourceKey,
            string sourceSha256,
            string baseName,
            ExportPathResolver resolver,
            string fullOutputRoot,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter,
            CancellationToken cancellationToken)
        {
            if (converter.IsTruncated || !converter.IsFormatSupported || converter.SliceCount <= 0)
            {
                return new List<BatchExportManifestEntry>
                {
                    CreateSimpleEntry(
                        handle,
                        sourceKey,
                        sourceSha256,
                        baseName,
                        string.Empty,
                        BatchEntryStatus.Skipped,
                        failureCode: "DecodeFailed",
                        failureMessage: $"Cannot decode {handle.TypeString} '{baseName}' ({converter.Format}).")
                };
            }

            var fmt = _preset.Format.ImageFormat;
            var results = new List<BatchExportManifestEntry>(converter.SliceCount);
            for (int slice = 0; slice < converter.SliceCount; slice++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int sliceIndex = slice;
                string sliceName = converter.GetSliceName(baseName, sliceIndex);
                var conversions = new List<string> { $"{handle.TypeString}:{converter.Format}[slice {sliceIndex}]->{fmt}" };
                var losses = CollectTextureFormatLosses(converter.Format, fmt, _preset.Format.WebpLossless);

                var entry = ExportSingleFile(
                    handle,
                    sourceKey,
                    sourceSha256,
                    sliceName,
                    fmt.GetFileExtension(),
                    sliceIndex: sliceIndex,
                    resolver,
                    fullOutputRoot,
                    previousByKey,
                    dryRun,
                    progressWriter,
                    conversions,
                    losses,
                    writeToPath: path =>
                    {
                        using var image = converter.ConvertSliceToImage(sliceIndex, flip: true);
                        if (image == null)
                        {
                            throw new SkipExportException("DecodeFailed", $"Could not decode '{baseName}' slice {sliceIndex}.");
                        }

                        EnsureParentDirectory(path);
                        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024);
                        image.WriteToStream(stream, fmt, _preset.Format.WebpQuality, _preset.Format.WebpLossless);
                    },
                    cancellationToken: cancellationToken);

                results.Add(entry);
            }

            return results;
        }

        private BatchExportManifestEntry ExportSprite(
            AssetHandle handle,
            Sprite sprite,
            string sourceKey,
            string sourceSha256,
            string baseName,
            ExportPathResolver resolver,
            string fullOutputRoot,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter,
            CancellationToken cancellationToken)
        {
            var fmt = _preset.Format.ImageFormat;
            bool emitMetadata = _preset.Format.ExportSpriteAtlasMetadata;
            var conversions = new List<string> { $"Sprite->{fmt}" };
            if (emitMetadata)
            {
                conversions.Add("Sprite->StructuredMetadata");
            }

            var losses = new List<BatchFormatLoss>();
            if (!emitMetadata)
            {
                losses.Add(new BatchFormatLoss
                {
                    Code = "SpriteMetadataNotEmbedded",
                    Message = $"Raster {fmt} export does not embed Sprite pivot, border, or physics shape metadata.",
                    Severity = ExportDiagnosticSeverity.Info
                });
            }
            if (fmt == ImageFormat.Jpeg)
            {
                losses.Add(new BatchFormatLoss
                {
                    Code = "AlphaChannelDiscarded",
                    Message = "JPEG format does not support alpha transparency; Sprite alpha channel was discarded.",
                    Severity = ExportDiagnosticSeverity.Warning
                });
            }

            return ExportSingleFile(
                handle,
                sourceKey,
                sourceSha256,
                baseName,
                fmt.GetFileExtension(),
                sliceIndex: null,
                resolver,
                fullOutputRoot,
                previousByKey,
                dryRun,
                progressWriter,
                conversions,
                losses,
                writeToPath: path =>
                {
                    using var image = sprite.GetImage();
                    if (image == null)
                    {
                        throw new SkipExportException("UnreadableSprite", "Sprite texture could not be decoded or resolved.");
                    }

                    EnsureParentDirectory(path);
                    using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024);
                    image.WriteToStream(stream, fmt, _preset.Format.WebpQuality, _preset.Format.WebpLossless);
                },
                writeCompanionsAfterCommit: emitMetadata
                    ? (finalImagePath, imageSha256, companions) =>
                    {
                        var formats = GetEffectiveSpriteMetadataFormats();
                        var descriptor = SpriteAtlasStructuredExporter.ExtractSprite(sprite);
                        descriptor.ExportedImageFile = Path.GetFileName(finalImagePath);
                        descriptor.ExportedImageSha256 = imageSha256;

                        string stemPath = Path.Combine(
                            Path.GetDirectoryName(finalImagePath)!,
                            Path.GetFileNameWithoutExtension(finalImagePath));

                        if (formats.Contains(SpriteMetadataFormat.Json))
                        {
                            string jsonPath = stemPath + ".sprite.json";
                            SpriteAtlasStructuredExporter.ExportSpriteJson(descriptor, jsonPath, indented: true);
                            companions.Add(BuildCompanionArtifact(fullOutputRoot, jsonPath, "SpriteMetadataJson", cancellationToken));
                        }

                        if (formats.Contains(SpriteMetadataFormat.Csv))
                        {
                            string csvPath = stemPath + ".sprite.csv";
                            WriteAtomicText(csvPath, sw => SpriteAtlasStructuredExporter.WriteSpritesCsv(sw, new[] { descriptor }));
                            companions.Add(BuildCompanionArtifact(fullOutputRoot, csvPath, "SpriteMetadataCsv", cancellationToken));
                        }

                        if (formats.Contains(SpriteMetadataFormat.TexturePackerJson))
                        {
                            string tpPath = stemPath + ".sprite.tp.json";
                            var singleDoc = new SpriteAtlasStructuredDocument
                            {
                                SchemaVersion = 1,
                                AtlasName = descriptor.AtlasName ?? descriptor.Name,
                                PathId = descriptor.PathId,
                                SourceFile = descriptor.SourceFile,
                                PackedSpriteCount = 1,
                                RenderDataCount = 1,
                                ScaleVariants = new[] { descriptor.DownscaleMultiplier },
                                AtlasTextures = descriptor.TextureReference != null
                                    ? new[] { descriptor.TextureReference }
                                    : Array.Empty<SpriteTextureReference>(),
                                Sprites = new[] { descriptor }
                            };
                            SpriteAtlasStructuredExporter.ExportTexturePackerJsonHash(singleDoc, tpPath, indented: true);
                            companions.Add(BuildCompanionArtifact(fullOutputRoot, tpPath, "SpriteTexturePackerJson", cancellationToken));
                        }
                    }
                    : null,
                cancellationToken: cancellationToken);
        }

        private BatchExportManifestEntry ExportSpriteAtlas(
            AssetHandle handle,
            SpriteAtlas atlas,
            string sourceKey,
            string sourceSha256,
            string baseName,
            ExportPathResolver resolver,
            string fullOutputRoot,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter,
            CancellationToken cancellationToken)
        {
            var formats = GetEffectiveSpriteMetadataFormats();
            var conversions = new List<string> { "SpriteAtlas->StructuredMetadata(Json)" };
            if (formats.Contains(SpriteMetadataFormat.Csv))
            {
                conversions.Add("SpriteAtlas->Csv");
            }
            if (formats.Contains(SpriteMetadataFormat.TexturePackerJson))
            {
                conversions.Add("SpriteAtlas->TexturePackerJsonHash");
            }
            if (_preset.Format.ExportSpriteAtlasImages)
            {
                conversions.Add($"SpriteAtlas->SpriteImages({_preset.Format.ImageFormat})");
            }

            var losses = new List<BatchFormatLoss>();
            SpriteAtlasStructuredDocument? builtDoc = null;
            var exportedImagePaths = new List<string>();

            return ExportSingleFile(
                handle,
                sourceKey,
                sourceSha256,
                baseName,
                ".atlas.json",
                sliceIndex: null,
                resolver,
                fullOutputRoot,
                previousByKey,
                dryRun,
                progressWriter,
                conversions,
                losses,
                writeToPath: tempManifestPath =>
                {
                    builtDoc = SpriteAtlasStructuredExporter.ExtractAtlas(atlas);
                    EnsureParentDirectory(tempManifestPath);

                    if (_preset.Format.ExportSpriteAtlasImages && atlas.m_PackedSprites != null && atlas.m_PackedSprites.Length > 0)
                    {
                        string parentDir = Path.GetDirectoryName(tempManifestPath)!;
                        string spritesSubDir = SafePathGuard.ResolveSafePath(
                            parentDir,
                            resolver.SanitizeSegment(baseName + "_sprites", "atlas_sprites"));
                        SafePathGuard.EnsureSafeDirectory(fullOutputRoot, spritesSubDir, allowEqualToRoot: false);

                        var batchOpts = new SpriteAtlasExportOptions
                        {
                            ImageFormat = _preset.Format.ImageFormat,
                            WebpQuality = _preset.Format.WebpQuality,
                            WebpLossless = _preset.Format.WebpLossless,
                            ExportImages = true,
                            ExportManifestJson = false,
                            ExportCsv = false,
                            ExportTexturePackerJson = false,
                            ComputeImageChecksums = true
                        };

                        var batchResult = SpriteAtlasMetadataExporter.ExportSpriteAtlasBatch(atlas, spritesSubDir, batchOpts, ct: cancellationToken);
                        exportedImagePaths.AddRange(batchResult.ExportedFilePaths);

                        var byPathId = new Dictionary<long, SpriteMetadataRecord>(batchResult.Manifest.Sprites.Count);
                        for (int i = 0; i < batchResult.Manifest.Sprites.Count; i++)
                        {
                            byPathId.TryAdd(batchResult.Manifest.Sprites[i].PathId, batchResult.Manifest.Sprites[i]);
                        }

                        string subDirName = Path.GetFileName(spritesSubDir);
                        for (int i = 0; i < builtDoc.Sprites.Count; i++)
                        {
                            var desc = builtDoc.Sprites[i];
                            if (byPathId.TryGetValue(desc.PathId, out var rec) && !string.IsNullOrEmpty(rec.ExportedImageFile))
                            {
                                desc.ExportedImageFile = $"{subDirName}/{rec.ExportedImageFile}";
                                desc.ExportedImageSha256 = rec.ExportedImageSha256;
                            }
                        }

                        for (int w = 0; w < batchResult.Warnings.Count; w++)
                        {
                            losses.Add(new BatchFormatLoss
                            {
                                Code = "SpriteAtlasSpriteWarning",
                                Message = batchResult.Warnings[w],
                                Severity = ExportDiagnosticSeverity.Warning
                            });
                        }
                    }

                    using var fs = new FileStream(tempManifestPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024);
                    SpriteAtlasStructuredExporter.WriteAtlasJson(fs, builtDoc, indented: true);
                    fs.Flush();
                },
                writeCompanionsAfterCommit: (finalManifestPath, _, companions) =>
                {
                    var doc = builtDoc ?? SpriteAtlasStructuredExporter.ExtractAtlas(atlas);
                    string dir = Path.GetDirectoryName(finalManifestPath)!;
                    string stem = Path.GetFileNameWithoutExtension(finalManifestPath);
                    if (stem.EndsWith(".atlas", StringComparison.OrdinalIgnoreCase))
                    {
                        stem = stem[..^6];
                    }

                    for (int i = 0; i < exportedImagePaths.Count; i++)
                    {
                        if (File.Exists(exportedImagePaths[i]))
                        {
                            companions.Add(BuildCompanionArtifact(fullOutputRoot, exportedImagePaths[i], "SpriteAtlasImage", cancellationToken));
                        }
                    }

                    if (formats.Contains(SpriteMetadataFormat.Csv))
                    {
                        string csvPath = SafePathGuard.ResolveSafePath(dir, stem + ".atlas.csv");
                        SafePathGuard.ValidateWritableOutputPath(csvPath, fullOutputRoot);
                        SpriteAtlasStructuredExporter.ExportAtlasCsv(doc, csvPath);
                        companions.Add(BuildCompanionArtifact(fullOutputRoot, csvPath, "SpriteAtlasCsv", cancellationToken));
                    }

                    if (formats.Contains(SpriteMetadataFormat.TexturePackerJson))
                    {
                        string tpPath = SafePathGuard.ResolveSafePath(dir, stem + ".tp.json");
                        SafePathGuard.ValidateWritableOutputPath(tpPath, fullOutputRoot);
                        SpriteAtlasStructuredExporter.ExportTexturePackerJsonHash(doc, tpPath, indented: true);
                        companions.Add(BuildCompanionArtifact(fullOutputRoot, tpPath, "SpriteAtlasTexturePackerJson", cancellationToken));
                    }
                },
                cancellationToken: cancellationToken);
        }

        private BatchExportManifestEntry ExportComputeShader(
            AssetHandle handle,
            ComputeShader computeShader,
            string sourceKey,
            string sourceSha256,
            string baseName,
            ExportPathResolver resolver,
            string fullOutputRoot,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter,
            CancellationToken cancellationToken)
        {
            var conversions = new List<string> { "ComputeShader->ReconstructedHlsl(.compute)", "ComputeShader->MetadataJson" };
            var losses = new List<BatchFormatLoss>();
            ComputeShaderInspectionReport? report = null;

            return ExportSingleFile(
                handle,
                sourceKey,
                sourceSha256,
                baseName,
                ".compute",
                sliceIndex: null,
                resolver,
                fullOutputRoot,
                previousByKey,
                dryRun,
                progressWriter,
                conversions,
                losses,
                writeToPath: tempPath =>
                {
                    report = ComputeShaderInspector.TryInspect(computeShader);
                    if (!report.Success)
                    {
                        string diagSummary = report.Diagnostics.Count > 0
                            ? string.Join("; ", report.Diagnostics.Select(static d => d.Message))
                            : "unknown error";
                        losses.Add(new BatchFormatLoss
                        {
                            Code = "ComputeShaderParsePartial",
                            Message = $"ComputeShader '{baseName}' could not be fully parsed ({diagSummary}).",
                            Severity = ExportDiagnosticSeverity.Warning
                        });
                    }
                    else if (report.IsIncludeOnly)
                    {
                        losses.Add(new BatchFormatLoss
                        {
                            Code = "ComputeShaderIncludeOnly",
                            Message = $"ComputeShader '{baseName}' contains zero compiled variants.",
                            Severity = ExportDiagnosticSeverity.Info
                        });
                    }
                    else
                    {
                        losses.Add(new BatchFormatLoss
                        {
                            Code = "ComputeShaderStructuralReconstruction",
                            Message = "Reconstructed .compute file reflects kernel declarations and resource bindings; original HLSL bodies are not stored in compiled Unity bundles.",
                            Severity = ExportDiagnosticSeverity.Info
                        });
                    }

                    EnsureParentDirectory(tempPath);
                    using var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024);
                    using var sw = new StreamWriter(fs, Utf8NoBom, 64 * 1024) { NewLine = "\n" };
                    ComputeShaderExporter.WriteReconstructedComputeShader(sw, report, ComputeShaderExportOptions.Default, cancellationToken);
                    sw.Flush();
                },
                writeCompanionsAfterCommit: (finalComputePath, _, companions) =>
                {
                    var effectiveReport = report ?? ComputeShaderInspector.TryInspect(computeShader);
                    string metaPath = finalComputePath + ".metadata.json";
                    var metadataPayload = new
                    {
                        schemaVersion = 1,
                        name = effectiveReport.Name,
                        pathId = handle.PathID,
                        sourceFile = handle.SerializedFileName ?? string.Empty,
                        success = effectiveReport.Success,
                        isIncludeOnly = effectiveReport.IsIncludeOnly,
                        variantCount = effectiveReport.Variants.Count,
                        diagnostics = effectiveReport.Diagnostics.Select(static d => d.Message).ToArray(),
                        variants = effectiveReport.Variants.Select(static v => new
                        {
                            renderer = ComputeShaderInspector.GetRendererDisplayName(v.TargetRenderer),
                            targetLevel = v.TargetLevel,
                            kernelCount = v.KernelParents.Count,
                            kernels = v.KernelParents.Select(static k => k.Name).ToArray(),
                            constantBufferCount = v.ConstantBuffers.Count
                        }).ToArray()
                    };

                    WriteAtomicJson(metaPath, metadataPayload);
                    companions.Add(BuildCompanionArtifact(fullOutputRoot, metaPath, "ComputeShaderMetadataJson", cancellationToken));
                },
                cancellationToken: cancellationToken);
        }

        private BatchExportManifestEntry ExportTextAsset(
            AssetHandle handle,
            TextAsset textAsset,
            string sourceKey,
            string sourceSha256,
            string baseName,
            ExportPathResolver resolver,
            string fullOutputRoot,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter,
            CancellationToken cancellationToken)
        {
            string ext = AssetExportHelper.GetTextAssetExtension(
                baseName,
                handle.Container,
                () => textAsset.m_Script,
                _preset.Format.RestoreTextAssetExtension);
            string normalizedBaseName = AssetExportHelper.GetTextAssetBaseName(baseName, ext);

            return ExportSingleFile(
                handle,
                sourceKey,
                sourceSha256,
                normalizedBaseName,
                ext,
                sliceIndex: null,
                resolver,
                fullOutputRoot,
                previousByKey,
                dryRun,
                progressWriter,
                conversions: new List<string> { $"TextAsset->Raw({ext})" },
                losses: new List<BatchFormatLoss>(),
                writeToPath: path =>
                {
                    EnsureParentDirectory(path);
                    AssetExportHelper.WriteBytesExport(path, textAsset.m_Script ?? Array.Empty<byte>());
                },
                cancellationToken: cancellationToken);
        }

        private BatchExportManifestEntry ExportMesh(
            AssetHandle handle,
            Mesh mesh,
            string sourceKey,
            string sourceSha256,
            string baseName,
            ExportPathResolver resolver,
            string fullOutputRoot,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter,
            CancellationToken cancellationToken)
        {
            mesh.EnsureProcessed();
            if (mesh.m_VertexCount <= 0 || mesh.m_Vertices == null || mesh.m_Vertices.Length == 0)
            {
                return CreateSimpleEntry(
                    handle,
                    sourceKey,
                    sourceSha256,
                    baseName,
                    string.Empty,
                    BatchEntryStatus.Skipped,
                    failureCode: "EmptyGeometry",
                    failureMessage: $"Mesh '{baseName}' has no vertex data.");
            }

            bool useInterchangeModel = !string.IsNullOrWhiteSpace(_preset.Format.ModelProfileName)
                || _preset.Format.ModelFormat is ModelExportFormat.Usda or ModelExportFormat.Usdz;

            if (useInterchangeModel)
            {
                var profile = ResolveEffectiveModelProfile();
                return ExportInterchangeModel(
                    handle,
                    () => BuildImportedFromSingleMesh(mesh, baseName),
                    profile,
                    sourceKey,
                    sourceSha256,
                    baseName,
                    "Mesh",
                    resolver,
                    fullOutputRoot,
                    previousByKey,
                    dryRun,
                    progressWriter,
                    cancellationToken);
            }

            var losses = new List<BatchFormatLoss>();
            if (mesh.m_Skin != null && mesh.m_Skin.Length > 0)
            {
                losses.Add(new BatchFormatLoss
                {
                    Code = "ObjLosesSkinning",
                    Message = "Wavefront OBJ does not support skeletal bone weights or bind poses.",
                    Severity = ExportDiagnosticSeverity.Warning
                });
            }

            if (mesh.m_Shapes?.channels != null && mesh.m_Shapes.channels.Length > 0)
            {
                losses.Add(new BatchFormatLoss
                {
                    Code = "ObjLosesBlendShapes",
                    Message = $"Wavefront OBJ does not preserve {mesh.m_Shapes.channels.Length} blend shape channel(s).",
                    Severity = ExportDiagnosticSeverity.Warning
                });
            }

            return ExportSingleFile(
                handle,
                sourceKey,
                sourceSha256,
                baseName,
                ".obj",
                sliceIndex: null,
                resolver,
                fullOutputRoot,
                previousByKey,
                dryRun,
                progressWriter,
                conversions: new List<string> { "Mesh->Obj" },
                losses: losses,
                writeToPath: path =>
                {
                    EnsureParentDirectory(path);
                    if (!AssetExportHelper.ExportMeshToObj(mesh, path))
                    {
                        throw new SkipExportException("EmptyGeometry", $"Mesh '{baseName}' produced no writable OBJ geometry.");
                    }
                },
                cancellationToken: cancellationToken);
        }

        private BatchExportManifestEntry ExportAudioClip(
            AssetHandle handle,
            AudioClip clip,
            string sourceKey,
            string sourceSha256,
            string baseName,
            ExportPathResolver resolver,
            string fullOutputRoot,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter,
            CancellationToken cancellationToken)
        {
            byte[]? headerOrData;
            try
            {
                if (dryRun)
                {
                    var header = new byte[checked((int)Math.Min(28, clip.m_AudioData.Size))];
                    clip.m_AudioData.ReadSegment(0, header, 0, header.Length);
                    headerOrData = header;
                }
                else
                {
                    headerOrData = clip.m_AudioData.GetData();
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or EndOfStreamException)
            {
                string resSrc = clip.m_Source ?? string.Empty;
                return CreateSimpleEntry(
                    handle,
                    sourceKey,
                    sourceSha256,
                    baseName,
                    string.Empty,
                    BatchEntryStatus.Skipped,
                    failureCode: string.IsNullOrEmpty(resSrc) ? "EmptyAsset" : "MissingStreamedResource",
                    failureMessage: string.IsNullOrEmpty(resSrc)
                        ? $"AudioClip payload could not be read: {ex.Message}"
                        : $"AudioClip external resource could not be loaded ({resSrc}): {ex.Message}");
            }

            if (headerOrData == null || headerOrData.Length == 0)
            {
                string resSrc = clip.m_Source ?? string.Empty;
                return CreateSimpleEntry(
                    handle,
                    sourceKey,
                    sourceSha256,
                    baseName,
                    string.Empty,
                    BatchEntryStatus.Skipped,
                    failureCode: string.IsNullOrEmpty(resSrc) ? "EmptyAsset" : "MissingStreamedResource",
                    failureMessage: string.IsNullOrEmpty(resSrc)
                        ? "AudioClip contains no audio payload."
                        : $"AudioClip external resource could not be loaded: {resSrc}");
            }

            string ext = AssetExportHelper.GetAudioExportExtension(clip, headerOrData, _preset.Format.AudioExportMode);
            var conversions = new List<string> { $"AudioClip({_preset.Format.AudioExportMode})->{ext}" };
            var losses = new List<BatchFormatLoss>();
            if (string.Equals(ext, ".fsb", StringComparison.OrdinalIgnoreCase))
            {
                losses.Add(new BatchFormatLoss
                {
                    Code = "Fsb5RawContainerPreserved",
                    Message = "AudioClip exported as raw FSB5 container without decoding to PCM/OGG.",
                    Severity = ExportDiagnosticSeverity.Info
                });
            }

            return ExportSingleFile(
                handle,
                sourceKey,
                sourceSha256,
                baseName,
                ext,
                sliceIndex: null,
                resolver,
                fullOutputRoot,
                previousByKey,
                dryRun,
                progressWriter,
                conversions,
                losses,
                writeToPath: path =>
                {
                    var prepared = AssetExportHelper.PrepareAudioExport(clip, headerOrData, _preset.Format.AudioExportMode,
                        cancellationToken: cancellationToken);
                    EnsureParentDirectory(path);
                    AssetExportHelper.WriteBytesExport(path, prepared.Data);
                },
                cancellationToken: cancellationToken);
        }

        private BatchExportManifestEntry ExportFont(
            AssetHandle handle,
            Font font,
            string sourceKey,
            string sourceSha256,
            string baseName,
            ExportPathResolver resolver,
            string fullOutputRoot,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter,
            CancellationToken cancellationToken)
        {
            if (font.m_FontData == null || font.m_FontData.Length == 0)
            {
                return CreateSimpleEntry(
                    handle,
                    sourceKey,
                    sourceSha256,
                    baseName,
                    string.Empty,
                    BatchEntryStatus.Skipped,
                    failureCode: "EmptyAsset",
                    failureMessage: "Font has no embedded font data.");
            }

            string ext = AssetExportHelper.GetFontExtension(font);
            return ExportSingleFile(
                handle,
                sourceKey,
                sourceSha256,
                baseName,
                ext,
                sliceIndex: null,
                resolver,
                fullOutputRoot,
                previousByKey,
                dryRun,
                progressWriter,
                conversions: new List<string> { $"Font->Raw({ext})" },
                losses: new List<BatchFormatLoss>(),
                writeToPath: path =>
                {
                    EnsureParentDirectory(path);
                    AssetExportHelper.WriteBytesExport(path, font.m_FontData);
                },
                cancellationToken: cancellationToken);
        }

        private BatchExportManifestEntry ExportShader(
            AssetHandle handle,
            Shader shader,
            string sourceKey,
            string sourceSha256,
            string baseName,
            ExportPathResolver resolver,
            string fullOutputRoot,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter,
            CancellationToken cancellationToken)
        {
            return ExportSingleFile(
                handle,
                sourceKey,
                sourceSha256,
                baseName,
                ".shader",
                sliceIndex: null,
                resolver,
                fullOutputRoot,
                previousByKey,
                dryRun,
                progressWriter,
                conversions: new List<string> { "Shader->ShaderLab(.shader)" },
                losses: new List<BatchFormatLoss>(),
                writeToPath: path =>
                {
                    EnsureParentDirectory(path);
                    AssetExportHelper.ExportShaderToFile(shader, path);
                },
                cancellationToken: cancellationToken);
        }

        private BatchExportManifestEntry ExportMonoBehaviour(
            AssetHandle handle,
            MonoBehaviour behaviour,
            string sourceKey,
            string sourceSha256,
            string baseName,
            ExportPathResolver resolver,
            string fullOutputRoot,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            BatchExportRequest request)
        {
            CancellationToken cancellationToken = request.CancellationToken;
            cancellationToken.ThrowIfCancellationRequested();
            TextWriter? progressWriter = request.ProgressWriter;
            if (dryRun)
            {
                return ExportSingleFile(
                    handle,
                    sourceKey,
                    sourceSha256,
                    baseName,
                    ".json",
                    sliceIndex: null,
                    resolver,
                    fullOutputRoot,
                    previousByKey,
                    dryRun: true,
                    progressWriter,
                    conversions: new List<string> { "MonoBehaviour->Json" },
                    losses: new List<BatchFormatLoss>(),
                    writeToPath: _ => { },
                    cancellationToken: cancellationToken);
            }

            var loader = GetAssemblyLoader();
            var data = behaviour.ToType();
            if (data == null && loader != null)
            {
                data = behaviour.ToType(behaviour.ConvertToTypeTree(loader));
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (data != null)
            {
                var policy = _assetsManager.MemoryBudget?.Policy ?? MemoryBudgetPolicy.Default;
                long maxExpansionBytes = policy.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Export);
                return ExportSingleFile(
                    handle,
                    sourceKey,
                    sourceSha256,
                    baseName,
                    ".json",
                    sliceIndex: null,
                    resolver,
                    fullOutputRoot,
                    previousByKey,
                    dryRun: false,
                    progressWriter,
                    conversions: new List<string> { "MonoBehaviour->Json" },
                    losses: new List<BatchFormatLoss>(),
                    writeToPath: path =>
                    {
                        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024);
                        TypeTreeJsonWriter.Write(stream, data, cancellationToken, maxExpansionBytes);
                    },
                    cancellationToken: cancellationToken);
            }

            return CreateSimpleEntry(
                handle,
                sourceKey,
                sourceSha256,
                baseName,
                string.Empty,
                BatchEntryStatus.Skipped,
                failureCode: loader == null ? "MissingAssembly" : "MissingTypeTree",
                failureMessage: loader == null
                    ? "MonoBehaviour has no TypeTree and no assemblies directory was configured."
                    : "MonoBehaviour has no TypeTree and its script was not found in the configured assemblies.");
        }

        private BatchExportManifestEntry ExportVideoClip(
            AssetHandle handle,
            VideoClip video,
            string sourceKey,
            string sourceSha256,
            string baseName,
            ExportPathResolver resolver,
            string fullOutputRoot,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter,
            CancellationToken cancellationToken)
        {
            if (video.m_ExternalResources.m_Size <= 0)
            {
                string extSrc = video.m_ExternalResources?.m_Source ?? string.Empty;
                return CreateSimpleEntry(
                    handle,
                    sourceKey,
                    sourceSha256,
                    baseName,
                    string.Empty,
                    BatchEntryStatus.Skipped,
                    failureCode: "MissingStreamedResource",
                    failureMessage: string.IsNullOrEmpty(extSrc)
                        ? "VideoClip has no embedded or streamed media data."
                        : $"VideoClip external resource is empty or missing: {extSrc}");
            }

            string ext = AssetExportHelper.SanitizeExtension(Path.GetExtension(video.m_OriginalPath), ".mp4");
            return ExportSingleFile(
                handle,
                sourceKey,
                sourceSha256,
                baseName,
                ext,
                sliceIndex: null,
                resolver,
                fullOutputRoot,
                previousByKey,
                dryRun,
                progressWriter,
                conversions: new List<string> { $"VideoClip->Raw({ext})" },
                losses: new List<BatchFormatLoss>(),
                writeToPath: path =>
                {
                    EnsureParentDirectory(path);
                    video.m_VideoData.WriteData(path);
                },
                cancellationToken: cancellationToken);
        }

        private BatchExportManifestEntry ExportAnimationClip(
            AssetHandle handle,
            AnimationClip animationClip,
            string sourceKey,
            string sourceSha256,
            string baseName,
            ExportPathResolver resolver,
            string fullOutputRoot,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter,
            CancellationToken cancellationToken)
        {
            return ExportSingleFile(
                handle,
                sourceKey,
                sourceSha256,
                baseName,
                ".anim",
                sliceIndex: null,
                resolver,
                fullOutputRoot,
                previousByKey,
                dryRun,
                progressWriter,
                conversions: new List<string> { "AnimationClip->UnityYaml(.anim)" },
                losses: new List<BatchFormatLoss>(),
                writeToPath: path =>
                {
                    EnsureAnimationMaps();
                    EnsureParentDirectory(path);
                    if (!AssetExportHelper.ExportAnimationClipToFile(animationClip, path, _bonePathHash!, _morphChannelNames!))
                    {
                        throw new InvalidDataException($"Could not export AnimationClip '{baseName}'.");
                    }
                },
                cancellationToken: cancellationToken);
        }

        private BatchExportManifestEntry ExportAnimator(
            AssetHandle handle,
            Animator animator,
            string sourceKey,
            string sourceSha256,
            string baseName,
            ExportPathResolver resolver,
            string fullOutputRoot,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter,
            CancellationToken cancellationToken)
        {
            var profile = ResolveEffectiveModelProfile();
            return ExportInterchangeModel(
                handle,
                () => new ModelConverter(animator, _preset.Format.ImageFormat),
                profile,
                sourceKey,
                sourceSha256,
                baseName,
                "Animator",
                resolver,
                fullOutputRoot,
                previousByKey,
                dryRun,
                progressWriter,
                cancellationToken);
        }

        private BatchExportManifestEntry ExportInterchangeModel(
            AssetHandle handle,
            Func<IImported> buildImported,
            ModelExportProfile profile,
            string sourceKey,
            string sourceSha256,
            string baseName,
            string sourceKindLabel,
            ExportPathResolver resolver,
            string fullOutputRoot,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter,
            CancellationToken cancellationToken)
        {
            string ext = ModelExporter.GetModelFileExtension(profile.Format);
            var conversions = new List<string> { $"{sourceKindLabel}->{profile.Format}({profile.Name})" };
            var losses = new List<BatchFormatLoss>();

            var resolved = resolver.Resolve(handle, baseName, ext);
            if (resolved.SkippedDueToCollision || resolved.FailedDueToCollision)
            {
                return BuildCollisionEntry(handle, sourceKey, sourceSha256, baseName, null, resolved);
            }

            if (TryVerifyResumableEntry(
                    sourceKey,
                    sourceSha256,
                    resolved.RelativePosixPath,
                    resolved.FullPath,
                    fullOutputRoot,
                    sliceIndex: null,
                    previousByKey,
                    out var validPrevious,
                    cancellationToken))
            {
                progressWriter?.WriteLine($"[resume-skip] {handle.Type} {handle.PathID} -> {resolved.RelativePosixPath}");
                return BuildResumedEntry(handle, sourceKey, sourceSha256, baseName, null, resolved, validPrevious);
            }

            if (dryRun)
            {
                progressWriter?.WriteLine($"[dry-run] {handle.Type} {handle.PathID} -> {resolved.RelativePosixPath}");
                return BuildPlannedEntry(handle, sourceKey, sourceSha256, baseName, null, resolved, conversions, losses);
            }

            if (TryHandleExistingOverwritePolicy(handle, sourceKey, sourceSha256, baseName, null, resolved, out var existingEntry, cancellationToken))
            {
                return existingEntry!;
            }

            EnsureParentDirectory(resolved.FullPath);
            string targetDir = Path.GetDirectoryName(resolved.FullPath)!;
            string finalFileName = Path.GetFileName(resolved.FullPath);
            string stagingDir = Path.Combine(targetDir, ".as-stage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stagingDir);

            try
            {
                string stagedModelPath = Path.Combine(stagingDir, finalFileName);
                var imported = buildImported();
                cancellationToken.ThrowIfCancellationRequested();

                var report = ModelInterchangeExporter.Export(imported, stagedModelPath, profile);
                cancellationToken.ThrowIfCancellationRequested();

                for (int i = 0; i < report.Losses.Count; i++)
                {
                    var loss = report.Losses[i];
                    losses.Add(new BatchFormatLoss
                    {
                        Code = string.IsNullOrWhiteSpace(loss.FormatLimit) ? loss.Category.ToString() : loss.FormatLimit!,
                        Message = loss.Message,
                        Severity = loss.Severity switch
                        {
                            InterchangeLossSeverity.Info => ExportDiagnosticSeverity.Info,
                            InterchangeLossSeverity.Warning => ExportDiagnosticSeverity.Warning,
                            _ => ExportDiagnosticSeverity.Warning
                        }
                    });
                }

                BatchModelValidationInfo? validationInfo = profile.ValidateOutput
                    ? BuildModelValidationInfo(report)
                    : null;

                string primarySha256 = BatchExportManifest.ComputeFileSha256(stagedModelPath, cancellationToken);
                long primaryBytes = new FileInfo(stagedModelPath).Length;

                // Commit primary file and any sibling files (e.g. .bin or textures/ for split .gltf / .usda) atomically.
                var companions = new List<BatchCompanionArtifact>();
                File.Move(stagedModelPath, resolved.FullPath, overwrite: true);

                foreach (var stagedSidecar in Directory.EnumerateFiles(stagingDir, "*", SearchOption.AllDirectories))
                {
                    string relFromStage = Path.GetRelativePath(stagingDir, stagedSidecar);
                    string destPath = SafePathGuard.ResolveSafePath(targetDir, relFromStage, allowMixedSeparators: false, validateNoReparsePointEscape: true);
                    SafePathGuard.ValidateWritableOutputPath(destPath, fullOutputRoot);
                    EnsureParentDirectory(destPath, fullOutputRoot);
                    File.Move(stagedSidecar, destPath, overwrite: true);
                    companions.Add(BuildCompanionArtifact(fullOutputRoot, destPath, "ModelCompanion", cancellationToken));
                }

                bool validationFailed = validationInfo != null && !validationInfo.IsValid;
                if (validationFailed && _preset.Execution.FailOnModelValidationError)
                {
                    return new BatchExportManifestEntry
                    {
                        SourceKey = sourceKey,
                        SerializedFileName = handle.SerializedFileName ?? string.Empty,
                        OriginalPath = handle.OriginalPath ?? string.Empty,
                        PathId = handle.PathID,
                        AssetType = handle.Type.ToString(),
                        AssetName = baseName,
                        Container = handle.Container ?? string.Empty,
                        UnityVersion = handle.UnityVersion ?? string.Empty,
                        SourceByteSize = handle.ByteSize,
                        SourceSha256 = sourceSha256,
                        OutputRelativePath = resolved.RelativePosixPath,
                        Status = BatchEntryStatus.Failed,
                        Sha256 = primarySha256,
                        OutputByteSize = primaryBytes,
                        AppliedConversions = conversions,
                        FormatLosses = losses,
                        ModelValidation = validationInfo,
                        CompanionArtifacts = companions.Count > 0 ? companions : null,
                        CollisionResolvedFrom = resolved.HadCollision ? resolved.CollisionOriginalRelativePath : null,
                        FailureCode = "ModelValidationFailed",
                        FailureMessage = string.Join("; ", validationInfo!.Errors)
                    };
                }

                progressWriter?.WriteLine($"Exported: {resolved.RelativePosixPath}");

                return new BatchExportManifestEntry
                {
                    SourceKey = sourceKey,
                    SerializedFileName = handle.SerializedFileName ?? string.Empty,
                    OriginalPath = handle.OriginalPath ?? string.Empty,
                    PathId = handle.PathID,
                    AssetType = handle.Type.ToString(),
                    AssetName = baseName,
                    Container = handle.Container ?? string.Empty,
                    UnityVersion = handle.UnityVersion ?? string.Empty,
                    SourceByteSize = handle.ByteSize,
                    SourceSha256 = sourceSha256,
                    OutputRelativePath = resolved.RelativePosixPath,
                    Status = BatchEntryStatus.Exported,
                    Sha256 = primarySha256,
                    OutputByteSize = primaryBytes,
                    AppliedConversions = conversions,
                    FormatLosses = losses,
                    ModelValidation = validationInfo,
                    CompanionArtifacts = companions.Count > 0 ? companions : null,
                    CollisionResolvedFrom = resolved.HadCollision ? resolved.CollisionOriginalRelativePath : null
                };
            }
            finally
            {
                TryDeleteDirectory(stagingDir);
            }
        }

        private ModelExportProfile ResolveEffectiveModelProfile()
        {
            ModelExportProfile? baseProfile = null;
            if (!string.IsNullOrWhiteSpace(_preset.Format.ModelProfileName))
            {
                ModelExportProfile.TryGetByName(_preset.Format.ModelProfileName, out baseProfile);
            }

            var targetFormat = _preset.Format.ModelFormat;
            bool validate = _preset.Format.ValidateModels;
            var usdOpts = _preset.Format.UsdOptions?.ToUsdExportOptions();

            if (baseProfile != null && baseProfile.Format == targetFormat)
            {
                return new ModelExportProfile
                {
                    Name = baseProfile.Name,
                    Workflow = baseProfile.Workflow,
                    Format = baseProfile.Format,
                    FbxAscii = baseProfile.FbxAscii,
                    FbxVersionIndex = baseProfile.FbxVersionIndex,
                    CoordinateConvention = baseProfile.CoordinateConvention,
                    ScaleFactor = baseProfile.ScaleFactor,
                    IncludeSkins = baseProfile.IncludeSkins,
                    IncludeAnimations = baseProfile.IncludeAnimations,
                    IncludeBlendShapes = baseProfile.IncludeBlendShapes,
                    IncludeVertexColors = baseProfile.IncludeVertexColors,
                    IncludeTangents = baseProfile.IncludeTangents,
                    MaxUvChannels = baseProfile.MaxUvChannels,
                    CombineMeshes = baseProfile.CombineMeshes,
                    EnableInstancing = baseProfile.EnableInstancing,
                    CastToBone = baseProfile.CastToBone,
                    BoneSize = baseProfile.BoneSize,
                    AnimationSampling = baseProfile.AnimationSampling,
                    DependencyScope = baseProfile.DependencyScope,
                    WriteCompanionReport = false,
                    ValidateOutput = validate && (_preset.Format.UsdOptions?.ValidateOutput ?? true),
                    UsdOptions = usdOpts ?? baseProfile.UsdOptions
                };
            }

            return targetFormat switch
            {
                ModelExportFormat.Glb => new ModelExportProfile
                {
                    Name = baseProfile?.Name ?? ModelExportProfile.GameEngineGodot.Name,
                    Workflow = ModelWorkflowKind.GameEngine,
                    Format = ModelExportFormat.Glb,
                    CoordinateConvention = ExportCoordinateConvention.GltfRightHandedYUpMeters,
                    ValidateOutput = validate
                },
                ModelExportFormat.Gltf => new ModelExportProfile
                {
                    Name = baseProfile?.Name ?? ModelExportProfile.VisualizationWebGltf.Name,
                    Workflow = ModelWorkflowKind.Visualization,
                    Format = ModelExportFormat.Gltf,
                    CoordinateConvention = ExportCoordinateConvention.GltfRightHandedYUpMeters,
                    ValidateOutput = validate
                },
                ModelExportFormat.Usda => new ModelExportProfile
                {
                    Name = baseProfile?.Name ?? ModelExportProfile.VisualizationUsda.Name,
                    Workflow = ModelWorkflowKind.Visualization,
                    Format = ModelExportFormat.Usda,
                    CoordinateConvention = (usdOpts?.UpAxis == UpAxisKind.ZUp)
                        ? ExportCoordinateConvention.FbxRightHandedZUpMeters
                        : ExportCoordinateConvention.GltfRightHandedYUpMeters,
                    IncludeSkins = false,
                    IncludeAnimations = false,
                    IncludeBlendShapes = false,
                    IncludeTangents = false,
                    ValidateOutput = validate && (_preset.Format.UsdOptions?.ValidateOutput ?? true),
                    UsdOptions = usdOpts ?? ModelExportProfile.VisualizationUsda.UsdOptions
                },
                ModelExportFormat.Usdz => new ModelExportProfile
                {
                    Name = baseProfile?.Name ?? ModelExportProfile.VisualizationUsdz.Name,
                    Workflow = ModelWorkflowKind.Visualization,
                    Format = ModelExportFormat.Usdz,
                    CoordinateConvention = (usdOpts?.UpAxis == UpAxisKind.ZUp)
                        ? ExportCoordinateConvention.FbxRightHandedZUpMeters
                        : ExportCoordinateConvention.GltfRightHandedYUpMeters,
                    IncludeSkins = false,
                    IncludeAnimations = false,
                    IncludeBlendShapes = false,
                    IncludeTangents = false,
                    ValidateOutput = validate && (_preset.Format.UsdOptions?.ValidateOutput ?? true),
                    UsdOptions = usdOpts ?? ModelExportProfile.VisualizationUsdz.UsdOptions
                },
                _ => new ModelExportProfile
                {
                    Name = baseProfile?.Name ?? ModelExportProfile.ModelingMaya.Name,
                    Workflow = ModelWorkflowKind.Modeling,
                    Format = ModelExportFormat.Fbx,
                    FbxAscii = false,
                    FbxVersionIndex = 4,
                    CoordinateConvention = ExportCoordinateConvention.FbxRightHandedYUpCentimeters,
                    ValidateOutput = validate
                }
            };
        }

        private static IImported BuildImportedFromSingleMesh(Mesh mesh, string baseName)
        {
            mesh.EnsureProcessed();
            int vertexCount = mesh.m_VertexCount;
            var root = new ImportedFrame { Name = "SceneRoot", LocalPosition = Vector3.Zero, LocalRotation = Vector3.Zero, LocalScale = Vector3.One };
            var meshFrame = new ImportedFrame { Name = baseName, LocalPosition = Vector3.Zero, LocalRotation = Vector3.Zero, LocalScale = Vector3.One };
            root.AddChild(meshFrame);

            int posStride = mesh.m_Vertices != null && vertexCount > 0 ? mesh.m_Vertices.Length / vertexCount : 3;
            if (posStride < 3) posStride = 3;

            var positions = new float[vertexCount * 3];
            for (int i = 0; i < vertexCount; i++)
            {
                int src = i * posStride;
                int dst = i * 3;
                // Unity LH -> canonical RH Y-up via X reflection.
                positions[dst] = -mesh.m_Vertices![src];
                positions[dst + 1] = mesh.m_Vertices[src + 1];
                positions[dst + 2] = mesh.m_Vertices[src + 2];
            }

            float[]? normals = null;
            bool hasNormal = mesh.m_Normals != null && mesh.m_Normals.Length >= vertexCount * 3;
            if (hasNormal)
            {
                int nStride = mesh.m_Normals!.Length / vertexCount;
                if (nStride < 3) nStride = 3;
                normals = new float[vertexCount * 3];
                for (int i = 0; i < vertexCount; i++)
                {
                    int src = i * nStride;
                    int dst = i * 3;
                    normals[dst] = -mesh.m_Normals[src];
                    normals[dst + 1] = mesh.m_Normals[src + 1];
                    normals[dst + 2] = mesh.m_Normals[src + 2];
                }
            }

            float[]? tangents = null;
            bool hasTangent = mesh.m_Tangents != null && mesh.m_Tangents.Length >= vertexCount * 4;
            if (hasTangent)
            {
                tangents = new float[vertexCount * 4];
                for (int i = 0; i < vertexCount; i++)
                {
                    int o = i * 4;
                    tangents[o] = -mesh.m_Tangents![o];
                    tangents[o + 1] = mesh.m_Tangents[o + 1];
                    tangents[o + 2] = mesh.m_Tangents[o + 2];
                    tangents[o + 3] = -mesh.m_Tangents[o + 3];
                }
            }

            float[]? colors = null;
            bool hasColor = mesh.m_Colors != null && mesh.m_Colors.Length >= vertexCount * 4;
            if (hasColor)
            {
                colors = new float[vertexCount * 4];
                Array.Copy(mesh.m_Colors!, colors, vertexCount * 4);
            }

            float[]?[] rawUvs =
            {
                mesh.m_UV0, mesh.m_UV1, mesh.m_UV2, mesh.m_UV3,
                mesh.m_UV4, mesh.m_UV5, mesh.m_UV6, mesh.m_UV7
            };
            var hasUv = new bool[8];
            var flatUvs = new float[]?[8];
            for (int u = 0; u < 8; u++)
            {
                var srcUv = rawUvs[u];
                if (srcUv != null && srcUv.Length >= vertexCount * 2)
                {
                    int uvStride = srcUv.Length / vertexCount;
                    if (uvStride < 2) uvStride = 2;
                    var dstUv = new float[vertexCount * 2];
                    for (int i = 0; i < vertexCount; i++)
                    {
                        dstUv[i * 2] = srcUv[i * uvStride];
                        dstUv[i * 2 + 1] = srcUv[i * uvStride + 1];
                    }
                    hasUv[u] = true;
                    flatUvs[u] = dstUv;
                }
            }

            var indices = new List<int>(mesh.m_Indices?.Count ?? 0);
            var flatSubmeshes = new List<ImportedFlatSubmesh>();
            if (mesh.m_SubMeshes != null && mesh.m_SubMeshes.Length > 0 && mesh.m_Indices != null)
            {
                int indexCursor = 0;
                for (int s = 0; s < mesh.m_SubMeshes.Length; s++)
                {
                    var sub = mesh.m_SubMeshes[s];
                    int count = (int)sub.indexCount;
                    if (sub.topology != GfxPrimitiveType.Triangles || count < 3)
                    {
                        indexCursor += count;
                        continue;
                    }

                    int startOut = indices.Count;
                    int end = Math.Min(indexCursor + count, mesh.m_Indices.Count);
                    for (int idx = indexCursor; idx + 2 < end; idx += 3)
                    {
                        int i0 = (int)mesh.m_Indices[idx];
                        int i1 = (int)mesh.m_Indices[idx + 1];
                        int i2 = (int)mesh.m_Indices[idx + 2];
                        if ((uint)i0 < (uint)vertexCount && (uint)i1 < (uint)vertexCount && (uint)i2 < (uint)vertexCount)
                        {
                            // Flip winding order for X-reflection handedness conversion.
                            indices.Add(i0);
                            indices.Add(i2);
                            indices.Add(i1);
                        }
                    }

                    int emittedCount = indices.Count - startOut;
                    if (emittedCount > 0)
                    {
                        flatSubmeshes.Add(new ImportedFlatSubmesh
                        {
                            Material = "DefaultMaterial",
                            BaseVertex = 0,
                            IndexOffset = startOut,
                            IndexCount = emittedCount
                        });
                    }
                    indexCursor += count;
                }
            }
            else if (mesh.m_Indices != null && mesh.m_Indices.Count >= 3)
            {
                for (int idx = 0; idx + 2 < mesh.m_Indices.Count; idx += 3)
                {
                    int i0 = (int)mesh.m_Indices[idx];
                    int i1 = (int)mesh.m_Indices[idx + 1];
                    int i2 = (int)mesh.m_Indices[idx + 2];
                    if ((uint)i0 < (uint)vertexCount && (uint)i1 < (uint)vertexCount && (uint)i2 < (uint)vertexCount)
                    {
                        indices.Add(i0);
                        indices.Add(i2);
                        indices.Add(i1);
                    }
                }
                if (indices.Count > 0)
                {
                    flatSubmeshes.Add(new ImportedFlatSubmesh
                    {
                        Material = "DefaultMaterial",
                        BaseVertex = 0,
                        IndexOffset = 0,
                        IndexCount = indices.Count
                    });
                }
            }

            var impMesh = new ImportedMesh
            {
                Path = meshFrame.Path,
                SourceMeshName = baseName,
                GeometryKey = $"mesh_{mesh.m_PathID}",
                TargetFrame = meshFrame,
                hasNormal = hasNormal,
                hasTangent = hasTangent,
                hasColor = hasColor,
                hasUV = hasUv
            };
            impMesh.SetFlatData(new ImportedFlatMeshData
            {
                VertexCount = vertexCount,
                Positions = positions,
                Normals = normals,
                Tangents = tangents,
                Colors = colors,
                Uvs = flatUvs,
                Indices = indices.ToArray(),
                Submeshes = flatSubmeshes.ToArray()
            });

            return new SingleMeshImported
            {
                RootFrame = root,
                MeshList = new List<ImportedMesh> { impMesh },
                MaterialList = new List<ImportedMaterial>
                {
                    new() { Name = "DefaultMaterial", Diffuse = new Color(0.8f, 0.8f, 0.8f, 1f), Roughness = 0.5f, Metallic = 0f }
                }
            };
        }

        private sealed class SingleMeshImported : IImported
        {
            public ImportedFrame RootFrame { get; set; } = new();
            public List<ImportedMesh> MeshList { get; set; } = new();
            public List<ImportedMaterial> MaterialList { get; set; } = new();
            public List<ImportedTexture> TextureList { get; set; } = new();
            public List<ImportedKeyframedAnimation> AnimationList { get; set; } = new();
            public List<ImportedMorph> MorphList { get; set; } = new();
            public List<ImportedCamera> CameraList { get; set; } = new();
            public List<ImportedLight> LightList { get; set; } = new();
        }

        private BatchExportManifestEntry ExportSingleFile(
            AssetHandle handle,
            string sourceKey,
            string sourceSha256,
            string baseName,
            string extension,
            int? sliceIndex,
            ExportPathResolver resolver,
            string fullOutputRoot,
            Dictionary<(string SourceKey, string OutputRelativePath, int? SliceIndex), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter,
            List<string> conversions,
            List<BatchFormatLoss> losses,
            Action<string> writeToPath,
            Action<string, string, List<BatchCompanionArtifact>>? writeCompanionsAfterCommit = null,
            CancellationToken cancellationToken = default)
        {
            var resolved = resolver.Resolve(handle, baseName, extension);

            if (resolved.SkippedDueToCollision || resolved.FailedDueToCollision)
            {
                return BuildCollisionEntry(handle, sourceKey, sourceSha256, baseName, sliceIndex, resolved);
            }

            // Check resume eligibility BEFORE touching disk.
            if (TryVerifyResumableEntry(
                    sourceKey,
                    sourceSha256,
                    resolved.RelativePosixPath,
                    resolved.FullPath,
                    fullOutputRoot,
                    sliceIndex,
                    previousByKey,
                    out var validPrevious,
                    cancellationToken))
            {
                progressWriter?.WriteLine($"[resume-skip] {handle.Type} {handle.PathID} -> {resolved.RelativePosixPath}");
                return BuildResumedEntry(handle, sourceKey, sourceSha256, baseName, sliceIndex, resolved, validPrevious);
            }

            if (dryRun)
            {
                progressWriter?.WriteLine($"[dry-run] {handle.Type} {handle.PathID} -> {resolved.RelativePosixPath}");
                return BuildPlannedEntry(handle, sourceKey, sourceSha256, baseName, sliceIndex, resolved, conversions, losses);
            }

            if (TryHandleExistingOverwritePolicy(handle, sourceKey, sourceSha256, baseName, sliceIndex, resolved, out var existingEntry, cancellationToken))
            {
                return existingEntry!;
            }

            string tempPath = resolved.FullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string sha256;
            long byteLength;
            var companions = new List<BatchCompanionArtifact>();
            try
            {
                EnsureParentDirectory(resolved.FullPath);
                writeToPath(tempPath);
                cancellationToken.ThrowIfCancellationRequested();
                sha256 = BatchExportManifest.ComputeFileSha256(tempPath, cancellationToken);
                byteLength = new FileInfo(tempPath).Length;
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(tempPath, resolved.FullPath, overwrite: true);
                writeCompanionsAfterCommit?.Invoke(resolved.FullPath, sha256, companions);
            }
            catch (SkipExportException skipEx)
            {
                TryDeleteFile(tempPath);
                return new BatchExportManifestEntry
                {
                    SourceKey = sourceKey,
                    SerializedFileName = handle.SerializedFileName ?? string.Empty,
                    OriginalPath = handle.OriginalPath ?? string.Empty,
                    PathId = handle.PathID,
                    SliceIndex = sliceIndex,
                    AssetType = handle.Type.ToString(),
                    AssetName = baseName,
                    Container = handle.Container ?? string.Empty,
                    UnityVersion = handle.UnityVersion ?? string.Empty,
                    SourceByteSize = handle.ByteSize,
                    SourceSha256 = sourceSha256,
                    OutputRelativePath = resolved.RelativePosixPath,
                    Status = BatchEntryStatus.Skipped,
                    CollisionResolvedFrom = resolved.HadCollision ? resolved.CollisionOriginalRelativePath : null,
                    FailureCode = skipEx.Code,
                    FailureMessage = skipEx.Message
                };
            }
            catch
            {
                TryDeleteFile(tempPath);
                throw;
            }

            progressWriter?.WriteLine($"Exported: {resolved.RelativePosixPath}");

            return new BatchExportManifestEntry
            {
                SourceKey = sourceKey,
                SerializedFileName = handle.SerializedFileName ?? string.Empty,
                OriginalPath = handle.OriginalPath ?? string.Empty,
                PathId = handle.PathID,
                SliceIndex = sliceIndex,
                AssetType = handle.Type.ToString(),
                AssetName = baseName,
                Container = handle.Container ?? string.Empty,
                UnityVersion = handle.UnityVersion ?? string.Empty,
                SourceByteSize = handle.ByteSize,
                SourceSha256 = sourceSha256,
                OutputRelativePath = resolved.RelativePosixPath,
                Status = BatchEntryStatus.Exported,
                Sha256 = sha256,
                OutputByteSize = byteLength,
                AppliedConversions = conversions,
                FormatLosses = losses,
                CompanionArtifacts = companions.Count > 0 ? companions : null,
                CollisionResolvedFrom = resolved.HadCollision ? resolved.CollisionOriginalRelativePath : null
            };
        }

        private bool TryHandleExistingOverwritePolicy(
            AssetHandle handle,
            string sourceKey,
            string sourceSha256,
            string baseName,
            int? sliceIndex,
            ResolvedExportPath resolved,
            out BatchExportManifestEntry? resultEntry,
            CancellationToken cancellationToken)
        {
            resultEntry = null;
            if (!File.Exists(resolved.FullPath))
            {
                return false;
            }

            if (_preset.Execution.OverwritePolicy == ExportOverwritePolicy.SkipExisting)
            {
                string existingHash = BatchExportManifest.ComputeFileSha256(resolved.FullPath, cancellationToken);
                long existingLen = new FileInfo(resolved.FullPath).Length;
                resultEntry = new BatchExportManifestEntry
                {
                    SourceKey = sourceKey,
                    SerializedFileName = handle.SerializedFileName ?? string.Empty,
                    OriginalPath = handle.OriginalPath ?? string.Empty,
                    PathId = handle.PathID,
                    SliceIndex = sliceIndex,
                    AssetType = handle.Type.ToString(),
                    AssetName = baseName,
                    Container = handle.Container ?? string.Empty,
                    UnityVersion = handle.UnityVersion ?? string.Empty,
                    SourceByteSize = handle.ByteSize,
                    SourceSha256 = sourceSha256,
                    OutputRelativePath = resolved.RelativePosixPath,
                    Status = BatchEntryStatus.Skipped,
                    Sha256 = existingHash,
                    OutputByteSize = existingLen,
                    CollisionResolvedFrom = resolved.HadCollision ? resolved.CollisionOriginalRelativePath : null,
                    FailureCode = "ExistingFileSkipped",
                    FailureMessage = $"Skipped existing file at '{resolved.RelativePosixPath}'."
                };
                return true;
            }

            if (_preset.Execution.OverwritePolicy == ExportOverwritePolicy.FailOnExisting)
            {
                resultEntry = new BatchExportManifestEntry
                {
                    SourceKey = sourceKey,
                    SerializedFileName = handle.SerializedFileName ?? string.Empty,
                    OriginalPath = handle.OriginalPath ?? string.Empty,
                    PathId = handle.PathID,
                    SliceIndex = sliceIndex,
                    AssetType = handle.Type.ToString(),
                    AssetName = baseName,
                    Container = handle.Container ?? string.Empty,
                    UnityVersion = handle.UnityVersion ?? string.Empty,
                    SourceByteSize = handle.ByteSize,
                    SourceSha256 = sourceSha256,
                    OutputRelativePath = resolved.RelativePosixPath,
                    Status = BatchEntryStatus.Failed,
                    CollisionResolvedFrom = resolved.HadCollision ? resolved.CollisionOriginalRelativePath : null,
                    FailureCode = "ExistingFileConflict",
                    FailureMessage = $"Output file already exists at '{resolved.RelativePosixPath}'."
                };
                return true;
            }

            return false;
        }

        private bool TryVerifyResumableEntry(
            string sourceKey,
            string currentSourceSha256,
            string relativePath,
            string fullPath,
            string fullOutputRoot,
            int? sliceIndex,
            Dictionary<(string SourceKey, string OutputRelativePath, int? SliceIndex), BatchExportManifestEntry> previousByKey,
            out BatchExportManifestEntry validPrevious,
            CancellationToken cancellationToken)
        {
            validPrevious = null!;
            if (previousByKey.Count == 0
                || !_preset.Execution.ResumeEnabled
                || _preset.Execution.OverwritePolicy == ExportOverwritePolicy.OverwriteAll)
            {
                return false;
            }

            if (!previousByKey.TryGetValue((sourceKey, relativePath, sliceIndex), out var prev))
            {
                return false;
            }

            if (prev.Status is not (BatchEntryStatus.Exported or BatchEntryStatus.ResumedSkipped)
                || string.IsNullOrWhiteSpace(prev.Sha256)
                || !File.Exists(fullPath))
            {
                return false;
            }

            // If both manifests recorded a source SHA-256 and the source changed, force re-export.
            if (!string.IsNullOrWhiteSpace(prev.SourceSha256)
                && !string.IsNullOrWhiteSpace(currentSourceSha256)
                && !string.Equals(prev.SourceSha256, currentSourceSha256, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            try
            {
                if (_preset.Execution.VerifyChecksumsOnResume)
                {
                    var fi = new FileInfo(fullPath);
                    if (prev.OutputByteSize > 0 && fi.Length != prev.OutputByteSize)
                    {
                        return false;
                    }

                    string currentHash = BatchExportManifest.ComputeFileSha256(fullPath, cancellationToken);
                    if (!string.Equals(currentHash, prev.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }

                // Verify companion artifacts as well so corrupted/missing metadata sidecars trigger clean re-export.
                if (prev.CompanionArtifacts != null && prev.CompanionArtifacts.Count > 0)
                {
                    for (int i = 0; i < prev.CompanionArtifacts.Count; i++)
                    {
                        var artifact = prev.CompanionArtifacts[i];
                        if (string.IsNullOrWhiteSpace(artifact.RelativePath))
                        {
                            return false;
                        }

                        string companionFull = SafePathValidator.ResolveSafeOutputPath(
                            fullOutputRoot,
                            artifact.RelativePath,
                            validateNoSymlinkEscape: true);
                        if (!File.Exists(companionFull))
                        {
                            return false;
                        }

                        if (_preset.Execution.VerifyChecksumsOnResume && !string.IsNullOrWhiteSpace(artifact.Sha256))
                        {
                            if (artifact.ByteSize > 0 && new FileInfo(companionFull).Length != artifact.ByteSize)
                            {
                                return false;
                            }
                            string companionHash = BatchExportManifest.ComputeFileSha256(companionFull, cancellationToken);
                            if (!string.Equals(companionHash, artifact.Sha256, StringComparison.OrdinalIgnoreCase))
                            {
                                return false;
                            }
                        }
                    }
                }

                validPrevious = prev;
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return false;
            }
        }

        private static BatchExportManifestEntry BuildCollisionEntry(
            AssetHandle handle,
            string sourceKey,
            string sourceSha256,
            string baseName,
            int? sliceIndex,
            ResolvedExportPath resolved)
        {
            bool skipped = resolved.SkippedDueToCollision;
            return new BatchExportManifestEntry
            {
                SourceKey = sourceKey,
                SerializedFileName = handle.SerializedFileName ?? string.Empty,
                OriginalPath = handle.OriginalPath ?? string.Empty,
                PathId = handle.PathID,
                SliceIndex = sliceIndex,
                AssetType = handle.Type.ToString(),
                AssetName = baseName,
                Container = handle.Container ?? string.Empty,
                UnityVersion = handle.UnityVersion ?? string.Empty,
                SourceByteSize = handle.ByteSize,
                SourceSha256 = sourceSha256,
                OutputRelativePath = resolved.RelativePosixPath,
                Status = skipped ? BatchEntryStatus.Skipped : BatchEntryStatus.Failed,
                CollisionResolvedFrom = resolved.CollisionOriginalRelativePath,
                FailureCode = skipped ? "PathCollisionSkipped" : "PathCollisionFailed",
                FailureMessage = skipped
                    ? $"Skipped due to path collision at '{resolved.RelativePosixPath}'."
                    : $"Failed due to path collision at '{resolved.RelativePosixPath}'."
            };
        }

        private static BatchExportManifestEntry BuildResumedEntry(
            AssetHandle handle,
            string sourceKey,
            string sourceSha256,
            string baseName,
            int? sliceIndex,
            ResolvedExportPath resolved,
            BatchExportManifestEntry validPrevious)
        {
            return new BatchExportManifestEntry
            {
                SourceKey = sourceKey,
                SerializedFileName = handle.SerializedFileName ?? string.Empty,
                OriginalPath = handle.OriginalPath ?? string.Empty,
                PathId = handle.PathID,
                SliceIndex = sliceIndex,
                AssetType = handle.Type.ToString(),
                AssetName = baseName,
                Container = handle.Container ?? string.Empty,
                UnityVersion = handle.UnityVersion ?? string.Empty,
                SourceByteSize = handle.ByteSize,
                SourceSha256 = !string.IsNullOrWhiteSpace(sourceSha256) ? sourceSha256 : validPrevious.SourceSha256,
                OutputRelativePath = resolved.RelativePosixPath,
                Status = BatchEntryStatus.ResumedSkipped,
                Sha256 = validPrevious.Sha256,
                OutputByteSize = validPrevious.OutputByteSize,
                AppliedConversions = new List<string>(validPrevious.AppliedConversions),
                FormatLosses = new List<BatchFormatLoss>(validPrevious.FormatLosses),
                ModelValidation = validPrevious.ModelValidation,
                CompanionArtifacts = validPrevious.CompanionArtifacts != null
                    ? new List<BatchCompanionArtifact>(validPrevious.CompanionArtifacts)
                    : null,
                CollisionResolvedFrom = resolved.HadCollision ? resolved.CollisionOriginalRelativePath : null
            };
        }

        private static BatchExportManifestEntry BuildPlannedEntry(
            AssetHandle handle,
            string sourceKey,
            string sourceSha256,
            string baseName,
            int? sliceIndex,
            ResolvedExportPath resolved,
            List<string> conversions,
            List<BatchFormatLoss> losses)
        {
            return new BatchExportManifestEntry
            {
                SourceKey = sourceKey,
                SerializedFileName = handle.SerializedFileName ?? string.Empty,
                OriginalPath = handle.OriginalPath ?? string.Empty,
                PathId = handle.PathID,
                SliceIndex = sliceIndex,
                AssetType = handle.Type.ToString(),
                AssetName = baseName,
                Container = handle.Container ?? string.Empty,
                UnityVersion = handle.UnityVersion ?? string.Empty,
                SourceByteSize = handle.ByteSize,
                SourceSha256 = sourceSha256,
                OutputRelativePath = resolved.RelativePosixPath,
                Status = BatchEntryStatus.Planned,
                AppliedConversions = conversions,
                FormatLosses = losses,
                CollisionResolvedFrom = resolved.HadCollision ? resolved.CollisionOriginalRelativePath : null
            };
        }

        private HashSet<SpriteMetadataFormat> GetEffectiveSpriteMetadataFormats()
        {
            if (_preset.Format.SpriteMetadataFormats == null || _preset.Format.SpriteMetadataFormats.Count == 0)
            {
                return new HashSet<SpriteMetadataFormat> { SpriteMetadataFormat.Json };
            }
            return new HashSet<SpriteMetadataFormat>(_preset.Format.SpriteMetadataFormats);
        }

        private static BatchCompanionArtifact BuildCompanionArtifact(
            string fullOutputRoot,
            string fullFilePath,
            string kind,
            CancellationToken cancellationToken)
        {
            string relPosix = Path.GetRelativePath(fullOutputRoot, fullFilePath).Replace('\\', '/');
            long byteSize = new FileInfo(fullFilePath).Length;
            string sha256 = BatchExportManifest.ComputeFileSha256(fullFilePath, cancellationToken);
            return new BatchCompanionArtifact
            {
                RelativePath = relPosix,
                Kind = kind,
                Sha256 = sha256,
                ByteSize = byteSize
            };
        }

        private static void WriteAtomicText(string fullPath, Action<TextWriter> writeAction)
        {
            EnsureParentDirectory(fullPath);
            string tmp = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024))
                using (var sw = new StreamWriter(fs, Utf8NoBom, 64 * 1024) { NewLine = "\n" })
                {
                    writeAction(sw);
                    sw.Flush();
                }
                File.Move(tmp, fullPath, overwrite: true);
            }
            catch
            {
                TryDeleteFile(tmp);
                throw;
            }
        }

        private static void WriteAtomicJson(string fullPath, object payload)
        {
            EnsureParentDirectory(fullPath);
            string tmp = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024))
                {
                    JsonSerializer.Serialize(fs, payload, BatchExportManifest.JsonOptions);
                    fs.Flush();
                }
                File.Move(tmp, fullPath, overwrite: true);
            }
            catch
            {
                TryDeleteFile(tmp);
                throw;
            }
        }

        private static Dictionary<(string SourceKey, string OutputRelativePath, int? SliceIndex), BatchExportManifestEntry> BuildPreviousEntryLookup(
            BatchExportManifest? previousManifest)
        {
            var dict = new Dictionary<(string, string, int?), BatchExportManifestEntry>();
            if (previousManifest == null || previousManifest.Entries.Count == 0)
            {
                return dict;
            }

            for (int i = 0; i < previousManifest.Entries.Count; i++)
            {
                var entry = previousManifest.Entries[i];
                if (entry.Status is BatchEntryStatus.Exported or BatchEntryStatus.ResumedSkipped
                    && !string.IsNullOrWhiteSpace(entry.OutputRelativePath)
                    && !string.IsNullOrWhiteSpace(entry.Sha256))
                {
                    dict[(entry.SourceKey, entry.OutputRelativePath, entry.SliceIndex)] = entry;
                }
            }

            return dict;
        }

        private static List<BatchFormatLoss> CollectTextureFormatLosses(TextureFormat sourceFormat, ImageFormat targetFormat, bool webpLossless)
        {
            var losses = new List<BatchFormatLoss>();

            if (HdrTextureExporter.IsHdrFormat(sourceFormat))
            {
                losses.Add(new BatchFormatLoss
                {
                    Code = "HdrClampedToLdr",
                    Message = $"HDR texture format '{sourceFormat}' was tone-mapped/clamped to 8-bit LDR '{targetFormat}'.",
                    Severity = ExportDiagnosticSeverity.Warning
                });
            }

            if (targetFormat == ImageFormat.Jpeg && TextureFormatHasAlpha(sourceFormat))
            {
                losses.Add(new BatchFormatLoss
                {
                    Code = "AlphaChannelDiscarded",
                    Message = $"Texture format '{sourceFormat}' has an alpha channel that JPEG does not support.",
                    Severity = ExportDiagnosticSeverity.Warning
                });
            }

            if (targetFormat == ImageFormat.Jpeg || (targetFormat == ImageFormat.Webp && !webpLossless))
            {
                losses.Add(new BatchFormatLoss
                {
                    Code = "LossyImageCompression",
                    Message = $"Exported with lossy '{targetFormat}' compression.",
                    Severity = ExportDiagnosticSeverity.Info
                });
            }

            return losses;
        }

        private static bool TextureFormatHasAlpha(TextureFormat format)
        {
            return format is TextureFormat.Alpha8
                or TextureFormat.ARGB4444
                or TextureFormat.RGBA32
                or TextureFormat.ARGB32
                or TextureFormat.DXT5
                or TextureFormat.DXT5Crunched
                or TextureFormat.RGBA4444
                or TextureFormat.BGRA32
                or TextureFormat.RGBAHalf
                or TextureFormat.RGBAFloat
                or TextureFormat.ARGBFloat
                or TextureFormat.BC7
                or TextureFormat.PVRTC_RGBA2
                or TextureFormat.PVRTC_RGBA4
                or TextureFormat.ETC2_RGBA1
                or TextureFormat.ETC2_RGBA8
                or TextureFormat.ETC2_RGBA8Crunched
                or TextureFormat.ASTC_RGB_4x4
                or TextureFormat.ASTC_RGB_5x5
                or TextureFormat.ASTC_RGB_6x6
                or TextureFormat.ASTC_RGB_8x8
                or TextureFormat.ASTC_RGB_10x10
                or TextureFormat.ASTC_RGB_12x12
                or TextureFormat.ASTC_RGBA_4x4
                or TextureFormat.ASTC_RGBA_5x5
                or TextureFormat.ASTC_RGBA_6x6
                or TextureFormat.ASTC_RGBA_8x8
                or TextureFormat.ASTC_RGBA_10x10
                or TextureFormat.ASTC_RGBA_12x12
                or TextureFormat.ASTC_HDR_4x4
                or TextureFormat.ASTC_HDR_5x5
                or TextureFormat.ASTC_HDR_6x6
                or TextureFormat.ASTC_HDR_8x8
                or TextureFormat.ASTC_HDR_10x10
                or TextureFormat.ASTC_HDR_12x12;
        }

        private static string GetSourceKey(AssetHandle handle, IBatchDependencyResolver? resolver)
        {
            if (resolver != null)
            {
                return resolver.GetAssetKey(handle).FormattedKey;
            }

            return BatchAssetKey.FromHandle(handle).FormattedKey;
        }

        private static string GetExportBaseName(AssetHandle handle, Object obj)
        {
            string? name = obj is NamedObject named && !string.IsNullOrWhiteSpace(named.m_Name)
                ? named.m_Name
                : handle.Name;

            bool genericName = string.IsNullOrWhiteSpace(name)
                || name.StartsWith("Unnamed_", StringComparison.Ordinal)
                || name == $"{handle.TypeString}_{handle.PathID.ToString(CultureInfo.InvariantCulture)}";

            if (genericName)
            {
                string? display = obj switch
                {
                    Shader shader => AssetExportHelper.GetShaderName(shader),
                    MonoBehaviour behaviour => behaviour.GetDisplayName(),
                    Component component => component.m_GameObject.TryGet(out var gameObject) ? gameObject.m_Name : null,
                    _ => null
                };

                if (!string.IsNullOrWhiteSpace(display))
                {
                    return display;
                }
            }

            return !string.IsNullOrWhiteSpace(name)
                ? name
                : $"{handle.TypeString}_{handle.PathID.ToString(CultureInfo.InvariantCulture)}";
        }

        private AssemblyLoader? GetAssemblyLoader()
        {
            if (_assemblyLoader == null && !string.IsNullOrWhiteSpace(_preset.Format.AssembliesDirectory))
            {
                var loader = new AssemblyLoader();
                loader.Load(_preset.Format.AssembliesDirectory);
                _assemblyLoader = loader;
            }

            return _assemblyLoader;
        }

        private void EnsureAnimationMaps()
        {
            if (_bonePathHash != null)
            {
                return;
            }

            var bonePathHash = new Dictionary<uint, string>();
            var morphChannelNames = new Dictionary<uint, string>();

            var handles = ExportFilterEvaluator.GetAllHandles(_assetsManager)
                .Where(h => h.Type is ClassIDType.Transform or ClassIDType.RectTransform or ClassIDType.Avatar or ClassIDType.Mesh)
                .ToList();
            for (int i = 0; i < handles.Count; i++)
            {
                var obj = handles[i].RealObject ?? _assetsManager.ResolveHandle(handles[i]);
                if (obj == null)
                {
                    continue;
                }

                AssetExportHelper.CollectBonePathHash(obj, bonePathHash);
                AssetExportHelper.CollectMorphChannelNames(obj, morphChannelNames);
            }

            _bonePathHash = bonePathHash;
            _morphChannelNames = morphChannelNames;
        }

        private static BatchExportManifestEntry CreateSimpleEntry(
            AssetHandle handle,
            string sourceKey,
            string sourceSha256,
            string assetName,
            string outputRelativePath,
            BatchEntryStatus status,
            string? failureCode = null,
            string? failureMessage = null)
        {
            return new BatchExportManifestEntry
            {
                SourceKey = sourceKey,
                SerializedFileName = handle.SerializedFileName ?? string.Empty,
                OriginalPath = handle.OriginalPath ?? string.Empty,
                PathId = handle.PathID,
                AssetType = handle.Type.ToString(),
                AssetName = assetName,
                Container = handle.Container ?? string.Empty,
                UnityVersion = handle.UnityVersion ?? string.Empty,
                SourceByteSize = handle.ByteSize,
                SourceSha256 = sourceSha256,
                OutputRelativePath = outputRelativePath,
                Status = status,
                FailureCode = failureCode,
                FailureMessage = failureMessage
            };
        }

        private static void EnsureParentDirectory(string filePath, string? rootDirectory = null)
        {
            SafePathGuard.ValidateWritableOutputPath(filePath, rootDirectory);
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                if (!string.IsNullOrEmpty(rootDirectory))
                {
                    SafePathGuard.EnsureSafeDirectory(rootDirectory, dir, allowEqualToRoot: true);
                }
                else
                {
                    Directory.CreateDirectory(dir);
                }
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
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

        private sealed class SkipExportException : Exception
        {
            public string Code { get; }

            public SkipExportException(string code, string message) : base(message)
            {
                Code = code;
            }
        }
    }
}
