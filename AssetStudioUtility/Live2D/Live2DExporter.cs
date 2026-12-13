#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;

namespace AssetStudio.Live2D
{
    public sealed record Live2DHitAreaInfo(string Id, string Name);

    public sealed class Live2DModelExportSummary
    {
        public string ModelName { get; init; } = string.Empty;
        public string OutputDirectory { get; init; } = string.Empty;
        public string Model3JsonPath { get; init; } = string.Empty;
        public string Moc3Path { get; init; } = string.Empty;
        public CubismMoc3Header? Moc3Header { get; init; }
        public CubismMoc3Capabilities? Capabilities { get; init; }
        public List<string> TexturePaths { get; init; } = new();
        public List<string> MotionPaths { get; init; } = new();
        public List<string> ExpressionPaths { get; init; } = new();
        public string? PhysicsPath { get; init; }
        public string? PosePath { get; init; }
        public string? DisplayInfoPath { get; init; }
        public string? UserDataPath { get; init; }
        public List<string> EyeBlinkParameterIds { get; init; } = new();
        public List<string> LipSyncParameterIds { get; init; } = new();
        public List<Live2DHitAreaInfo> HitAreas { get; init; } = new();
        public List<string> MissingComponents { get; init; } = new();
        public List<string> Warnings { get; init; } = new();
    }

    public sealed class Live2DExportResult
    {
        public List<Live2DModelExportSummary> Models { get; init; } = new();
        public ExportReport Report { get; init; } = new();
    }

