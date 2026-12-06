using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace AssetStudio.BatchExport
{
    public sealed class BatchExportRequest
    {
        public string InputPath { get; init; } = string.Empty;
        public string OutputDirectory { get; init; } = string.Empty;
        public string? ManifestPath { get; init; }
        public IBatchDependencyResolver? DependencyResolver { get; init; }
        public TextWriter? ProgressWriter { get; init; }
        public TextWriter? ErrorWriter { get; init; }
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
    /// Deterministic, resumable batch export engine shared by AssetStudio.CLI and core callers.
    /// </summary>
    public sealed class BatchExportEngine
    {
        public static readonly IReadOnlyList<ClassIDType> AllSupportedTypes = new[]
        {
            ClassIDType.Texture2D,
            ClassIDType.Texture2DArray,
            ClassIDType.Cubemap,
            ClassIDType.TextAsset,
            ClassIDType.Mesh,
            ClassIDType.Sprite,
            ClassIDType.AudioClip,
            ClassIDType.Font,
            ClassIDType.Shader,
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

        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        private readonly AssetsManager _assetsManager;
        private readonly ExportPreset _preset;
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
                : Path.Combine(fullOutputRoot, _preset.Execution.ManifestFileName);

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
            bool wasCancelled = false;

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
                    entries.Add(CreateSimpleEntry(
                        handle,
                        sourceKey,
                        handle.Name ?? string.Empty,
                        string.Empty,
                        BatchEntryStatus.Skipped,
                        failureCode: "UnsupportedType",
                        failureMessage: $"Asset type '{handle.Type}' is not supported by batch export."));
                    continue;
                }

                try
                {
                    var obj = handle.RealObject ?? _assetsManager.ResolveHandle(handle);
                    if (obj == null)
                    {
                        skippedCount++;
                        entries.Add(CreateSimpleEntry(
                            handle,
                            sourceKey,
                            handle.Name ?? string.Empty,
                            string.Empty,
                            BatchEntryStatus.Skipped,
                            failureCode: "ResolveFailed",
                            failureMessage: "Asset handle could not be resolved from its serialized file."));
                        continue;
                    }

                    string baseName = GetExportBaseName(handle, obj);
                    var itemEntries = ProcessAsset(
                        handle,
                        obj,
                        sourceKey,
                        baseName,
                        resolver,
                        previousByKey,
                        dryRun,
                        request.ProgressWriter);

                    for (int e = 0; e < itemEntries.Count; e++)
                    {
                        var entry = itemEntries[e];
                        entries.Add(entry);
                        if (!string.IsNullOrEmpty(entry.CollisionResolvedFrom))
                        {
                            collisionCount++;
                        }
                        formatLossCount += entry.FormatLosses.Count;

                        switch (entry.Status)
                        {
                            case BatchEntryStatus.Exported:
                                exportedCount++;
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
                        handle.Name ?? string.Empty,
                        string.Empty,
                        BatchEntryStatus.Failed,
                        failureCode: "ExportError",
                        failureMessage: ex.Message));

                    if (!_preset.Execution.ContinueOnError)
                    {
                        break;
                    }
                }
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

            var identity = ExportBuildIdentity.Resolve(typeof(BatchExportEngine).Assembly);
            string nowUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

            var manifest = new BatchExportManifest
            {
                SchemaVersion = BatchExportManifest.CurrentSchemaVersion,
                PresetName = _preset.Name,
                PresetSchemaVersion = _preset.SchemaVersion,
                OptionsFingerprint = optionsFingerprint,
                ExporterVersion = identity.DisplayVersion,
                CommitHash = identity.CommitHash,
                BuildChannel = identity.BuildChannel,
                InputPath = string.IsNullOrWhiteSpace(request.InputPath) ? string.Empty : Path.GetFullPath(request.InputPath),
                OutputDirectory = fullOutputRoot,
                DryRun = dryRun,
                OutcomeStatus = outcomeStatus,
                CreatedUtc = previousManifest?.CreatedUtc ?? nowUtc,
                UpdatedUtc = nowUtc,
                Summary = new BatchExportManifestSummary
                {
                    TotalMatched = matchedHandles.Count,
                    ExportedCount = exportedCount,
                    ResumedSkippedCount = resumedSkippedCount,
                    SkippedCount = skippedCount,
                    FailedCount = failedCount,
                    PlannedCount = plannedCount,
                    CollisionCount = collisionCount,
                    FormatLossCount = formatLossCount
                },
                Entries = entries
            };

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

        private List<BatchExportManifestEntry> ProcessAsset(
            AssetHandle handle,
            Object obj,
            string sourceKey,
            string baseName,
            ExportPathResolver resolver,
            Dictionary<(string SourceKey, string OutputRelativePath, int? SliceIndex), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter)
        {
            switch (obj)
            {
                case Texture2D tex2d:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportTexture2D(handle, tex2d, sourceKey, baseName, resolver, previousByKey, dryRun, progressWriter)
                    };

                case Cubemap cube:
                    return ExportTextureSlices(handle, Texture2DArrayConverter.FromCubemap(cube), sourceKey, baseName, resolver, previousByKey, dryRun, progressWriter);

                case Texture2DArray texArray:
                    return ExportTextureSlices(handle, new Texture2DArrayConverter(texArray), sourceKey, baseName, resolver, previousByKey, dryRun, progressWriter);

                case Sprite sprite:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportSprite(handle, sprite, sourceKey, baseName, resolver, previousByKey, dryRun, progressWriter)
                    };

                case TextAsset textAsset:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportTextAsset(handle, textAsset, sourceKey, baseName, resolver, previousByKey, dryRun, progressWriter)
                    };

                case Mesh mesh:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportMesh(handle, mesh, sourceKey, baseName, resolver, previousByKey, dryRun, progressWriter)
                    };

                case AudioClip clip:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportAudioClip(handle, clip, sourceKey, baseName, resolver, previousByKey, dryRun, progressWriter)
                    };

                case Font font:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportFont(handle, font, sourceKey, baseName, resolver, previousByKey, dryRun, progressWriter)
                    };

                case Shader shader:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportShader(handle, shader, sourceKey, baseName, resolver, previousByKey, dryRun, progressWriter)
                    };

                case MonoBehaviour behaviour:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportMonoBehaviour(handle, behaviour, sourceKey, baseName, resolver, previousByKey, dryRun, progressWriter)
                    };

                case VideoClip video:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportVideoClip(handle, video, sourceKey, baseName, resolver, previousByKey, dryRun, progressWriter)
                    };

                case AnimationClip animClip:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportAnimationClip(handle, animClip, sourceKey, baseName, resolver, previousByKey, dryRun, progressWriter)
                    };

                case Animator animator:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportAnimator(handle, animator, sourceKey, baseName, resolver, previousByKey, dryRun, progressWriter)
                    };

                case Material material:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportSingleFile(
                            handle,
                            sourceKey,
                            baseName,
                            ".mat",
                            sliceIndex: null,
                            resolver,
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
                            })
                    };

                case Avatar avatar:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportSingleFile(
                            handle,
                            sourceKey,
                            baseName,
                            ".asset",
                            sliceIndex: null,
                            resolver,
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
                            })
                    };

                case AnimatorController controller:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportSingleFile(
                            handle,
                            sourceKey,
                            baseName,
                            ".controller",
                            sliceIndex: null,
                            resolver,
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
                            })
                    };

                case AnimatorOverrideController overrideController:
                    return new List<BatchExportManifestEntry>
                    {
                        ExportSingleFile(
                            handle,
                            sourceKey,
                            baseName,
                            ".overrideController",
                            sliceIndex: null,
                            resolver,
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
                            })
                    };

                default:
                    return new List<BatchExportManifestEntry>
                    {
                        CreateSimpleEntry(handle, sourceKey, baseName, string.Empty, BatchEntryStatus.Skipped, "UnsupportedType", $"Unsupported object runtime type '{obj.GetType().Name}'.")
                    };
            }
        }

        private BatchExportManifestEntry ExportTexture2D(
            AssetHandle handle,
            Texture2D tex2d,
            string sourceKey,
            string baseName,
            ExportPathResolver resolver,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter)
        {
            var fmt = _preset.Format.ImageFormat;
            var conversions = new List<string> { $"Texture2D:{tex2d.m_TextureFormat}->{fmt}" };
            var losses = CollectTextureFormatLosses(tex2d.m_TextureFormat, fmt, _preset.Format.WebpLossless);

            return ExportSingleFile(
                handle,
                sourceKey,
                baseName,
                fmt.GetFileExtension(),
                sliceIndex: null,
                resolver,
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
                    using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                    image.WriteToStream(stream, fmt, _preset.Format.WebpQuality, _preset.Format.WebpLossless);
                });
        }

        private List<BatchExportManifestEntry> ExportTextureSlices(
            AssetHandle handle,
            Texture2DArrayConverter converter,
            string sourceKey,
            string baseName,
            ExportPathResolver resolver,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter)
        {
            if (converter.IsTruncated || !converter.IsFormatSupported || converter.SliceCount <= 0)
            {
                return new List<BatchExportManifestEntry>
                {
                    CreateSimpleEntry(
                        handle,
                        sourceKey,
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
                int sliceIndex = slice;
                string sliceName = converter.GetSliceName(baseName, sliceIndex);
                var conversions = new List<string> { $"{handle.TypeString}:{converter.Format}[slice {sliceIndex}]->{fmt}" };
                var losses = CollectTextureFormatLosses(converter.Format, fmt, _preset.Format.WebpLossless);

                var entry = ExportSingleFile(
                    handle,
                    sourceKey,
                    sliceName,
                    fmt.GetFileExtension(),
                    sliceIndex: sliceIndex,
                    resolver,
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
                        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                        image.WriteToStream(stream, fmt, _preset.Format.WebpQuality, _preset.Format.WebpLossless);
                    });

                results.Add(entry);
            }

            return results;
        }

        private BatchExportManifestEntry ExportSprite(
            AssetHandle handle,
            Sprite sprite,
            string sourceKey,
            string baseName,
            ExportPathResolver resolver,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter)
        {
            var fmt = _preset.Format.ImageFormat;
            var conversions = new List<string> { $"Sprite->{fmt}" };
            var losses = new List<BatchFormatLoss>
            {
                new()
                {
                    Code = "SpriteMetadataNotEmbedded",
                    Message = $"Raster {fmt} export does not embed Sprite pivot, border, or physics shape metadata.",
                    Severity = ExportDiagnosticSeverity.Info
                }
            };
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
                baseName,
                fmt.GetFileExtension(),
                sliceIndex: null,
                resolver,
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
                    using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                    image.WriteToStream(stream, fmt, _preset.Format.WebpQuality, _preset.Format.WebpLossless);
                });
        }

        private BatchExportManifestEntry ExportTextAsset(
            AssetHandle handle,
            TextAsset textAsset,
            string sourceKey,
            string baseName,
            ExportPathResolver resolver,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter)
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
                normalizedBaseName,
                ext,
                sliceIndex: null,
                resolver,
                previousByKey,
                dryRun,
                progressWriter,
                conversions: new List<string> { $"TextAsset->Raw({ext})" },
                losses: new List<BatchFormatLoss>(),
                writeToPath: path =>
                {
                    EnsureParentDirectory(path);
                    AssetExportHelper.WriteBytesExport(path, textAsset.m_Script ?? Array.Empty<byte>());
                });
        }

        private BatchExportManifestEntry ExportMesh(
            AssetHandle handle,
            Mesh mesh,
            string sourceKey,
            string baseName,
            ExportPathResolver resolver,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter)
        {
            mesh.EnsureProcessed();
            if (mesh.m_VertexCount <= 0 || mesh.m_Vertices == null || mesh.m_Vertices.Length == 0)
            {
                return CreateSimpleEntry(
                    handle,
                    sourceKey,
                    baseName,
                    string.Empty,
                    BatchEntryStatus.Skipped,
                    failureCode: "EmptyGeometry",
                    failureMessage: $"Mesh '{baseName}' has no vertex data.");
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
                baseName,
                ".obj",
                sliceIndex: null,
                resolver,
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
                });
        }

        private BatchExportManifestEntry ExportAudioClip(
            AssetHandle handle,
            AudioClip clip,
            string sourceKey,
            string baseName,
            ExportPathResolver resolver,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter)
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
                baseName,
                ext,
                sliceIndex: null,
                resolver,
                previousByKey,
                dryRun,
                progressWriter,
                conversions,
                losses,
                writeToPath: path =>
                {
                    var prepared = AssetExportHelper.PrepareAudioExport(clip, headerOrData, _preset.Format.AudioExportMode);
                    EnsureParentDirectory(path);
                    AssetExportHelper.WriteBytesExport(path, prepared.Data);
                });
        }

        private BatchExportManifestEntry ExportFont(
            AssetHandle handle,
            Font font,
            string sourceKey,
            string baseName,
            ExportPathResolver resolver,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter)
        {
            if (font.m_FontData == null || font.m_FontData.Length == 0)
            {
                return CreateSimpleEntry(
                    handle,
                    sourceKey,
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
                baseName,
                ext,
                sliceIndex: null,
                resolver,
                previousByKey,
                dryRun,
                progressWriter,
                conversions: new List<string> { $"Font->Raw({ext})" },
                losses: new List<BatchFormatLoss>(),
                writeToPath: path =>
                {
                    EnsureParentDirectory(path);
                    AssetExportHelper.WriteBytesExport(path, font.m_FontData);
                });
        }

        private BatchExportManifestEntry ExportShader(
            AssetHandle handle,
            Shader shader,
            string sourceKey,
            string baseName,
            ExportPathResolver resolver,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter)
        {
            return ExportSingleFile(
                handle,
                sourceKey,
                baseName,
                ".shader",
                sliceIndex: null,
                resolver,
                previousByKey,
                dryRun,
                progressWriter,
                conversions: new List<string> { "Shader->ShaderLab(.shader)" },
                losses: new List<BatchFormatLoss>(),
                writeToPath: path =>
                {
                    EnsureParentDirectory(path);
                    AssetExportHelper.ExportShaderToFile(shader, path);
                });
        }

        private BatchExportManifestEntry ExportMonoBehaviour(
            AssetHandle handle,
            MonoBehaviour behaviour,
            string sourceKey,
            string baseName,
            ExportPathResolver resolver,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter)
        {
            if (dryRun)
            {
                return ExportSingleFile(
                    handle,
                    sourceKey,
                    baseName,
                    ".json",
                    sliceIndex: null,
                    resolver,
                    previousByKey,
                    dryRun: true,
                    progressWriter,
                    conversions: new List<string> { "MonoBehaviour->Json" },
                    losses: new List<BatchFormatLoss>(),
                    writeToPath: _ => { });
            }

            var loader = GetAssemblyLoader();
            TypeTree? fromAssemblies = null;
            TypeTree? GetAssemblyTree()
            {
                if (fromAssemblies == null && loader != null)
                {
                    fromAssemblies = behaviour.ConvertToTypeTree(loader);
                }
                return fromAssemblies;
            }

            OrderedDictionary? data = behaviour.ToType();
            if (data == null && GetAssemblyTree() is { } tree)
            {
                data = behaviour.ToType(tree);
            }

            if (data != null)
            {
                return ExportSingleFile(
                    handle,
                    sourceKey,
                    baseName,
                    ".json",
                    sliceIndex: null,
                    resolver,
                    previousByKey,
                    dryRun: false,
                    progressWriter,
                    conversions: new List<string> { "MonoBehaviour->Json" },
                    losses: new List<BatchFormatLoss>(),
                    writeToPath: path =>
                    {
                        string json = SerializeOrderedDictionaryToJson(data);
                        EnsureParentDirectory(path);
                        AssetExportHelper.WriteTextExport(path, json);
                    });
            }

            string? dump = behaviour.Dump() ?? (GetAssemblyTree() is { } dumpTree ? behaviour.Dump(dumpTree) : null);
            if (dump != null)
            {
                return ExportSingleFile(
                    handle,
                    sourceKey,
                    baseName,
                    ".txt",
                    sliceIndex: null,
                    resolver,
                    previousByKey,
                    dryRun: false,
                    progressWriter,
                    conversions: new List<string> { "MonoBehaviour->TypeTreeDump(.txt)" },
                    losses: new List<BatchFormatLoss>
                    {
                        new()
                        {
                            Code = "MonoBehaviourTextDumpFallback",
                            Message = "MonoBehaviour exported as raw text dump instead of structured JSON.",
                            Severity = ExportDiagnosticSeverity.Info
                        }
                    },
                    writeToPath: path =>
                    {
                        EnsureParentDirectory(path);
                        AssetExportHelper.WriteTextExport(path, dump);
                    });
            }

            return CreateSimpleEntry(
                handle,
                sourceKey,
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
            string baseName,
            ExportPathResolver resolver,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter)
        {
            if (video.m_ExternalResources.m_Size <= 0)
            {
                string extSrc = video.m_ExternalResources?.m_Source ?? string.Empty;
                return CreateSimpleEntry(
                    handle,
                    sourceKey,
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
                baseName,
                ext,
                sliceIndex: null,
                resolver,
                previousByKey,
                dryRun,
                progressWriter,
                conversions: new List<string> { $"VideoClip->Raw({ext})" },
                losses: new List<BatchFormatLoss>(),
                writeToPath: path =>
                {
                    EnsureParentDirectory(path);
                    video.m_VideoData.WriteData(path);
                });
        }

        private BatchExportManifestEntry ExportAnimationClip(
            AssetHandle handle,
            AnimationClip animationClip,
            string sourceKey,
            string baseName,
            ExportPathResolver resolver,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter)
        {
            return ExportSingleFile(
                handle,
                sourceKey,
                baseName,
                ".anim",
                sliceIndex: null,
                resolver,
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
                });
        }

        private BatchExportManifestEntry ExportAnimator(
            AssetHandle handle,
            Animator animator,
            string sourceKey,
            string baseName,
            ExportPathResolver resolver,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter)
        {
            var modelFmt = _preset.Format.ModelFormat;
            string ext = ModelExporter.GetModelFileExtension(modelFmt);
            var conversions = new List<string> { $"Animator->{modelFmt}" };
            var losses = new List<BatchFormatLoss>();

            return ExportSingleFile(
                handle,
                sourceKey,
                baseName,
                ext,
                sliceIndex: null,
                resolver,
                previousByKey,
                dryRun,
                progressWriter,
                conversions,
                losses,
                writeToPath: path =>
                {
                    var convert = new ModelConverter(animator, _preset.Format.ImageFormat);
                    EnsureParentDirectory(path);
                    if (modelFmt is ModelExportFormat.Glb or ModelExportFormat.Gltf)
                    {
                        var stats = ModelExporter.ExportGltfWithStats(
                            path,
                            convert,
                            binary: modelFmt == ModelExportFormat.Glb,
                            skins: true,
                            animation: false,
                            blendShape: true,
                            scaleFactor: 1f);

                        for (int i = 0; i < stats.MaterialDiagnostics.Count; i++)
                        {
                            var matDiag = stats.MaterialDiagnostics[i];
                            if (matDiag.HasApproximations)
                            {
                                var expDiag = matDiag.ToExportDiagnostic(handle.SerializedFileName ?? string.Empty, handle.PathID);
                                losses.Add(new BatchFormatLoss
                                {
                                    Code = string.IsNullOrEmpty(expDiag.Code) ? "MaterialApproximation" : expDiag.Code,
                                    Message = expDiag.Message,
                                    Severity = expDiag.Severity
                                });
                            }
                        }
                    }
                    else
                    {
                        ModelExporter.ExportModel(
                            path,
                            convert,
                            modelFmt,
                            skins: true,
                            animation: false,
                            blendShape: true,
                            castToBone: false,
                            boneSize: 10f,
                            scaleFactor: 1f,
                            versionIndex: 3,
                            isAscii: false);
                    }
                });
        }

        private BatchExportManifestEntry ExportSingleFile(
            AssetHandle handle,
            string sourceKey,
            string baseName,
            string extension,
            int? sliceIndex,
            ExportPathResolver resolver,
            Dictionary<(string SourceKey, string OutputRelativePath, int? SliceIndex), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            TextWriter? progressWriter,
            List<string> conversions,
            List<BatchFormatLoss> losses,
            Action<string> writeToPath)
        {
            var resolved = resolver.Resolve(handle, baseName, extension);

            if (resolved.SkippedDueToCollision)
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
                    OutputRelativePath = resolved.RelativePosixPath,
                    Status = BatchEntryStatus.Skipped,
                    CollisionResolvedFrom = resolved.CollisionOriginalRelativePath,
                    FailureCode = "PathCollisionSkipped",
                    FailureMessage = $"Skipped due to path collision at '{resolved.RelativePosixPath}'."
                };
            }

            if (resolved.FailedDueToCollision)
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
                    OutputRelativePath = resolved.RelativePosixPath,
                    Status = BatchEntryStatus.Failed,
                    CollisionResolvedFrom = resolved.CollisionOriginalRelativePath,
                    FailureCode = "PathCollisionFailed",
                    FailureMessage = $"Failed due to path collision at '{resolved.RelativePosixPath}'."
                };
            }

            // Check resume eligibility BEFORE touching disk.
            if (TryVerifyResumableEntry(
                    sourceKey,
                    resolved.RelativePosixPath,
                    resolved.FullPath,
                    sliceIndex,
                    previousByKey,
                    out var validPrevious))
            {
                progressWriter?.WriteLine($"[resume-skip] {handle.Type} {handle.PathID} -> {resolved.RelativePosixPath}");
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
                    OutputRelativePath = resolved.RelativePosixPath,
                    Status = BatchEntryStatus.ResumedSkipped,
                    Sha256 = validPrevious.Sha256,
                    OutputByteSize = validPrevious.OutputByteSize,
                    AppliedConversions = new List<string>(validPrevious.AppliedConversions),
                    FormatLosses = new List<BatchFormatLoss>(validPrevious.FormatLosses),
                    CollisionResolvedFrom = resolved.HadCollision ? resolved.CollisionOriginalRelativePath : null
                };
            }

            if (dryRun)
            {
                progressWriter?.WriteLine($"[dry-run] {handle.Type} {handle.PathID} -> {resolved.RelativePosixPath}");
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
                    OutputRelativePath = resolved.RelativePosixPath,
                    Status = BatchEntryStatus.Planned,
                    AppliedConversions = conversions,
                    FormatLosses = losses,
                    CollisionResolvedFrom = resolved.HadCollision ? resolved.CollisionOriginalRelativePath : null
                };
            }

            if (File.Exists(resolved.FullPath))
            {
                if (_preset.Execution.OverwritePolicy == ExportOverwritePolicy.SkipExisting)
                {
                    string existingHash = BatchExportManifest.ComputeFileSha256(resolved.FullPath);
                    long existingLen = new FileInfo(resolved.FullPath).Length;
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
                        OutputRelativePath = resolved.RelativePosixPath,
                        Status = BatchEntryStatus.Skipped,
                        Sha256 = existingHash,
                        OutputByteSize = existingLen,
                        CollisionResolvedFrom = resolved.HadCollision ? resolved.CollisionOriginalRelativePath : null,
                        FailureCode = "ExistingFileSkipped",
                        FailureMessage = $"Skipped existing file at '{resolved.RelativePosixPath}'."
                    };
                }

                if (_preset.Execution.OverwritePolicy == ExportOverwritePolicy.FailOnExisting)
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
                        OutputRelativePath = resolved.RelativePosixPath,
                        Status = BatchEntryStatus.Failed,
                        CollisionResolvedFrom = resolved.HadCollision ? resolved.CollisionOriginalRelativePath : null,
                        FailureCode = "ExistingFileConflict",
                        FailureMessage = $"Output file already exists at '{resolved.RelativePosixPath}'."
                    };
                }
            }

            string tempPath = resolved.FullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                EnsureParentDirectory(resolved.FullPath);
                writeToPath(tempPath);
                File.Move(tempPath, resolved.FullPath, overwrite: true);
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

            string sha256 = BatchExportManifest.ComputeFileSha256(resolved.FullPath);
            long byteLength = new FileInfo(resolved.FullPath).Length;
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
                OutputRelativePath = resolved.RelativePosixPath,
                Status = BatchEntryStatus.Exported,
                Sha256 = sha256,
                OutputByteSize = byteLength,
                AppliedConversions = conversions,
                FormatLosses = losses,
                CollisionResolvedFrom = resolved.HadCollision ? resolved.CollisionOriginalRelativePath : null
            };
        }

        private bool TryVerifyResumableEntry(
            string sourceKey,
            string relativePath,
            string fullPath,
            int? sliceIndex,
            Dictionary<(string SourceKey, string OutputRelativePath, int? SliceIndex), BatchExportManifestEntry> previousByKey,
            out BatchExportManifestEntry validPrevious)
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

            if (!_preset.Execution.VerifyChecksumsOnResume)
            {
                validPrevious = prev;
                return true;
            }

            try
            {
                string currentHash = BatchExportManifest.ComputeFileSha256(fullPath);
                if (string.Equals(currentHash, prev.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    validPrevious = prev;
                    return true;
                }
            }
            catch
            {
                return false;
            }

            return false;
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
                    MonoBehaviour behaviour => behaviour.m_GameObject.TryGet(out var owner) && !string.IsNullOrEmpty(owner.m_Name)
                        ? owner.m_Name
                        : (behaviour.m_Script.TryGet(out var script) ? script.m_ClassName : null),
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

        private static string SerializeOrderedDictionaryToJson(OrderedDictionary dict)
        {
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                WriteJsonValue(writer, dict, depth: 0);
            }

            return Utf8NoBom.GetString(ms.ToArray());
        }

        private static void WriteJsonValue(Utf8JsonWriter writer, object? value, int depth)
        {
            if (value == null || depth > 64)
            {
                writer.WriteNullValue();
                return;
            }

            switch (value)
            {
                case string s:
                    writer.WriteStringValue(s);
                    break;
                case bool b:
                    writer.WriteBooleanValue(b);
                    break;
                case sbyte v:
                    writer.WriteNumberValue(v);
                    break;
                case byte v:
                    writer.WriteNumberValue(v);
                    break;
                case short v:
                    writer.WriteNumberValue(v);
                    break;
                case ushort v:
                    writer.WriteNumberValue(v);
                    break;
                case int v:
                    writer.WriteNumberValue(v);
                    break;
                case uint v:
                    writer.WriteNumberValue(v);
                    break;
                case long v:
                    writer.WriteNumberValue(v);
                    break;
                case ulong v:
                    writer.WriteNumberValue(v);
                    break;
                case float v:
                    if (float.IsFinite(v)) writer.WriteNumberValue(v); else writer.WriteNullValue();
                    break;
                case double v:
                    if (double.IsFinite(v)) writer.WriteNumberValue(v); else writer.WriteNullValue();
                    break;
                case decimal v:
                    writer.WriteNumberValue(v);
                    break;
                case byte[] bytes:
                    writer.WriteBase64StringValue(bytes);
                    break;
                case IDictionary dict:
                    writer.WriteStartObject();
                    foreach (DictionaryEntry entry in dict)
                    {
                        string key = Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty;
                        writer.WritePropertyName(key);
                        WriteJsonValue(writer, entry.Value, depth + 1);
                    }
                    writer.WriteEndObject();
                    break;
                case IEnumerable enumerable:
                    writer.WriteStartArray();
                    foreach (var item in enumerable)
                    {
                        WriteJsonValue(writer, item, depth + 1);
                    }
                    writer.WriteEndArray();
                    break;
                default:
                    writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture));
                    break;
            }
        }

        private static BatchExportManifestEntry CreateSimpleEntry(
            AssetHandle handle,
            string sourceKey,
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
                OutputRelativePath = outputRelativePath,
                Status = status,
                FailureCode = failureCode,
                FailureMessage = failureMessage
            };
        }

        private static void EnsureParentDirectory(string filePath)
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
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
