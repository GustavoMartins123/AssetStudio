#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace AssetStudio.Live2D
{
    public sealed class Live2DModelExportSummary
    {
        public string ModelName { get; init; } = string.Empty;
        public string OutputDirectory { get; init; } = string.Empty;
        public string Model3JsonPath { get; init; } = string.Empty;
        public string Moc3Path { get; init; } = string.Empty;
        public CubismMoc3Header? Moc3Header { get; init; }
        public List<string> TexturePaths { get; init; } = new();
        public List<string> MotionPaths { get; init; } = new();
        public List<string> ExpressionPaths { get; init; } = new();
        public string? PhysicsPath { get; init; }
        public string? PosePath { get; init; }
        public string? DisplayInfoPath { get; init; }
        public string? UserDataPath { get; init; }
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
    /// .motion3.json, .exp3.json, .physics3.json, and optional pose/cdi/userdata files) with explicit
    /// missing-component and unverified-version diagnostics.
    /// </summary>
    public static class Live2DExporter
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true
        };

        private sealed record MocCandidate(
            string ModelName,
            string GroupPrefix,
            byte[] MocBytes,
            CubismMoc3Header Header,
            string SourceFile,
            long PathId);

        public static Live2DExportResult ExportModels(
            IReadOnlyList<SerializedFile> assetsFiles,
            string outputRoot,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(assetsFiles);
            if (string.IsNullOrWhiteSpace(outputRoot)) throw new ArgumentException("Output directory is required.", nameof(outputRoot));

            var sw = Stopwatch.StartNew();
            Directory.CreateDirectory(outputRoot);

            var containers = BuildContainerMap(assetsFiles);
            var allObjects = assetsFiles.SelectMany(f => f.SnapshotObjects()).ToList();
            var mocCandidates = DiscoverMoc3Models(allObjects, containers);

            var summaries = new List<Live2DModelExportSummary>();
            var diagnostics = new List<ExportDiagnostic>();
            var missingDeps = new List<string>();
            int exportedCount = 0;
            int partialCount = 0;
            int failedCount = 0;

            if (mocCandidates.Count == 0)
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

            var pathHashLookup = BuildTransformPathHashLookup(allObjects);

            foreach (var moc in mocCandidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var summary = ExportSingleModel(moc, allObjects, containers, pathHashLookup, outputRoot, diagnostics, missingDeps, cancellationToken);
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
            if (mocCandidates.Count == 0)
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
                OutputDirectory = Path.GetFullPath(outputRoot),
                ElapsedMs = sw.ElapsedMilliseconds,
                ExportedCount = exportedCount + partialCount,
                PartialCount = partialCount,
                FailedCount = failedCount,
                MissingDependencies = missingDeps.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList(),
                Diagnostics = diagnostics
            };

            return new Live2DExportResult
            {
                Models = summaries,
                Report = report
            };
        }

        private static Live2DModelExportSummary ExportSingleModel(
            MocCandidate moc,
            IReadOnlyList<Object> allObjects,
            IReadOnlyDictionary<Object, string> containers,
            IReadOnlyDictionary<uint, string> pathHashLookup,
            string outputRoot,
            List<ExportDiagnostic> diagnostics,
            List<string> missingDeps,
            CancellationToken cancellationToken)
        {
            string safeName = SanitizeFileName(moc.ModelName);
            string modelDir = Path.Combine(outputRoot, safeName);
            Directory.CreateDirectory(modelDir);

            var warnings = new List<string>();
            var missingComponents = new List<string>();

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
                    Message = moc.Header.Warning!
                });
            }

            // 1) Write .moc3
            string mocFileName = $"{safeName}.moc3";
            string mocPath = Path.Combine(modelDir, mocFileName);
            File.WriteAllBytes(mocPath, moc.MocBytes);

            bool BelongsToModel(Object obj)
            {
                if (string.IsNullOrEmpty(moc.GroupPrefix))
                {
                    return true;
                }

                if (containers.TryGetValue(obj, out var container) && !string.IsNullOrEmpty(container))
                {
                    return container.StartsWith(moc.GroupPrefix, StringComparison.OrdinalIgnoreCase);
                }

                return false;
            }

            // 2) Export textures
            var textureRelPaths = new List<string>();
            var textures = allObjects.OfType<Texture2D>().Where(BelongsToModel)
                .OrderBy(t => t.m_Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (textures.Count > 0)
            {
                string texDir = Path.Combine(modelDir, "textures");
                Directory.CreateDirectory(texDir);
                for (int i = 0; i < textures.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var tex = textures[i];
                    using var image = tex.ConvertToImage(flip: true);
                    if (image == null)
                    {
                        warnings.Add($"Texture '{tex.m_Name}' could not be decoded.");
                        continue;
                    }

                    string fileName = $"texture_{i:D2}.png";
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
                missingComponents.Add("Textures");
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
                    Message = $"Live2D model '{moc.ModelName}' has no decodable textures in its model group."
                });
            }

            // 3) Export physics (.physics3.json)
            string? physicsRelPath = null;
            foreach (var ta in allObjects.OfType<TextAsset>().Where(BelongsToModel))
            {
                string c = containers.GetValueOrDefault(ta, ta.m_Name);
                if (c.EndsWith(".physics3.json", StringComparison.OrdinalIgnoreCase)
                    || ta.m_Name.EndsWith(".physics3", StringComparison.OrdinalIgnoreCase)
                    || ta.m_Name.EndsWith(".physics3.json", StringComparison.OrdinalIgnoreCase))
                {
                    if (CubismPhysicsAndExpressionConverter.TryValidateRawCubismJson(ta.m_Script, out var rawJson))
                    {
                        physicsRelPath = $"{safeName}.physics3.json";
                        File.WriteAllText(Path.Combine(modelDir, physicsRelPath), rawJson, Encoding.UTF8);
                        break;
                    }
                }
            }

            if (physicsRelPath == null)
            {
                foreach (var mb in allObjects.OfType<MonoBehaviour>().Where(BelongsToModel))
                {
                    if (CubismPhysicsAndExpressionConverter.TryConvertPhysics(mb, out var physJson, out _))
                    {
                        physicsRelPath = $"{safeName}.physics3.json";
                        File.WriteAllText(Path.Combine(modelDir, physicsRelPath), physJson, Encoding.UTF8);
                        break;
                    }
                }
            }

            if (physicsRelPath == null)
            {
                missingComponents.Add("Physics");
            }

            // 4) Export expressions (.exp3.json)
            var expressionEntries = new List<(string Name, string RelPath)>();
            string expDir = Path.Combine(modelDir, "expressions");
            var usedExpNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var ta in allObjects.OfType<TextAsset>().Where(BelongsToModel))
            {
                string c = containers.GetValueOrDefault(ta, ta.m_Name);
                if (c.EndsWith(".exp3.json", StringComparison.OrdinalIgnoreCase)
                    || ta.m_Name.EndsWith(".exp3", StringComparison.OrdinalIgnoreCase)
                    || ta.m_Name.EndsWith(".exp3.json", StringComparison.OrdinalIgnoreCase))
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
                }
            }

            foreach (var mb in allObjects.OfType<MonoBehaviour>().Where(BelongsToModel))
            {
                if (CubismPhysicsAndExpressionConverter.TryConvertExpression(mb, out var expJson, out _))
                {
                    Directory.CreateDirectory(expDir);
                    string expName = string.IsNullOrWhiteSpace(mb.m_Name) ? $"expression_{mb.m_PathID}" : StripCubismSuffix(mb.m_Name, ".exp3");
                    string uniqueName = MakeUniqueName(SanitizeFileName(expName), usedExpNames);
                    string rel = $"expressions/{uniqueName}.exp3.json";
                    File.WriteAllText(Path.Combine(modelDir, rel), expJson, Encoding.UTF8);
                    expressionEntries.Add((uniqueName, rel));
                }
            }

            if (expressionEntries.Count == 0)
            {
                missingComponents.Add("Expressions");
            }

            // 5) Export motions (.motion3.json) from raw TextAssets and Unity AnimationClips
            var motionRelPaths = new List<string>();
            string motionDir = Path.Combine(modelDir, "motions");
            var usedMotionNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var ta in allObjects.OfType<TextAsset>().Where(BelongsToModel))
            {
                string c = containers.GetValueOrDefault(ta, ta.m_Name);
                if (c.EndsWith(".motion3.json", StringComparison.OrdinalIgnoreCase)
                    || ta.m_Name.EndsWith(".motion3", StringComparison.OrdinalIgnoreCase)
                    || ta.m_Name.EndsWith(".motion3.json", StringComparison.OrdinalIgnoreCase))
                {
                    if (CubismPhysicsAndExpressionConverter.TryValidateRawCubismJson(ta.m_Script, out var rawJson))
                    {
                        Directory.CreateDirectory(motionDir);
                        string motionName = StripCubismSuffix(ta.m_Name, ".motion3");
                        string uniqueName = MakeUniqueName(SanitizeFileName(motionName), usedMotionNames);
                        string rel = $"motions/{uniqueName}.motion3.json";
                        File.WriteAllText(Path.Combine(modelDir, rel), rawJson, Encoding.UTF8);
                        motionRelPaths.Add(rel);
                    }
                }
            }

            foreach (var clip in allObjects.OfType<AnimationClip>().Where(BelongsToModel))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (CubismMotion3Converter.TryConvertAnimationClip(clip, pathHashLookup, out var motionJson, out _))
                {
                    Directory.CreateDirectory(motionDir);
                    string motionName = string.IsNullOrWhiteSpace(clip.m_Name) ? $"motion_{clip.m_PathID}" : clip.m_Name;
                    string uniqueName = MakeUniqueName(SanitizeFileName(motionName), usedMotionNames);
                    string rel = $"motions/{uniqueName}.motion3.json";
                    File.WriteAllText(Path.Combine(modelDir, rel), motionJson, Encoding.UTF8);
                    motionRelPaths.Add(rel);
                }
            }

            if (motionRelPaths.Count == 0)
            {
                missingComponents.Add("Motions");
            }

            // 6) Optional Pose / DisplayInfo / UserData TextAssets
            string? poseRelPath = TryWriteOptionalTextAsset(allObjects, BelongsToModel, containers, ".pose3", modelDir, $"{safeName}.pose3.json");
            string? cdiRelPath = TryWriteOptionalTextAsset(allObjects, BelongsToModel, containers, ".cdi3", modelDir, $"{safeName}.cdi3.json");
            string? userDataRelPath = TryWriteOptionalTextAsset(allObjects, BelongsToModel, containers, ".userdata3", modelDir, $"{safeName}.userdata3.json");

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

            // 7) Write consumable Cubism Version 3 .model3.json
            var fileRefs = new JsonObject
            {
                ["Moc"] = mocFileName,
                ["Textures"] = new JsonArray(textureRelPaths.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray())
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

            if (motionRelPaths.Count > 0)
            {
                var motionGroup = new JsonArray();
                foreach (var rel in motionRelPaths)
                {
                    motionGroup.Add(new JsonObject
                    {
                        ["File"] = rel
                    });
                }
                fileRefs["Motions"] = new JsonObject
                {
                    [""] = motionGroup
                };
            }

            var model3Root = new JsonObject
            {
                ["Version"] = 3,
                ["FileReferences"] = fileRefs,
                ["Groups"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["Target"] = "Parameter",
                        ["Name"] = "EyeBlink",
                        ["Ids"] = new JsonArray()
                    },
                    new JsonObject
                    {
                        ["Target"] = "Parameter",
                        ["Name"] = "LipSync",
                        ["Ids"] = new JsonArray()
                    }
                }
            };

            string model3Path = Path.Combine(modelDir, $"{safeName}.model3.json");
            File.WriteAllText(model3Path, model3Root.ToJsonString(JsonOptions), Encoding.UTF8);

            return new Live2DModelExportSummary
            {
                ModelName = moc.ModelName,
                OutputDirectory = modelDir,
                Model3JsonPath = model3Path,
                Moc3Path = mocPath,
                Moc3Header = moc.Header,
                TexturePaths = textureRelPaths.Select(r => Path.Combine(modelDir, r)).ToList(),
                MotionPaths = motionRelPaths.Select(r => Path.Combine(modelDir, r)).ToList(),
                ExpressionPaths = expressionEntries.Select(e => Path.Combine(modelDir, e.RelPath)).ToList(),
                PhysicsPath = physicsRelPath != null ? Path.Combine(modelDir, physicsRelPath) : null,
                PosePath = poseRelPath != null ? Path.Combine(modelDir, poseRelPath) : null,
                DisplayInfoPath = cdiRelPath != null ? Path.Combine(modelDir, cdiRelPath) : null,
                UserDataPath = userDataRelPath != null ? Path.Combine(modelDir, userDataRelPath) : null,
                MissingComponents = missingComponents,
                Warnings = warnings
            };
        }

        private static List<MocCandidate> DiscoverMoc3Models(IReadOnlyList<Object> allObjects, IReadOnlyDictionary<Object, string> containers)
        {
            var results = new List<MocCandidate>();

            foreach (var obj in allObjects)
            {
                byte[]? mocBytes = null;
                string name = string.Empty;

                if (obj is TextAsset ta && CubismMoc3Parser.IsMoc3(ta.m_Script))
                {
                    mocBytes = ta.m_Script;
                    name = StripCubismSuffix(ta.m_Name, ".moc3");
                }
                else if (obj is MonoBehaviour mb)
                {
                    var dict = CubismPhysicsAndExpressionConverter.TryReadMonoBehaviourDict(mb);
                    if (dict != null)
                    {
                        var bytesObj = CubismPhysicsAndExpressionConverter.GetIgnoreCase(dict, "_bytes")
                            ?? CubismPhysicsAndExpressionConverter.GetIgnoreCase(dict, "bytes");
                        if (bytesObj is byte[] raw && CubismMoc3Parser.IsMoc3(raw))
                        {
                            mocBytes = raw;
                            name = StripCubismSuffix(mb.m_Name, ".moc3");
                        }
                    }
                }

                if (mocBytes == null || !CubismMoc3Parser.TryParse(mocBytes, out var header, out _) || header == null)
                {
                    continue;
                }

                string container = containers.GetValueOrDefault(obj, string.Empty);
                string groupPrefix = ExtractDirectoryPrefix(container);
                if (string.IsNullOrWhiteSpace(name))
                {
                    name = !string.IsNullOrWhiteSpace(container)
                        ? StripCubismSuffix(Path.GetFileNameWithoutExtension(container), ".moc3")
                        : $"Live2DModel_{obj.m_PathID}";
                }

                results.Add(new MocCandidate(name, groupPrefix, mocBytes, header, obj.assetsFile?.fileName ?? string.Empty, obj.m_PathID));
            }

            return results;
        }

        private static Dictionary<Object, string> BuildContainerMap(IReadOnlyList<SerializedFile> files)
        {
            var map = new Dictionary<Object, string>();
            foreach (var sf in files)
            {
                foreach (var ab in sf.SnapshotObjects().OfType<AssetBundle>())
                {
                    foreach (var kv in ab.m_Container)
                    {
                        if (kv.Value.asset.TryGet(out var target) && !map.ContainsKey(target))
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
                AddCrc(map, go.m_Name);
                AddCrc(map, $"Parameters/{go.m_Name}");
                AddCrc(map, $"Parts/{go.m_Name}");
            }
            return map;

            static void AddCrc(Dictionary<uint, string> dict, string path)
            {
                uint crc = ComputeCrc32(Encoding.UTF8.GetBytes(path));
                dict.TryAdd(crc, path);
            }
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

        private static string? TryWriteOptionalTextAsset(
            IReadOnlyList<Object> allObjects,
            Func<Object, bool> belongs,
            IReadOnlyDictionary<Object, string> containers,
            string suffixMarker,
            string modelDir,
            string outputFileName)
        {
            foreach (var ta in allObjects.OfType<TextAsset>().Where(ta => belongs(ta)))
            {
                string c = containers.GetValueOrDefault(ta, ta.m_Name);
                if (c.EndsWith(suffixMarker + ".json", StringComparison.OrdinalIgnoreCase)
                    || ta.m_Name.EndsWith(suffixMarker, StringComparison.OrdinalIgnoreCase)
                    || ta.m_Name.EndsWith(suffixMarker + ".json", StringComparison.OrdinalIgnoreCase))
                {
                    if (CubismPhysicsAndExpressionConverter.TryValidateRawCubismJson(ta.m_Script, out var rawJson))
                    {
                        File.WriteAllText(Path.Combine(modelDir, outputFileName), rawJson, Encoding.UTF8);
                        return outputFileName;
                    }
                }
            }

            return null;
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