    /// <summary>
    /// Discovers and exports complete Live2D Cubism 3/4/5.x models (.moc3, .model3.json, PNG textures,
    /// .motion3.json from raw TextAssets/AnimationClips/Cubism fade curves, .exp3.json, .physics3.json,
    /// and optional pose/cdi/userdata files) with explicit missing-component, truncated-header, and
    /// unverified-version diagnostics.
    /// </summary>
    public static class Live2DExporter
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true
        };

        private static readonly Regex TrailingDigitsRegex = new(@"(\d+)$", RegexOptions.Compiled);
        private static readonly Regex TextureSlotRegex = new(@"(?:texture|tex|atlas)[_\-\s]*(\d+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly string[] DefaultEyeBlinkParamIds =
        {
            "ParamEyeLOpen",
            "ParamEyeROpen",
            "PARAM_EYE_L_OPEN",
            "PARAM_EYE_R_OPEN"
        };

        private static readonly string[] DefaultLipSyncParamIds =
        {
            "ParamMouthOpenY",
            "PARAM_MOUTH_OPEN_Y"
        };

        private sealed record MocCandidate(
            string ModelName,
            string GroupPrefix,
            byte[] MocBytes,
            CubismMoc3Header Header,
            string SourceFile,
            long PathId,
            SerializedFile? OwnerFile);

        private sealed record InvalidMocCandidate(
            string ModelName,
            string SourceFile,
            long PathId,
            string Code,
            string Error);

        private sealed record SourceMotionDecl(
            string GroupName,
            string FileRef,
            double? FadeInTime,
            double? FadeOutTime);

        private sealed record SourceGroupDecl(
            string Target,
            string Name,
            List<string> Ids);

        private sealed class SourceModel3Manifest
        {
            public List<string> Textures { get; } = new();
            public string? Physics { get; set; }
            public string? Pose { get; set; }
            public string? DisplayInfo { get; set; }
            public string? UserData { get; set; }
            public List<(string Name, string FileRef)> Expressions { get; } = new();
            public List<SourceMotionDecl> Motions { get; } = new();
            public List<SourceGroupDecl> Groups { get; } = new();
            public List<Live2DHitAreaInfo> HitAreas { get; } = new();
        }

        private sealed record ExportedMotionEntry(
            string Name,
            string RelPath,
            double? FadeInTime,
            double? FadeOutTime);

        private readonly record struct FadeMotionKey(float Time, float Value, float InSlope, float OutSlope);

        public static Live2DExportResult ExportModels(
            IReadOnlyList<SerializedFile> assetsFiles,
            string outputRoot,
            CancellationToken cancellationToken = default)
            => ExportModels(assetsFiles, outputRoot, inputPath: null, cancellationToken);

        public static Live2DExportResult ExportModels(
            IReadOnlyList<SerializedFile> assetsFiles,
            string outputRoot,
            string? inputPath,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(assetsFiles);
            if (string.IsNullOrWhiteSpace(outputRoot)) throw new ArgumentException("Output directory is required.", nameof(outputRoot));

            var sw = Stopwatch.StartNew();
            Directory.CreateDirectory(outputRoot);

            var containers = BuildContainerMap(assetsFiles);
            var allObjects = assetsFiles.SelectMany(static f => f.SnapshotObjects()).ToList();
            var (mocCandidates, invalidCandidates) = DiscoverMoc3Models(allObjects, containers);

            var summaries = new List<Live2DModelExportSummary>();
            var diagnostics = new List<ExportDiagnostic>();
            var missingDeps = new List<string>();
            int exportedCount = 0;
            int partialCount = 0;
            int failedCount = 0;

            foreach (var invalid in invalidCandidates)
            {
                failedCount++;
                diagnostics.Add(new ExportDiagnostic
                {
                    Severity = ExportDiagnosticSeverity.Error,
                    Outcome = ExportItemOutcome.Failed,
                    Code = invalid.Code,
                    AssetName = invalid.ModelName,
                    AssetType = "Live2D",
                    SourceFile = invalid.SourceFile,
                    PathId = invalid.PathId,
                    FieldOrResource = "Moc3",
                    Message = invalid.Error
                });
            }

            if (mocCandidates.Count == 0 && failedCount == 0)
            {
                diagnostics.Add(new ExportDiagnostic
                {
                    Severity = ExportDiagnosticSeverity.Warning,
                    Outcome = ExportItemOutcome.Skipped,
                    Code = "NoLive2DModelsFound",
                    AssetType = "Live2D",
                    Message = "No Live2D Cubism (.moc3 / CubismMoc) assets were found in the loaded files."
                });
            }

            var basePathHashLookup = BuildTransformPathHashLookup(allObjects);
            var knownPrefixes = mocCandidates
                .Select(static m => m.GroupPrefix)
                .Where(static p => !string.IsNullOrEmpty(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var usedModelDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var moc in mocCandidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var summary = ExportSingleModel(
                        moc,
                        mocCandidates.Count,
                        knownPrefixes,
                        allObjects,
                        containers,
                        basePathHashLookup,
                        outputRoot,
                        usedModelDirs,
                        diagnostics,
                        missingDeps,
                        cancellationToken);
                    summaries.Add(summary);
                    if (summary.MissingComponents.Count > 0 || summary.Warnings.Count > 0)
                    {
                        partialCount++;
                    }
                    else
                    {
                        exportedCount++;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failedCount++;
                    diagnostics.Add(new ExportDiagnostic
                    {
                        Severity = ExportDiagnosticSeverity.Error,
                        Outcome = ExportItemOutcome.Failed,
                        Code = "Live2DExportFailed",
                        AssetName = moc.ModelName,
                        AssetType = "Live2D",
                        SourceFile = moc.SourceFile,
                        PathId = moc.PathId,
                        Message = $"Failed to export Live2D model '{moc.ModelName}': {ex.Message}"
                    });
                }
            }

            sw.Stop();
            var status = ExportReport.ComputeOutcomeStatus(exportedCount, skippedCount: 0, partialCount: partialCount, failedCount: failedCount);
            if (mocCandidates.Count == 0 && failedCount == 0)
            {
                status = ExportOutcomeStatus.Completed;
            }

            var identity = ExportBuildIdentity.Resolve();
            var report = new ExportReport
            {
                Operation = "export-live2d",
                Status = status,
                ExporterVersion = identity.DisplayVersion,
                CommitHash = identity.CommitHash,
                BuildChannel = identity.BuildChannel,
                InputPath = string.IsNullOrWhiteSpace(inputPath) ? string.Empty : Path.GetFullPath(inputPath),
                OutputDirectory = Path.GetFullPath(outputRoot),
                ElapsedMs = sw.ElapsedMilliseconds,
                Options = new SortedDictionary<string, string>(StringComparer.Ordinal)
                {
                    ["format"] = "cubism3"
                },
                ExportedCount = exportedCount + partialCount,
                PartialCount = partialCount,
                FailedCount = failedCount,
                MissingDependencies = missingDeps.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(static s => s, StringComparer.OrdinalIgnoreCase).ToList(),
                Diagnostics = diagnostics
            };

            return new Live2DExportResult
            {
                Models = summaries,
                Report = report
            };
        }

        /// <summary>
        /// Converts a Cubism SDK for Unity fade motion MonoBehaviour dictionary (CubismFadeMotionData)
        /// into a standard Cubism Version 3 .motion3.json document supporting Linear, Bezier, Stepped,
        /// and InverseStepped segment encodings.
        /// </summary>
        public static bool TryConvertFadeMotionDictionary(
            IDictionary<string, object?> dict,
            out string motion3Json,
            out string? motionName,
            out string? error)
        {
            motion3Json = string.Empty;
            motionName = null;
            error = null;

            if (dict == null)
            {
                error = "Fade motion dictionary is null.";
                return false;
            }

            var paramIds = CubismPhysicsAndExpressionConverter.ReadList(dict, "ParameterIds")
                ?? CubismPhysicsAndExpressionConverter.ReadList(dict, "_parameterIds");
            var paramCurves = CubismPhysicsAndExpressionConverter.ReadList(dict, "ParameterCurves")
                ?? CubismPhysicsAndExpressionConverter.ReadList(dict, "_parameterCurves");

            var partIds = CubismPhysicsAndExpressionConverter.ReadList(dict, "PartIds")
                ?? CubismPhysicsAndExpressionConverter.ReadList(dict, "_partIds");
            var partCurves = CubismPhysicsAndExpressionConverter.ReadList(dict, "PartCurves")
                ?? CubismPhysicsAndExpressionConverter.ReadList(dict, "_partCurves");

            if ((paramIds == null || paramCurves == null) && (partIds == null || partCurves == null))
            {
                error = "Dictionary does not contain CubismFadeMotionData ParameterIds/ParameterCurves.";
                return false;
            }

            motionName = CubismPhysicsAndExpressionConverter.ReadString(dict, "MotionName");
            if (string.IsNullOrWhiteSpace(motionName))
            {
                motionName = CubismPhysicsAndExpressionConverter.ReadString(dict, "_motionName");
            }
            if (string.IsNullOrWhiteSpace(motionName))
            {
                motionName = CubismPhysicsAndExpressionConverter.ReadString(dict, "m_Name");
            }
            motionName = StripCubismSuffix(motionName, ".motion3");

            double declaredLength = CubismPhysicsAndExpressionConverter.ReadDouble(
                dict,
                "MotionLength",
                CubismPhysicsAndExpressionConverter.ReadDouble(dict, "_motionLength", 0.0));
            double fps = CubismPhysicsAndExpressionConverter.ReadDouble(
                dict,
                "Fps",
                CubismPhysicsAndExpressionConverter.ReadDouble(dict, "_fps", 30.0));
            bool loop = CubismPhysicsAndExpressionConverter.ReadBool(
                dict,
                "Loop",
                CubismPhysicsAndExpressionConverter.ReadBool(dict, "_loop", false));

            var paramFadeIns = CubismPhysicsAndExpressionConverter.ReadList(dict, "ParameterFadeInTimes")
                ?? CubismPhysicsAndExpressionConverter.ReadList(dict, "_parameterFadeInTimes");
            var paramFadeOuts = CubismPhysicsAndExpressionConverter.ReadList(dict, "ParameterFadeOutTimes")
                ?? CubismPhysicsAndExpressionConverter.ReadList(dict, "_parameterFadeOutTimes");

            var curves = new List<CubismMotionCurve>();
            double maxDuration = Math.Max(0.0, declaredLength);

            if (paramIds != null && paramCurves != null)
            {
                int count = Math.Min(paramIds.Count, paramCurves.Count);
                for (int i = 0; i < count; i++)
                {
                    string id = paramIds[i]?.ToString()?.Trim() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(id)) continue;

                    var keys = ExtractFadeCurveKeys(paramCurves[i]);
                    if (keys.Length == 0) continue;

                    if (keys[^1].Time > maxDuration) maxDuration = keys[^1].Time;
                    var built = BuildFadeSegments(keys);
                    double? fadeIn = TryReadOptionalFadeTime(paramFadeIns, i);
                    double? fadeOut = TryReadOptionalFadeTime(paramFadeOuts, i);

                    curves.Add(new CubismMotionCurve(
                        Target: "Parameter",
                        Id: id,
                        Segments: built.Segments,
                        SegmentCount: built.SegmentCount,
                        PointCount: built.PointCount,
                        FadeInTime: fadeIn,
                        FadeOutTime: fadeOut));
                }
            }

            if (partIds != null && partCurves != null)
            {
                int count = Math.Min(partIds.Count, partCurves.Count);
                for (int i = 0; i < count; i++)
                {
                    string id = partIds[i]?.ToString()?.Trim() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(id)) continue;

                    var keys = ExtractFadeCurveKeys(partCurves[i]);
                    if (keys.Length == 0) continue;

                    if (keys[^1].Time > maxDuration) maxDuration = keys[^1].Time;
                    var built = BuildFadeSegments(keys);
                    curves.Add(new CubismMotionCurve(
                        Target: "PartOpacity",
                        Id: id,
                        Segments: built.Segments,
                        SegmentCount: built.SegmentCount,
                        PointCount: built.PointCount));
                }
            }

            if (curves.Count == 0)
            {
                error = "CubismFadeMotionData contains no valid parameter or part curves.";
                return false;
            }

            motion3Json = CubismMotion3Converter.SerializeMotion3Json(maxDuration, fps > 0.0 ? fps : 30.0, loop, curves);
            return true;
        }

        private static Live2DModelExportSummary ExportSingleModel(
            MocCandidate moc,
            int totalMocCount,
            IReadOnlyList<string> knownPrefixes,
            IReadOnlyList<Object> allObjects,
            IReadOnlyDictionary<Object, string> containers,
            IReadOnlyDictionary<uint, string> basePathHashLookup,
            string outputRoot,
            HashSet<string> usedModelDirs,
            List<ExportDiagnostic> diagnostics,
            List<string> missingDeps,
            CancellationToken cancellationToken)
        {
            string baseSafeName = SanitizeFileName(moc.ModelName);
            string safeDirName = MakeUniqueName(baseSafeName, usedModelDirs);
            string modelDir = Path.Combine(outputRoot, safeDirName);
            Directory.CreateDirectory(modelDir);

            var warnings = new List<string>();
            var missingComponents = new List<string>();

            // Inspect Cubism 3/4/5.x model structure & capabilities
            Live2DInteractiveEvaluator.TryInspectMoc3Capabilities(moc.MocBytes, out var capabilities, out _);
            CubismMoc3ModelReader.TryReadModel(moc.MocBytes, out var parsedMocModel, out _);

            if (!moc.Header.IsVerifiedVersion && !string.IsNullOrWhiteSpace(moc.Header.Warning))
            {
                warnings.Add(moc.Header.Warning!);
                diagnostics.Add(new ExportDiagnostic
                {
                    Severity = ExportDiagnosticSeverity.Warning,
                    Outcome = ExportItemOutcome.Partial,
                    Code = "UnverifiedCubismVersion",
                    AssetName = moc.ModelName,
                    AssetType = "Live2D",
                    SourceFile = moc.SourceFile,
                    PathId = moc.PathId,
                    FieldOrResource = $"MOC3 v{moc.Header.FormatVersion}",
                    Message = moc.Header.Warning!
                });
            }

            // 1) Write .moc3
            string mocFileName = $"{baseSafeName}.moc3";
            string mocPath = Path.Combine(modelDir, mocFileName);
            File.WriteAllBytes(mocPath, moc.MocBytes);

            bool BelongsToModel(Object obj)
            {
                if (!string.IsNullOrEmpty(moc.GroupPrefix))
                {
                    if (containers.TryGetValue(obj, out var container) && !string.IsNullOrEmpty(container))
                    {
                        return container.StartsWith(moc.GroupPrefix, StringComparison.OrdinalIgnoreCase);
                    }
                    return false;
                }

                if (totalMocCount <= 1)
                {
                    return true;
                }

                if (containers.TryGetValue(obj, out var c) && !string.IsNullOrEmpty(c))
                {
                    for (int i = 0; i < knownPrefixes.Count; i++)
                    {
                        if (c.StartsWith(knownPrefixes[i], StringComparison.OrdinalIgnoreCase))
                        {
                            return false;
                        }
                    }
                }

                return moc.OwnerFile == null || obj.assetsFile == null || ReferenceEquals(obj.assetsFile, moc.OwnerFile);
            }

            // 1b) Inspect any existing .model3.json in the model group for declared references, Groups, and HitAreas
            var sourceManifest = TryParseSourceModel3Manifest(allObjects, BelongsToModel, containers, moc, warnings, diagnostics);

            // 2) Export textures in deterministic slot order & diagnose missing/undecodable slots
            var textureRelPaths = ExportModelTextures(
                moc,
                allObjects,
                BelongsToModel,
                containers,
                sourceManifest,
                capabilities,
                modelDir,
                warnings,
                missingComponents,
                missingDeps,
                diagnostics,
                cancellationToken);

            // 3) Export physics (.physics3.json)
            string? physicsRelPath = ExportPhysics(
                moc,
                allObjects,
                BelongsToModel,
                containers,
                modelDir,
                baseSafeName,
                warnings,
                diagnostics);

            if (physicsRelPath == null)
            {
                missingComponents.Add("Physics");
                missingDeps.Add($"{moc.ModelName}:Physics");
                diagnostics.Add(new ExportDiagnostic
                {
                    Severity = ExportDiagnosticSeverity.Warning,
                    Outcome = ExportItemOutcome.Partial,
                    Code = "Live2DMissingPhysics",
                    AssetName = moc.ModelName,
                    AssetType = "Live2D",
                    SourceFile = moc.SourceFile,
                    PathId = moc.PathId,
                    FieldOrResource = sourceManifest?.Physics ?? "Physics",
                    Message = sourceManifest?.Physics != null
                        ? $"Live2D model '{moc.ModelName}' references physics '{sourceManifest.Physics}', which was not found in the loaded assets."
                        : $"Live2D model '{moc.ModelName}' has no physics (.physics3.json / CubismPhysicsController) asset."
                });
            }

            // 4) Optional Pose / DisplayInfo (.cdi3.json) / UserData (.userdata3.json)
            string? poseRelPath = TryWriteOptionalCubismJsonAsset(
                allObjects, BelongsToModel, containers, ".pose3", modelDir, $"{baseSafeName}.pose3.json",
                moc, warnings, diagnostics, out _);
            string? cdiRelPath = TryWriteOptionalCubismJsonAsset(
                allObjects, BelongsToModel, containers, ".cdi3", modelDir, $"{baseSafeName}.cdi3.json",
                moc, warnings, diagnostics, out var cdiJsonText);
            string? userDataRelPath = TryWriteOptionalCubismJsonAsset(
                allObjects, BelongsToModel, containers, ".userdata3", modelDir, $"{baseSafeName}.userdata3.json",
                moc, warnings, diagnostics, out _);

            DiagnoseMissingReferencedOptionalAsset(sourceManifest?.Pose, poseRelPath, "Pose", moc, missingComponents, missingDeps, warnings, diagnostics);
            DiagnoseMissingReferencedOptionalAsset(sourceManifest?.DisplayInfo, cdiRelPath, "DisplayInfo", moc, missingComponents, missingDeps, warnings, diagnostics);
            DiagnoseMissingReferencedOptionalAsset(sourceManifest?.UserData, userDataRelPath, "UserData", moc, missingComponents, missingDeps, warnings, diagnostics);

            // Extract CDI parameter/part IDs (used to enrich AnimationClip CRC lookup & Groups inference)
            var (cdiParamIds, cdiPartIds) = ExtractDisplayInfoIds(cdiJsonText);

            // 5) Export expressions (.exp3.json)
            var expressionEntries = ExportExpressions(
                moc,
                allObjects,
                BelongsToModel,
                containers,
                sourceManifest,
                modelDir,
                warnings,
                missingComponents,
                missingDeps,
                diagnostics);

            if (expressionEntries.Count == 0)
            {
                missingComponents.Add("Expressions");
                missingDeps.Add($"{moc.ModelName}:Expressions");
                diagnostics.Add(new ExportDiagnostic
                {
                    Severity = ExportDiagnosticSeverity.Warning,
                    Outcome = ExportItemOutcome.Partial,
                    Code = "Live2DMissingExpressions",
                    AssetName = moc.ModelName,
                    AssetType = "Live2D",
                    SourceFile = moc.SourceFile,
                    PathId = moc.PathId,
                    FieldOrResource = "Expressions",
                    Message = $"Live2D model '{moc.ModelName}' has no expression (.exp3.json) assets."
                });
            }

            // 6) Export motions (.motion3.json) from TextAssets, AnimationClips, and CubismFadeMotionData MonoBehaviours
            var modelPathHashLookup = BuildModelPathHashLookup(basePathHashLookup, parsedMocModel, cdiParamIds, cdiPartIds);
            var motionEntries = ExportMotions(
                moc,
                allObjects,
                BelongsToModel,
                containers,
                modelPathHashLookup,
                modelDir,
                warnings,
                diagnostics,
                cancellationToken);

            if (motionEntries.Count == 0)
            {
                missingComponents.Add("Motions");
                missingDeps.Add($"{moc.ModelName}:Motions");
                diagnostics.Add(new ExportDiagnostic
                {
                    Severity = ExportDiagnosticSeverity.Warning,
                    Outcome = ExportItemOutcome.Partial,
                    Code = "Live2DMissingMotions",
                    AssetName = moc.ModelName,
                    AssetType = "Live2D",
                    SourceFile = moc.SourceFile,
                    PathId = moc.PathId,
                    FieldOrResource = "Motions",
                    Message = $"Live2D model '{moc.ModelName}' has no motion (.motion3.json / AnimationClip / CubismFadeMotionData) assets."
                });
            }

            // 7) Build Groups (EyeBlink, LipSync, plus any source manifest groups) & HitAreas
            var (groupsArray, eyeBlinkIds, lipSyncIds) = BuildModelGroups(sourceManifest, parsedMocModel, cdiParamIds);
            var hitAreas = CollectHitAreas(sourceManifest, parsedMocModel, allObjects, BelongsToModel);

            // 8) Build Motions dictionary in .model3.json (preserving declared groups & diagnosing missing referenced motions)
            var motionsJsonObj = BuildModelMotionsJson(
                moc,
                motionEntries,
                sourceManifest,
                missingComponents,
                missingDeps,
                warnings,
                diagnostics);

            if (missingComponents.Count > 0)
            {
                diagnostics.Add(new ExportDiagnostic
                {
                    Severity = ExportDiagnosticSeverity.Info,
                    Outcome = ExportItemOutcome.Partial,
                    Code = "Live2DMissingOptionalComponents",
                    AssetName = moc.ModelName,
                    AssetType = "Live2D",
                    SourceFile = moc.SourceFile,
                    PathId = moc.PathId,
                    Message = $"Live2D model '{moc.ModelName}' exported without: {string.Join(", ", missingComponents)}."
                });
            }

            // 9) Write consumable Cubism 3/4/5 .model3.json
            var fileRefs = new JsonObject
            {
                ["Moc"] = mocFileName,
                ["Textures"] = new JsonArray(textureRelPaths.Select(static t => (JsonNode)JsonValue.Create(t)!).ToArray())
            };
            if (physicsRelPath != null) fileRefs["Physics"] = physicsRelPath;
            if (poseRelPath != null) fileRefs["Pose"] = poseRelPath;
            if (cdiRelPath != null) fileRefs["DisplayInfo"] = cdiRelPath;
            if (userDataRelPath != null) fileRefs["UserData"] = userDataRelPath;

            if (expressionEntries.Count > 0)
            {
                var expArray = new JsonArray();
                foreach (var (name, rel) in expressionEntries)
                {
                    expArray.Add(new JsonObject
                    {
                        ["Name"] = name,
                        ["File"] = rel
                    });
                }
                fileRefs["Expressions"] = expArray;
            }

            if (motionsJsonObj != null)
            {
                fileRefs["Motions"] = motionsJsonObj;
            }

            var hitAreasArray = new JsonArray();
            foreach (var hitArea in hitAreas)
            {
                hitAreasArray.Add(new JsonObject
                {
                    ["Id"] = hitArea.Id,
                    ["Name"] = hitArea.Name
                });
            }

            var model3Root = new JsonObject
            {
                ["Version"] = 3,
                ["FileReferences"] = fileRefs,
                ["Groups"] = groupsArray,
                ["HitAreas"] = hitAreasArray
            };

            string model3Path = Path.Combine(modelDir, $"{baseSafeName}.model3.json");
            File.WriteAllText(model3Path, model3Root.ToJsonString(JsonOptions), Encoding.UTF8);

            return new Live2DModelExportSummary
            {
                ModelName = moc.ModelName,
                OutputDirectory = modelDir,
                Model3JsonPath = model3Path,
                Moc3Path = mocPath,
                Moc3Header = moc.Header,
                Capabilities = capabilities,
                TexturePaths = textureRelPaths.Select(r => Path.Combine(modelDir, r)).ToList(),
                MotionPaths = motionEntries.Select(m => Path.Combine(modelDir, m.RelPath)).ToList(),
                ExpressionPaths = expressionEntries.Select(e => Path.Combine(modelDir, e.RelPath)).ToList(),
                PhysicsPath = physicsRelPath != null ? Path.Combine(modelDir, physicsRelPath) : null,
                PosePath = poseRelPath != null ? Path.Combine(modelDir, poseRelPath) : null,
                DisplayInfoPath = cdiRelPath != null ? Path.Combine(modelDir, cdiRelPath) : null,
                UserDataPath = userDataRelPath != null ? Path.Combine(modelDir, userDataRelPath) : null,
                EyeBlinkParameterIds = eyeBlinkIds,
                LipSyncParameterIds = lipSyncIds,
                HitAreas = hitAreas,
                MissingComponents = missingComponents,
                Warnings = warnings
            };
        }

        private static List<string> ExportModelTextures(
            MocCandidate moc,
            IReadOnlyList<Object> allObjects,
            Func<Object, bool> belongs,
            IReadOnlyDictionary<Object, string> containers,
            SourceModel3Manifest? sourceManifest,
            CubismMoc3Capabilities? capabilities,
            string modelDir,
            List<string> warnings,
            List<string> missingComponents,
            List<string> missingDeps,
            List<ExportDiagnostic> diagnostics,
            CancellationToken cancellationToken)
        {
            var textureRelPaths = new List<string>();
            var candidateTextures = allObjects.OfType<Texture2D>().Where(t => belongs(t)).ToList();

            var orderedTextures = new List<Texture2D>();
            var usedTextures = new HashSet<Texture2D>(ReferenceEqualityComparer.Instance);

            if (sourceManifest != null && sourceManifest.Textures.Count > 0)
            {
                for (int slotIdx = 0; slotIdx < sourceManifest.Textures.Count; slotIdx++)
                {
                    string declaredRef = sourceManifest.Textures[slotIdx];
                    var matched = MatchTextureForReference(candidateTextures, usedTextures, containers, declaredRef, slotIdx);
                    if (matched != null)
                    {
                        usedTextures.Add(matched);
                        orderedTextures.Add(matched);
                    }
                    else
                    {
                        string shortName = Path.GetFileName(declaredRef);
                        string msg = $"Live2D model '{moc.ModelName}' references texture '{declaredRef}' (slot {slotIdx}), which was not found in the loaded assets.";
                        warnings.Add(msg);
                        missingComponents.Add($"Texture:{shortName}");
                        missingDeps.Add($"{moc.ModelName}:Texture:{declaredRef}");
                        diagnostics.Add(new ExportDiagnostic
                        {
                            Severity = ExportDiagnosticSeverity.Warning,
                            Outcome = ExportItemOutcome.Partial,
                            Code = "Live2DMissingReferencedTexture",
                            AssetName = moc.ModelName,
                            AssetType = "Live2D",
                            SourceFile = moc.SourceFile,
                            PathId = moc.PathId,
                            FieldOrResource = declaredRef,
                            Message = msg
                        });
                    }
                }
            }

            var remainingTextures = candidateTextures
                .Where(t => !usedTextures.Contains(t))
                .OrderBy(t => GetTextureSortKey(t, containers))
                .ToList();
            orderedTextures.AddRange(remainingTextures);

            if (orderedTextures.Count > 0)
            {
                string texDir = Path.Combine(modelDir, "textures");
                Directory.CreateDirectory(texDir);
                for (int i = 0; i < orderedTextures.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var tex = orderedTextures[i];
                    using var image = tex.ConvertToImage(flip: true);
                    if (image == null)
                    {
                        string msg = $"Texture '{tex.m_Name}' (PathID {tex.m_PathID}) could not be decoded for Live2D model '{moc.ModelName}'.";
                        warnings.Add(msg);
                        missingDeps.Add($"{moc.ModelName}:Texture:{tex.m_Name}");
                        diagnostics.Add(new ExportDiagnostic
                        {
                            Severity = ExportDiagnosticSeverity.Warning,
                            Outcome = ExportItemOutcome.Partial,
                            Code = "Live2DTextureDecodeFailed",
                            AssetName = tex.m_Name,
                            AssetType = "Texture2D",
                            SourceFile = tex.assetsFile?.fileName ?? moc.SourceFile,
                            PathId = tex.m_PathID,
                            FieldOrResource = tex.m_Name,
                            Message = msg
                        });
                        continue;
                    }

                    string fileName = $"texture_{textureRelPaths.Count:D2}.png";
                    string fullPath = Path.Combine(texDir, fileName);
                    using (var fs = File.Create(fullPath))
                    {
                        image.WriteToStream(fs, ImageFormat.Png);
                    }
                    textureRelPaths.Add($"textures/{fileName}");
                }
            }

            if (textureRelPaths.Count == 0)
            {
                if (!missingComponents.Contains("Textures", StringComparer.OrdinalIgnoreCase))
                {
                    missingComponents.Add("Textures");
                }
                missingDeps.Add($"{moc.ModelName}:Textures");
                diagnostics.Add(new ExportDiagnostic
                {
                    Severity = ExportDiagnosticSeverity.Warning,
                    Outcome = ExportItemOutcome.Partial,
                    Code = "Live2DMissingTextures",
                    AssetName = moc.ModelName,
                    AssetType = "Live2D",
                    SourceFile = moc.SourceFile,
                    PathId = moc.PathId,
                    FieldOrResource = "Textures",
                    Message = $"Live2D model '{moc.ModelName}' has no decodable textures in its model group."
                });
            }
            else if (capabilities != null && capabilities.HasDecodedGeometry && capabilities.MaxReferencedTextureIndex >= textureRelPaths.Count)
            {
                int requiredSlots = capabilities.MaxReferencedTextureIndex + 1;
                string msg = $"Live2D model '{moc.ModelName}' drawables reference texture slot {capabilities.MaxReferencedTextureIndex} ({requiredSlots} texture(s) required), but only {textureRelPaths.Count} texture(s) were exported.";
                warnings.Add(msg);
                missingComponents.Add("TextureSlots");
                missingDeps.Add($"{moc.ModelName}:TextureSlot:{capabilities.MaxReferencedTextureIndex}");
                diagnostics.Add(new ExportDiagnostic
                {
                    Severity = ExportDiagnosticSeverity.Warning,
                    Outcome = ExportItemOutcome.Partial,
                    Code = "Live2DMissingTextureSlot",
                    AssetName = moc.ModelName,
                    AssetType = "Live2D",
                    SourceFile = moc.SourceFile,
                    PathId = moc.PathId,
                    FieldOrResource = $"texture_{capabilities.MaxReferencedTextureIndex:D2}",
                    Message = msg
                });
            }

            return textureRelPaths;
        }

        private static Texture2D? MatchTextureForReference(
            List<Texture2D> candidates,
            HashSet<Texture2D> used,
            IReadOnlyDictionary<Object, string> containers,
            string declaredRef,
            int slotIndex)
        {
            string normalizedRef = declaredRef.Replace('\\', '/').TrimStart('/');
            string refStem = Path.GetFileNameWithoutExtension(normalizedRef);

            foreach (var tex in candidates)
            {
                if (used.Contains(tex)) continue;
                if (containers.TryGetValue(tex, out var c)
                    && c.Replace('\\', '/').EndsWith(normalizedRef, StringComparison.OrdinalIgnoreCase))
                {
                    return tex;
                }
            }

            foreach (var tex in candidates)
            {
                if (used.Contains(tex)) continue;
                if (string.Equals(tex.m_Name, refStem, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Path.GetFileNameWithoutExtension(tex.m_Name), refStem, StringComparison.OrdinalIgnoreCase))
                {
                    return tex;
                }
            }

            if (TryExtractTextureSlotIndex(refStem, out int expectedSlot))
            {
                foreach (var tex in candidates)
                {
                    if (used.Contains(tex)) continue;
                    if (TryExtractTextureSlotIndex(tex.m_Name, out int candidateSlot) && candidateSlot == expectedSlot)
                    {
                        return tex;
                    }
                }
            }

            _ = slotIndex;
            return null;
        }

        private static (int HasSlotRank, int SlotIndex, string Name, long PathId) GetTextureSortKey(
            Texture2D tex,
            IReadOnlyDictionary<Object, string> containers)
        {
            string candidate = tex.m_Name;
            if (string.IsNullOrWhiteSpace(candidate) && containers.TryGetValue(tex, out var c))
            {
                candidate = Path.GetFileNameWithoutExtension(c);
            }

            if (TryExtractTextureSlotIndex(candidate, out int slot))
            {
                return (0, slot, candidate ?? string.Empty, tex.m_PathID);
            }

            return (1, int.MaxValue, candidate ?? string.Empty, tex.m_PathID);
        }

        private static bool TryExtractTextureSlotIndex(string? name, out int slot)
        {
            slot = 0;
            if (string.IsNullOrWhiteSpace(name)) return false;
            string stem = Path.GetFileNameWithoutExtension(name.Trim());
            if (string.IsNullOrEmpty(stem)) return false;

            var texMatch = TextureSlotRegex.Match(stem);
            if (texMatch.Success && int.TryParse(texMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out slot))
            {
                return true;
            }

            var trailing = TrailingDigitsRegex.Match(stem);
            if (trailing.Success && int.TryParse(trailing.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out slot))
            {
                return true;
            }

            return false;
        }

        private static string? ExportPhysics(
            MocCandidate moc,
            IReadOnlyList<Object> allObjects,
            Func<Object, bool> belongs,
            IReadOnlyDictionary<Object, string> containers,
            string modelDir,
            string safeName,
            List<string> warnings,
            List<ExportDiagnostic> diagnostics)
        {
            foreach (var ta in allObjects.OfType<TextAsset>().Where(ta => belongs(ta)))
            {
                string c = containers.GetValueOrDefault(ta, ta.m_Name);
                if (HasCubismJsonSuffix(c, ta.m_Name, ".physics3"))
                {
                    if (CubismPhysicsAndExpressionConverter.TryValidateRawCubismJson(ta.m_Script, out var rawJson))
                    {
                        string rel = $"{safeName}.physics3.json";
                        File.WriteAllText(Path.Combine(modelDir, rel), rawJson, Encoding.UTF8);
                        return rel;
                    }

                    RecordInvalidCubismJson(moc, ta, "Physics", warnings, diagnostics);
                }
            }

            foreach (var mb in allObjects.OfType<MonoBehaviour>().Where(mb => belongs(mb)))
            {
                if (CubismPhysicsAndExpressionConverter.TryConvertPhysics(mb, out var physJson, out _))
                {
                    string rel = $"{safeName}.physics3.json";
                    File.WriteAllText(Path.Combine(modelDir, rel), physJson, Encoding.UTF8);
                    return rel;
                }
            }

            return null;
        }

        private static List<(string Name, string RelPath)> ExportExpressions(
            MocCandidate moc,
            IReadOnlyList<Object> allObjects,
            Func<Object, bool> belongs,
            IReadOnlyDictionary<Object, string> containers,
            SourceModel3Manifest? sourceManifest,
            string modelDir,
            List<string> warnings,
            List<string> missingComponents,
            List<string> missingDeps,
            List<ExportDiagnostic> diagnostics)
        {
            var expressionEntries = new List<(string Name, string RelPath)>();
            string expDir = Path.Combine(modelDir, "expressions");
            var usedExpNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var ta in allObjects.OfType<TextAsset>().Where(ta => belongs(ta)).OrderBy(static t => t.m_Name, StringComparer.OrdinalIgnoreCase))
            {
                string c = containers.GetValueOrDefault(ta, ta.m_Name);
                if (HasCubismJsonSuffix(c, ta.m_Name, ".exp3"))
                {
                    if (CubismPhysicsAndExpressionConverter.TryValidateRawCubismJson(ta.m_Script, out var rawJson))
                    {
                        Directory.CreateDirectory(expDir);
                        string expName = StripCubismSuffix(ta.m_Name, ".exp3");
                        string uniqueName = MakeUniqueName(SanitizeFileName(expName), usedExpNames);
                        string rel = $"expressions/{uniqueName}.exp3.json";
                        File.WriteAllText(Path.Combine(modelDir, rel), rawJson, Encoding.UTF8);
                        expressionEntries.Add((uniqueName, rel));
                    }
                    else
                    {
                        RecordInvalidCubismJson(moc, ta, "Expression", warnings, diagnostics);
                    }
                }
            }

            foreach (var mb in allObjects.OfType<MonoBehaviour>().Where(mb => belongs(mb)).OrderBy(static m => m.m_Name, StringComparer.OrdinalIgnoreCase))
            {
                if (CubismPhysicsAndExpressionConverter.TryConvertExpression(mb, out var expJson, out _))
                {
                    string rawName = string.IsNullOrWhiteSpace(mb.m_Name) ? $"expression_{mb.m_PathID}" : StripCubismSuffix(mb.m_Name, ".exp3");
                    string sanitized = SanitizeFileName(rawName);
                    if (usedExpNames.Contains(sanitized))
                    {
                        continue;
                    }
                    Directory.CreateDirectory(expDir);
                    string uniqueName = MakeUniqueName(sanitized, usedExpNames);
                    string rel = $"expressions/{uniqueName}.exp3.json";
                    File.WriteAllText(Path.Combine(modelDir, rel), expJson, Encoding.UTF8);
                    expressionEntries.Add((uniqueName, rel));
                }
            }

            if (sourceManifest != null && sourceManifest.Expressions.Count > 0)
            {
                foreach (var (declName, declFile) in sourceManifest.Expressions)
                {
                    string expectedStem = StripCubismSuffix(Path.GetFileName(declFile), ".exp3");
                    bool found = expressionEntries.Any(e =>
                        string.Equals(e.Name, declName, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(e.Name, expectedStem, StringComparison.OrdinalIgnoreCase));
                    if (!found)
                    {
                        string msg = $"Live2D model '{moc.ModelName}' references expression '{declName}' ('{declFile}'), which was not found.";
                        warnings.Add(msg);
                        missingComponents.Add($"Expression:{declName}");
                        missingDeps.Add($"{moc.ModelName}:Expression:{declFile}");
                        diagnostics.Add(new ExportDiagnostic
                        {
                            Severity = ExportDiagnosticSeverity.Warning,
                            Outcome = ExportItemOutcome.Partial,
                            Code = "Live2DMissingReferencedAsset",
                            AssetName = moc.ModelName,
                            AssetType = "Live2D",
                            SourceFile = moc.SourceFile,
                            PathId = moc.PathId,
                            FieldOrResource = declFile,
                            Message = msg
                        });
                    }
                }
            }

            return expressionEntries;
        }

        private static List<ExportedMotionEntry> ExportMotions(
            MocCandidate moc,
            IReadOnlyList<Object> allObjects,
            Func<Object, bool> belongs,
            IReadOnlyDictionary<Object, string> containers,
            IReadOnlyDictionary<uint, string> pathHashLookup,
            string modelDir,
            List<string> warnings,
            List<ExportDiagnostic> diagnostics,
            CancellationToken cancellationToken)
        {
            var motionEntries = new List<ExportedMotionEntry>();
            string motionDir = Path.Combine(modelDir, "motions");
            var usedMotionNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1) Raw .motion3.json TextAssets
            foreach (var ta in allObjects.OfType<TextAsset>().Where(ta => belongs(ta)).OrderBy(static t => t.m_Name, StringComparer.OrdinalIgnoreCase))
            {
                string c = containers.GetValueOrDefault(ta, ta.m_Name);
                if (HasCubismJsonSuffix(c, ta.m_Name, ".motion3"))
                {
                    if (CubismPhysicsAndExpressionConverter.TryValidateRawCubismJson(ta.m_Script, out var rawJson))
                    {
                        Directory.CreateDirectory(motionDir);
                        string motionName = StripCubismSuffix(ta.m_Name, ".motion3");
                        string uniqueName = MakeUniqueName(SanitizeFileName(motionName), usedMotionNames);
                        string rel = $"motions/{uniqueName}.motion3.json";
                        File.WriteAllText(Path.Combine(modelDir, rel), rawJson, Encoding.UTF8);
                        motionEntries.Add(new ExportedMotionEntry(uniqueName, rel, FadeInTime: null, FadeOutTime: null));
                    }
                    else
                    {
                        RecordInvalidCubismJson(moc, ta, "Motion", warnings, diagnostics);
                    }
                }
            }

            // 2) Unity AnimationClips
            foreach (var clip in allObjects.OfType<AnimationClip>().Where(c => belongs(c)).OrderBy(static c => c.m_Name, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (CubismMotion3Converter.TryConvertAnimationClip(clip, pathHashLookup, out var motionJson, out _))
                {
                    Directory.CreateDirectory(motionDir);
                    string motionName = string.IsNullOrWhiteSpace(clip.m_Name) ? $"motion_{clip.m_PathID}" : StripCubismSuffix(clip.m_Name, ".motion3");
                    string uniqueName = MakeUniqueName(SanitizeFileName(motionName), usedMotionNames);
                    string rel = $"motions/{uniqueName}.motion3.json";
                    File.WriteAllText(Path.Combine(modelDir, rel), motionJson, Encoding.UTF8);
                    motionEntries.Add(new ExportedMotionEntry(uniqueName, rel, FadeInTime: null, FadeOutTime: null));
                }
            }

            // 3) CubismFadeMotionData MonoBehaviours (skip duplicates already exported by name)
            foreach (var mb in allObjects.OfType<MonoBehaviour>().Where(mb => belongs(mb)).OrderBy(static m => m.m_Name, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dict = CubismPhysicsAndExpressionConverter.TryReadMonoBehaviourDict(mb);
                if (dict == null) continue;

                if (TryConvertFadeMotionDictionary(dict, out var fadeMotionJson, out var fadeName, out _))
                {
                    string resolvedName = !string.IsNullOrWhiteSpace(fadeName)
                        ? fadeName!
                        : (string.IsNullOrWhiteSpace(mb.m_Name) ? $"motion_{mb.m_PathID}" : StripCubismSuffix(mb.m_Name, ".motion3"));
                    string sanitized = SanitizeFileName(resolvedName);
                    if (usedMotionNames.Contains(sanitized))
                    {
                        continue;
                    }

                    double? fadeIn = TryReadOptionalFadeScalar(dict, "FadeInTime", "_fadeInTime");
                    double? fadeOut = TryReadOptionalFadeScalar(dict, "FadeOutTime", "_fadeOutTime");

                    Directory.CreateDirectory(motionDir);
                    string uniqueName = MakeUniqueName(sanitized, usedMotionNames);
                    string rel = $"motions/{uniqueName}.motion3.json";
                    File.WriteAllText(Path.Combine(modelDir, rel), fadeMotionJson, Encoding.UTF8);
                    motionEntries.Add(new ExportedMotionEntry(uniqueName, rel, fadeIn, fadeOut));
                }
            }

            return motionEntries;
        }

        private static JsonObject? BuildModelMotionsJson(
            MocCandidate moc,
            List<ExportedMotionEntry> exportedMotions,
            SourceModel3Manifest? sourceManifest,
            List<string> missingComponents,
            List<string> missingDeps,
            List<string> warnings,
            List<ExportDiagnostic> diagnostics)
        {
            if (exportedMotions.Count == 0 && (sourceManifest == null || sourceManifest.Motions.Count == 0))
            {
                return null;
            }

            var grouped = new Dictionary<string, JsonArray>(StringComparer.Ordinal);
            var matchedExports = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (sourceManifest != null && sourceManifest.Motions.Count > 0)
            {
                foreach (var decl in sourceManifest.Motions)
                {
                    string stem = StripCubismSuffix(Path.GetFileName(decl.FileRef), ".motion3");
                    var match = exportedMotions.FirstOrDefault(m =>
                        string.Equals(m.Name, stem, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(m.RelPath, decl.FileRef.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));

                    if (match != null)
                    {
                        matchedExports.Add(match.RelPath);
                        if (!grouped.TryGetValue(decl.GroupName, out var arr))
                        {
                            arr = new JsonArray();
                            grouped[decl.GroupName] = arr;
                        }

                        var entry = new JsonObject { ["File"] = match.RelPath };
                        double? fi = decl.FadeInTime ?? match.FadeInTime;
                        double? fo = decl.FadeOutTime ?? match.FadeOutTime;
                        if (fi.HasValue) entry["FadeInTime"] = Math.Round(fi.Value, 4);
                        if (fo.HasValue) entry["FadeOutTime"] = Math.Round(fo.Value, 4);
                        arr.Add(entry);
                    }
                    else
                    {
                        string msg = $"Live2D model '{moc.ModelName}' references motion '{decl.FileRef}' in group '{decl.GroupName}', which was not found.";
                        warnings.Add(msg);
                        missingComponents.Add($"Motion:{Path.GetFileName(decl.FileRef)}");
                        missingDeps.Add($"{moc.ModelName}:Motion:{decl.FileRef}");
                        diagnostics.Add(new ExportDiagnostic
                        {
                            Severity = ExportDiagnosticSeverity.Warning,
                            Outcome = ExportItemOutcome.Partial,
                            Code = "Live2DMissingReferencedAsset",
                            AssetName = moc.ModelName,
                            AssetType = "Live2D",
                            SourceFile = moc.SourceFile,
                            PathId = moc.PathId,
                            FieldOrResource = decl.FileRef,
                            Message = msg
                        });
                    }
                }
            }

            foreach (var motion in exportedMotions)
            {
                if (matchedExports.Contains(motion.RelPath))
                {
                    continue;
                }

                if (!grouped.TryGetValue(string.Empty, out var defaultArr))
                {
                    defaultArr = new JsonArray();
                    grouped[string.Empty] = defaultArr;
                }

                var entry = new JsonObject { ["File"] = motion.RelPath };
                if (motion.FadeInTime.HasValue) entry["FadeInTime"] = Math.Round(motion.FadeInTime.Value, 4);
                if (motion.FadeOutTime.HasValue) entry["FadeOutTime"] = Math.Round(motion.FadeOutTime.Value, 4);
                defaultArr.Add(entry);
            }

            if (grouped.Count == 0)
            {
                return null;
            }

            var motionsObj = new JsonObject();
            foreach (var kv in grouped.OrderBy(static k => k.Key, StringComparer.Ordinal))
            {
                motionsObj[kv.Key] = kv.Value;
            }
            return motionsObj;
        }

        private static (JsonArray GroupsJson, List<string> EyeBlinkIds, List<string> LipSyncIds) BuildModelGroups(
            SourceModel3Manifest? sourceManifest,
            CubismMoc3ModelData? mocModel,
            IReadOnlyList<string> cdiParamIds)
        {
            var availableParamIds = new HashSet<string>(StringComparer.Ordinal);
            if (mocModel != null)
            {
                foreach (var p in mocModel.Parameters)
                {
                    if (!string.IsNullOrWhiteSpace(p.Id)) availableParamIds.Add(p.Id);
                }
            }
            foreach (var id in cdiParamIds)
            {
                if (!string.IsNullOrWhiteSpace(id)) availableParamIds.Add(id);
            }

            var groups = new List<SourceGroupDecl>();
            if (sourceManifest != null)
            {
                foreach (var g in sourceManifest.Groups)
                {
                    groups.Add(new SourceGroupDecl(g.Target, g.Name, new List<string>(g.Ids)));
                }
            }

            var eyeBlink = groups.FirstOrDefault(static g => string.Equals(g.Name, "EyeBlink", StringComparison.OrdinalIgnoreCase));
            if (eyeBlink == null)
            {
                eyeBlink = new SourceGroupDecl("Parameter", "EyeBlink", new List<string>());
                groups.Add(eyeBlink);
            }
            if (eyeBlink.Ids.Count == 0)
            {
                foreach (var candidate in DefaultEyeBlinkParamIds)
                {
                    if (availableParamIds.Contains(candidate) && !eyeBlink.Ids.Contains(candidate, StringComparer.Ordinal))
                    {
                        eyeBlink.Ids.Add(candidate);
                    }
                }
            }

            var lipSync = groups.FirstOrDefault(static g => string.Equals(g.Name, "LipSync", StringComparison.OrdinalIgnoreCase));
            if (lipSync == null)
            {
                lipSync = new SourceGroupDecl("Parameter", "LipSync", new List<string>());
                groups.Add(lipSync);
            }
            if (lipSync.Ids.Count == 0)
            {
                foreach (var candidate in DefaultLipSyncParamIds)
                {
                    if (availableParamIds.Contains(candidate) && !lipSync.Ids.Contains(candidate, StringComparer.Ordinal))
                    {
                        lipSync.Ids.Add(candidate);
                    }
                }
            }

            var groupsJson = new JsonArray();
            foreach (var g in groups)
            {
                groupsJson.Add(new JsonObject
                {
                    ["Target"] = string.IsNullOrWhiteSpace(g.Target) ? "Parameter" : g.Target,
                    ["Name"] = g.Name,
                    ["Ids"] = new JsonArray(g.Ids.Select(static id => (JsonNode)JsonValue.Create(id)!).ToArray())
                });
            }

            return (groupsJson, new List<string>(eyeBlink.Ids), new List<string>(lipSync.Ids));
        }

        private static List<Live2DHitAreaInfo> CollectHitAreas(
            SourceModel3Manifest? sourceManifest,
            CubismMoc3ModelData? mocModel,
            IReadOnlyList<Object> allObjects,
            Func<Object, bool> belongs)
        {
            var results = new List<Live2DHitAreaInfo>();
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddHitArea(string id, string name)
            {
                if (string.IsNullOrWhiteSpace(id)) return;
                if (seenIds.Add(id))
                {
                    results.Add(new Live2DHitAreaInfo(id, string.IsNullOrWhiteSpace(name) ? id : name));
                }
            }

            if (sourceManifest != null)
            {
                foreach (var ha in sourceManifest.HitAreas)
                {
                    AddHitArea(ha.Id, ha.Name);
                }
            }

            if (mocModel != null)
            {
                foreach (var drawable in mocModel.Drawables)
                {
                    if (drawable.Id.StartsWith("HitArea", StringComparison.OrdinalIgnoreCase))
                    {
                        string display = drawable.Id.Length > "HitArea".Length
                            ? drawable.Id.Substring("HitArea".Length).TrimStart('_', '-', ' ')
                            : drawable.Id;
                        AddHitArea(drawable.Id, string.IsNullOrWhiteSpace(display) ? drawable.Id : display);
                    }
                }
            }

            foreach (var go in allObjects.OfType<GameObject>().Where(g => belongs(g)))
            {
                if (!string.IsNullOrWhiteSpace(go.m_Name) && go.m_Name.StartsWith("HitArea", StringComparison.OrdinalIgnoreCase))
                {
                    string display = go.m_Name.Length > "HitArea".Length
                        ? go.m_Name.Substring("HitArea".Length).TrimStart('_', '-', ' ')
                        : go.m_Name;
                    AddHitArea(go.m_Name, string.IsNullOrWhiteSpace(display) ? go.m_Name : display);
                }
            }

            return results;
        }

        private static SourceModel3Manifest? TryParseSourceModel3Manifest(
            IReadOnlyList<Object> allObjects,
            Func<Object, bool> belongs,
            IReadOnlyDictionary<Object, string> containers,
            MocCandidate moc,
            List<string> warnings,
            List<ExportDiagnostic> diagnostics)
        {
            foreach (var ta in allObjects.OfType<TextAsset>().Where(ta => belongs(ta)))
            {
                string c = containers.GetValueOrDefault(ta, ta.m_Name);
                if (!HasCubismJsonSuffix(c, ta.m_Name, ".model3"))
                {
                    continue;
                }

                if (!CubismPhysicsAndExpressionConverter.TryValidateRawCubismJson(ta.m_Script, out var rawJson))
                {
                    RecordInvalidCubismJson(moc, ta, "Model3Json", warnings, diagnostics);
                    continue;
                }

                try
                {
                    using var doc = JsonDocument.Parse(rawJson);
                    var root = doc.RootElement;
                    var manifest = new SourceModel3Manifest();

                    if (root.TryGetProperty("FileReferences", out var refs) && refs.ValueKind == JsonValueKind.Object)
                    {
                        if (refs.TryGetProperty("Textures", out var texArr) && texArr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var t in texArr.EnumerateArray())
                            {
                                if (t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()))
                                {
                                    manifest.Textures.Add(t.GetString()!);
                                }
                            }
                        }

                        if (refs.TryGetProperty("Physics", out var ph) && ph.ValueKind == JsonValueKind.String) manifest.Physics = ph.GetString();
                        if (refs.TryGetProperty("Pose", out var po) && po.ValueKind == JsonValueKind.String) manifest.Pose = po.GetString();
                        if (refs.TryGetProperty("DisplayInfo", out var di) && di.ValueKind == JsonValueKind.String) manifest.DisplayInfo = di.GetString();
                        if (refs.TryGetProperty("UserData", out var ud) && ud.ValueKind == JsonValueKind.String) manifest.UserData = ud.GetString();

                        if (refs.TryGetProperty("Expressions", out var expArr) && expArr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var e in expArr.EnumerateArray())
                            {
                                if (e.ValueKind != JsonValueKind.Object) continue;
                                string? name = e.TryGetProperty("Name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() : null;
                                string? file = e.TryGetProperty("File", out var fEl) && fEl.ValueKind == JsonValueKind.String ? fEl.GetString() : null;
                                if (!string.IsNullOrWhiteSpace(file))
                                {
                                    manifest.Expressions.Add((string.IsNullOrWhiteSpace(name) ? StripCubismSuffix(Path.GetFileName(file), ".exp3") : name!, file!));
                                }
                            }
                        }

                        if (refs.TryGetProperty("Motions", out var motObj) && motObj.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var prop in motObj.EnumerateObject())
                            {
                                if (prop.Value.ValueKind != JsonValueKind.Array) continue;
                                foreach (var m in prop.Value.EnumerateArray())
                                {
                                    if (m.ValueKind != JsonValueKind.Object) continue;
                                    string? file = m.TryGetProperty("File", out var fEl) && fEl.ValueKind == JsonValueKind.String ? fEl.GetString() : null;
                                    if (string.IsNullOrWhiteSpace(file)) continue;
                                    double? fi = m.TryGetProperty("FadeInTime", out var fiEl) && fiEl.ValueKind == JsonValueKind.Number ? fiEl.GetDouble() : null;
                                    double? fo = m.TryGetProperty("FadeOutTime", out var foEl) && foEl.ValueKind == JsonValueKind.Number ? foEl.GetDouble() : null;
                                    manifest.Motions.Add(new SourceMotionDecl(prop.Name, file!, fi, fo));
                                }
                            }
                        }
                    }

                    if (root.TryGetProperty("Groups", out var grpArr) && grpArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var g in grpArr.EnumerateArray())
                        {
                            if (g.ValueKind != JsonValueKind.Object) continue;
                            string target = g.TryGetProperty("Target", out var tEl) && tEl.ValueKind == JsonValueKind.String ? (tEl.GetString() ?? "Parameter") : "Parameter";
                            string name = g.TryGetProperty("Name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? (nEl.GetString() ?? string.Empty) : string.Empty;
                            if (string.IsNullOrWhiteSpace(name)) continue;
                            var ids = new List<string>();
                            if (g.TryGetProperty("Ids", out var idArr) && idArr.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var idEl in idArr.EnumerateArray())
                                {
                                    if (idEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(idEl.GetString()))
                                    {
                                        ids.Add(idEl.GetString()!);
                                    }
                                }
                            }
                            manifest.Groups.Add(new SourceGroupDecl(target, name, ids));
                        }
                    }

                    if (root.TryGetProperty("HitAreas", out var haArr) && haArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var ha in haArr.EnumerateArray())
                        {
                            if (ha.ValueKind != JsonValueKind.Object) continue;
                            string id = ha.TryGetProperty("Id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? (idEl.GetString() ?? string.Empty) : string.Empty;
                            string name = ha.TryGetProperty("Name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? (nEl.GetString() ?? id) : id;
                            if (!string.IsNullOrWhiteSpace(id))
                            {
                                manifest.HitAreas.Add(new Live2DHitAreaInfo(id, name));
                            }
                        }
                    }

                    return manifest;
                }
                catch
                {
                    RecordInvalidCubismJson(moc, ta, "Model3Json", warnings, diagnostics);
                }
            }

            return null;
        }

        private static (List<MocCandidate> Valid, List<InvalidMocCandidate> Invalid) DiscoverMoc3Models(
            IReadOnlyList<Object> allObjects,
            IReadOnlyDictionary<Object, string> containers)
        {
            var valid = new List<MocCandidate>();
            var invalid = new List<InvalidMocCandidate>();

            foreach (var obj in allObjects)
            {
                byte[]? mocBytes = null;
                string name = string.Empty;
                bool isCandidate = false;
                string container = containers.GetValueOrDefault(obj, string.Empty);

                if (obj is TextAsset ta)
                {
                    bool hasMagic = HasMoc3MagicPrefix(ta.m_Script);
                    bool hasMocName = IsMoc3AssetName(ta.m_Name) || IsMoc3AssetName(container);
                    if (hasMagic || hasMocName)
                    {
                        isCandidate = true;
                        mocBytes = ta.m_Script ?? Array.Empty<byte>();
                        name = StripCubismSuffix(StripBytesSuffix(ta.m_Name), ".moc3");
                    }
                }
                else if (obj is MonoBehaviour mb)
                {
                    var dict = CubismPhysicsAndExpressionConverter.TryReadMonoBehaviourDict(mb);
                    if (dict != null)
                    {
                        var extracted = TryExtractMocBytesFromDict(dict);
                        bool hasMagic = extracted != null && HasMoc3MagicPrefix(extracted);
                        bool hasMocName = IsMoc3AssetName(mb.m_Name) || IsMoc3AssetName(container);
                        if (hasMagic || (hasMocName && extracted != null))
                        {
                            isCandidate = true;
                            mocBytes = extracted ?? Array.Empty<byte>();
                            name = StripCubismSuffix(StripBytesSuffix(mb.m_Name), ".moc3");
                        }
                    }
                }

                if (!isCandidate || mocBytes == null)
                {
                    continue;
                }

                string groupPrefix = ExtractDirectoryPrefix(container);
                if (string.IsNullOrWhiteSpace(name))
                {
                    name = !string.IsNullOrWhiteSpace(container)
                        ? StripCubismSuffix(StripBytesSuffix(Path.GetFileName(container)), ".moc3")
                        : $"Live2DModel_{obj.m_PathID}";
                }

                if (!CubismMoc3Parser.TryParse(mocBytes, out var header, out var parseError) || header == null)
                {
                    string code = HasMoc3MagicPrefix(mocBytes) && mocBytes.Length < CubismMoc3Parser.MinimumHeaderSize
                        ? "Live2DTruncatedMoc3"
                        : "Live2DInvalidMoc3Header";
                    invalid.Add(new InvalidMocCandidate(
                        ModelName: name,
                        SourceFile: obj.assetsFile?.fileName ?? string.Empty,
                        PathId: obj.m_PathID,
                        Code: code,
                        Error: parseError ?? $"Live2D MOC3 asset '{name}' has an invalid or truncated header ({mocBytes.Length} bytes)."));
                    continue;
                }

                valid.Add(new MocCandidate(
                    ModelName: name,
                    GroupPrefix: groupPrefix,
                    MocBytes: mocBytes,
                    Header: header,
                    SourceFile: obj.assetsFile?.fileName ?? string.Empty,
                    PathId: obj.m_PathID,
                    OwnerFile: obj.assetsFile));
            }

            return (valid, invalid);
        }

        private static bool HasMoc3MagicPrefix(byte[]? data)
        {
            return data != null
                && data.Length >= 4
                && data[0] == (byte)'M'
                && data[1] == (byte)'O'
                && data[2] == (byte)'C'
                && data[3] == (byte)'3';
        }

        private static bool IsMoc3AssetName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            string trimmed = name.Trim();
            return trimmed.EndsWith(".moc3", StringComparison.OrdinalIgnoreCase)
                || trimmed.EndsWith(".moc3.bytes", StringComparison.OrdinalIgnoreCase);
        }

        private static string StripBytesSuffix(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return string.Empty;
            string s = name.Trim();
            return s.EndsWith(".bytes", StringComparison.OrdinalIgnoreCase)
                ? s.Substring(0, s.Length - 6)
                : s;
        }

        private static byte[]? TryExtractMocBytesFromDict(IDictionary<string, object?> dict)
        {
            foreach (var key in new[] { "_bytes", "bytes", "m_Bytes", "_mocBytes", "mocBytes" })
            {
                var raw = CubismPhysicsAndExpressionConverter.GetIgnoreCase(dict, key);
                if (raw is byte[] byteArr)
                {
                    return byteArr;
                }
                if (raw is IList list && list.Count > 0)
                {
                    var converted = new byte[list.Count];
                    bool allNumeric = true;
                    for (int i = 0; i < list.Count; i++)
                    {
                        switch (list[i])
                        {
                            case byte b:
                                converted[i] = b;
                                break;
                            case sbyte sb:
                                converted[i] = unchecked((byte)sb);
                                break;
                            case int iv when iv is >= 0 and <= 255:
                                converted[i] = (byte)iv;
                                break;
                            default:
                                allNumeric = false;
                                break;
                        }
                        if (!allNumeric) break;
                    }
                    if (allNumeric)
                    {
                        return converted;
                    }
                }
            }
            return null;
        }

        private static Dictionary<Object, string> BuildContainerMap(IReadOnlyList<SerializedFile> files)
        {
            var map = new Dictionary<Object, string>(ReferenceEqualityComparer.Instance);
            foreach (var sf in files)
            {
                foreach (var ab in sf.SnapshotObjects().OfType<AssetBundle>())
                {
                    if (ab.m_Container == null) continue;
                    foreach (var kv in ab.m_Container)
                    {
                        if (kv.Value.asset.TryGet(out var target) && target != null && !map.ContainsKey(target))
                        {
                            map[target] = kv.Key.Replace('\\', '/');
                        }
                    }
                }
            }
            return map;
        }

        private static Dictionary<uint, string> BuildTransformPathHashLookup(IReadOnlyList<Object> allObjects)
        {
            var map = new Dictionary<uint, string>();
            foreach (var go in allObjects.OfType<GameObject>())
            {
                if (string.IsNullOrWhiteSpace(go.m_Name)) continue;
                AddPathCrc(map, go.m_Name);
                AddPathCrc(map, $"Parameters/{go.m_Name}");
                AddPathCrc(map, $"Parts/{go.m_Name}");
            }
            return map;
        }

        private static Dictionary<uint, string> BuildModelPathHashLookup(
            IReadOnlyDictionary<uint, string> baseLookup,
            CubismMoc3ModelData? mocModel,
            IReadOnlyList<string> cdiParamIds,
            IReadOnlyList<string> cdiPartIds)
        {
            var map = new Dictionary<uint, string>(baseLookup);
            if (mocModel != null)
            {
                foreach (var p in mocModel.Parameters)
                {
                    if (string.IsNullOrWhiteSpace(p.Id)) continue;
                    AddPathCrc(map, p.Id);
                    AddPathCrc(map, $"Parameters/{p.Id}");
                }
                foreach (var part in mocModel.Parts)
                {
                    if (string.IsNullOrWhiteSpace(part.Id)) continue;
                    AddPathCrc(map, part.Id);
                    AddPathCrc(map, $"Parts/{part.Id}");
                }
            }

            foreach (var id in cdiParamIds)
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                AddPathCrc(map, id);
                AddPathCrc(map, $"Parameters/{id}");
            }
            foreach (var id in cdiPartIds)
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                AddPathCrc(map, id);
                AddPathCrc(map, $"Parts/{id}");
            }

            return map;
        }

        private static void AddPathCrc(Dictionary<uint, string> dict, string path)
        {
            uint crc = ComputeCrc32(Encoding.UTF8.GetBytes(path));
            dict.TryAdd(crc, path);
        }

        private static uint ComputeCrc32(ReadOnlySpan<byte> data)
        {
            uint crc = 0xFFFFFFFFu;
            for (int i = 0; i < data.Length; i++)
            {
                crc ^= data[i];
                for (int bit = 0; bit < 8; bit++)
                {
                    crc = (crc & 1u) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
                }
            }
            return ~crc;
        }

        private static string? TryWriteOptionalCubismJsonAsset(
            IReadOnlyList<Object> allObjects,
            Func<Object, bool> belongs,
            IReadOnlyDictionary<Object, string> containers,
            string suffixMarker,
            string modelDir,
            string outputFileName,
            MocCandidate moc,
            List<string> warnings,
            List<ExportDiagnostic> diagnostics,
            out string? exportedJson)
        {
            exportedJson = null;
            foreach (var ta in allObjects.OfType<TextAsset>().Where(ta => belongs(ta)))
            {
                string c = containers.GetValueOrDefault(ta, ta.m_Name);
                if (HasCubismJsonSuffix(c, ta.m_Name, suffixMarker))
                {
                    if (CubismPhysicsAndExpressionConverter.TryValidateRawCubismJson(ta.m_Script, out var rawJson))
                    {
                        File.WriteAllText(Path.Combine(modelDir, outputFileName), rawJson, Encoding.UTF8);
                        exportedJson = rawJson;
                        return outputFileName;
                    }

                    RecordInvalidCubismJson(moc, ta, suffixMarker.TrimStart('.'), warnings, diagnostics);
                }
            }

            return null;
        }

        private static void DiagnoseMissingReferencedOptionalAsset(
            string? declaredRef,
            string? exportedRelPath,
            string componentLabel,
            MocCandidate moc,
            List<string> missingComponents,
            List<string> missingDeps,
            List<string> warnings,
            List<ExportDiagnostic> diagnostics)
        {
            if (string.IsNullOrWhiteSpace(declaredRef) || exportedRelPath != null)
            {
                return;
            }

            string msg = $"Live2D model '{moc.ModelName}' references {componentLabel} '{declaredRef}', which was not found in the loaded assets.";
            warnings.Add(msg);
            missingComponents.Add(componentLabel);
            missingDeps.Add($"{moc.ModelName}:{componentLabel}:{declaredRef}");
            diagnostics.Add(new ExportDiagnostic
            {
                Severity = ExportDiagnosticSeverity.Warning,
                Outcome = ExportItemOutcome.Partial,
                Code = "Live2DMissingReferencedAsset",
                AssetName = moc.ModelName,
                AssetType = "Live2D",
                SourceFile = moc.SourceFile,
                PathId = moc.PathId,
                FieldOrResource = declaredRef,
                Message = msg
            });
        }

        private static void RecordInvalidCubismJson(
            MocCandidate moc,
            TextAsset asset,
            string resourceKind,
            List<string> warnings,
            List<ExportDiagnostic> diagnostics)
        {
            string msg = $"Live2D {resourceKind} TextAsset '{asset.m_Name}' (PathID {asset.m_PathID}) in model '{moc.ModelName}' does not contain valid JSON.";
            warnings.Add(msg);
            diagnostics.Add(new ExportDiagnostic
            {
                Severity = ExportDiagnosticSeverity.Warning,
                Outcome = ExportItemOutcome.Partial,
                Code = "Live2DInvalidCubismJson",
                AssetName = asset.m_Name,
                AssetType = "TextAsset",
                SourceFile = asset.assetsFile?.fileName ?? moc.SourceFile,
                PathId = asset.m_PathID,
                FieldOrResource = resourceKind,
                Message = msg
            });
        }

        private static (List<string> ParameterIds, List<string> PartIds) ExtractDisplayInfoIds(string? cdiJson)
        {
            var paramIds = new List<string>();
            var partIds = new List<string>();
            if (string.IsNullOrWhiteSpace(cdiJson))
            {
                return (paramIds, partIds);
            }

            try
            {
                using var doc = JsonDocument.Parse(cdiJson);
                var root = doc.RootElement;
                if (root.TryGetProperty("Parameters", out var pArr) && pArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in pArr.EnumerateArray())
                    {
                        if (p.ValueKind == JsonValueKind.Object
                            && p.TryGetProperty("Id", out var idEl)
                            && idEl.ValueKind == JsonValueKind.String
                            && !string.IsNullOrWhiteSpace(idEl.GetString()))
                        {
                            paramIds.Add(idEl.GetString()!);
                        }
                    }
                }
                if (root.TryGetProperty("Parts", out var ptArr) && ptArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in ptArr.EnumerateArray())
                    {
                        if (p.ValueKind == JsonValueKind.Object
                            && p.TryGetProperty("Id", out var idEl)
                            && idEl.ValueKind == JsonValueKind.String
                            && !string.IsNullOrWhiteSpace(idEl.GetString()))
                        {
                            partIds.Add(idEl.GetString()!);
                        }
                    }
                }
            }
            catch
            {
                // Ignore malformed optional CDI contents
            }

            return (paramIds, partIds);
        }

        private static FadeMotionKey[] ExtractFadeCurveKeys(object? curveObj)
        {
            IReadOnlyList<object?>? rawKeys = null;
            if (curveObj is IList directList)
            {
                var tmp = new List<object?>(directList.Count);
                foreach (var item in directList) tmp.Add(item);
                rawKeys = tmp;
            }
            else
            {
                var curveDict = CubismPhysicsAndExpressionConverter.AsDictionary(curveObj);
                if (curveDict != null)
                {
                    rawKeys = CubismPhysicsAndExpressionConverter.ReadList(curveDict, "m_Curve")
                        ?? CubismPhysicsAndExpressionConverter.ReadList(curveDict, "keys");
                    if (rawKeys == null)
                    {
                        var inner = CubismPhysicsAndExpressionConverter.AsDictionary(
                            CubismPhysicsAndExpressionConverter.GetIgnoreCase(curveDict, "curve"));
                        if (inner != null)
                        {
                            rawKeys = CubismPhysicsAndExpressionConverter.ReadList(inner, "m_Curve")
                                ?? CubismPhysicsAndExpressionConverter.ReadList(inner, "keys");
                        }
                    }
                }
            }

            if (rawKeys == null || rawKeys.Count == 0)
            {
                return Array.Empty<FadeMotionKey>();
            }

            var keys = new List<FadeMotionKey>(rawKeys.Count);
            foreach (var rawKey in rawKeys)
            {
                var kDict = CubismPhysicsAndExpressionConverter.AsDictionary(rawKey);
                if (kDict == null) continue;
                float time = (float)CubismPhysicsAndExpressionConverter.ReadDouble(kDict, "time", 0.0);
                float value = (float)CubismPhysicsAndExpressionConverter.ReadDouble(kDict, "value", 0.0);
                float inSlope = ReadSlope(kDict, "inSlope", "inTangent");
                float outSlope = ReadSlope(kDict, "outSlope", "outTangent");
                keys.Add(new FadeMotionKey(time, value, inSlope, outSlope));
            }

            keys.Sort(static (a, b) => a.Time.CompareTo(b.Time));
            return keys.ToArray();
        }

        private static float ReadSlope(IDictionary<string, object?> dict, string primaryKey, string fallbackKey)
        {
            var raw = CubismPhysicsAndExpressionConverter.GetIgnoreCase(dict, primaryKey)
                ?? CubismPhysicsAndExpressionConverter.GetIgnoreCase(dict, fallbackKey);
            if (raw == null) return 0f;
            return raw switch
            {
                float f => f,
                double d => (float)d,
                int i => i,
                long l => l,
                string s when string.Equals(s, "Infinity", StringComparison.OrdinalIgnoreCase) => float.PositiveInfinity,
                string s when string.Equals(s, "-Infinity", StringComparison.OrdinalIgnoreCase) => float.NegativeInfinity,
                string s when float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => 0f
            };
        }

        private static double? TryReadOptionalFadeTime(IReadOnlyList<object?>? list, int index)
        {
            if (list == null || index < 0 || index >= list.Count || list[index] == null)
            {
                return null;
            }

            double val = list[index] switch
            {
                double d => d,
                float f => f,
                int i => i,
                long l => l,
                _ => -1.0
            };
            return val >= 0.0 && double.IsFinite(val) ? val : null;
        }

        private static double? TryReadOptionalFadeScalar(IDictionary<string, object?> dict, string primaryKey, string fallbackKey)
        {
            double val = CubismPhysicsAndExpressionConverter.ReadDouble(
                dict,
                primaryKey,
                CubismPhysicsAndExpressionConverter.ReadDouble(dict, fallbackKey, -1.0));
            return val >= 0.0 && double.IsFinite(val) ? val : null;
        }

        private static (double[] Segments, int SegmentCount, int PointCount) BuildFadeSegments(FadeMotionKey[] keys)
        {
            var segs = new List<double>(keys.Length * 4);
            segs.Add(keys[0].Time);
            segs.Add(keys[0].Value);

            int segmentCount = 0;
            int pointCount = 1;

            for (int i = 0; i < keys.Length - 1; i++)
            {
                var k0 = keys[i];
                var k1 = keys[i + 1];
                double dt = k1.Time - k0.Time;
                if (dt <= 1e-7)
                {
                    continue;
                }

                if (float.IsInfinity(k0.OutSlope))
                {
                    segs.Add(2.0); // Stepped
                    segs.Add(k1.Time);
                    segs.Add(k1.Value);
                    segmentCount++;
                    pointCount += 1;
                }
                else if (float.IsInfinity(k1.InSlope))
                {
                    segs.Add(3.0); // InverseStepped
                    segs.Add(k1.Time);
                    segs.Add(k1.Value);
                    segmentCount++;
                    pointCount += 1;
                }
                else
                {
                    double linearSlope = (k1.Value - k0.Value) / dt;
                    bool isLinear = Math.Abs(k0.OutSlope - linearSlope) < 1e-3 && Math.Abs(k1.InSlope - linearSlope) < 1e-3;
                    if (isLinear)
                    {
                        segs.Add(0.0); // Linear
                        segs.Add(k1.Time);
                        segs.Add(k1.Value);
                        segmentCount++;
                        pointCount += 1;
                    }
                    else
                    {
                        double p1t = k0.Time + dt / 3.0;
                        double p1v = k0.Value + (k0.OutSlope * dt) / 3.0;
                        double p2t = k1.Time - dt / 3.0;
                        double p2v = k1.Value - (k1.InSlope * dt) / 3.0;
                        segs.Add(1.0); // Cubic Bezier
                        segs.Add(p1t);
                        segs.Add(p1v);
                        segs.Add(p2t);
                        segs.Add(p2v);
                        segs.Add(k1.Time);
                        segs.Add(k1.Value);
                        segmentCount++;
                        pointCount += 3;
                    }
                }
            }

            return (segs.ToArray(), segmentCount, pointCount);
        }

        private static bool HasCubismJsonSuffix(string container, string name, string suffixMarker)
        {
            return container.EndsWith(suffixMarker + ".json", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(suffixMarker, StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(suffixMarker + ".json", StringComparison.OrdinalIgnoreCase);
        }

        private static string ExtractDirectoryPrefix(string containerPath)
        {
            if (string.IsNullOrWhiteSpace(containerPath)) return string.Empty;
            int idx = containerPath.LastIndexOf('/');
            return idx > 0 ? containerPath.Substring(0, idx + 1) : string.Empty;
        }

        private static string StripCubismSuffix(string? name, string suffix)
        {
            if (string.IsNullOrWhiteSpace(name)) return string.Empty;
            string s = name.Trim();
            if (s.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                s = s.Substring(0, s.Length - 5);
            }
            if (s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                s = s.Substring(0, s.Length - suffix.Length);
            }
            return s.TrimEnd('.');
        }

        private static string SanitizeFileName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(name.Length);
            foreach (char ch in name)
            {
                sb.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
            }
            var result = sb.ToString().Trim();
            return string.IsNullOrEmpty(result) ? "Live2DModel" : result;
        }

        private static string MakeUniqueName(string baseName, HashSet<string> used)
        {
            if (used.Add(baseName)) return baseName;
            int idx = 2;
            while (!used.Add($"{baseName}_{idx}")) idx++;
            return $"{baseName}_{idx}";
        }
    }
}
