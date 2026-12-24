using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NumMat4 = System.Numerics.Matrix4x4;
using NumQuat = System.Numerics.Quaternion;
using NumVec3 = System.Numerics.Vector3;

namespace AssetStudio.Interchange
{
    /// <summary>
    /// Unified 3D model, scene, and animation interchange exporter supporting named workflow profiles,
    /// deterministic coordinate/axis conversion, explicit loss reporting, and post-export format validation
    /// for glTF 2.0 / GLB and FBX.
    /// </summary>
    public static class ModelInterchangeExporter
    {
        private sealed class AdaptedImported : IImported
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

        public static InterchangeExportReport Export(
            IImported imported,
            string outputPath,
            ModelExportProfile profile)
        {
            return ExportCore(imported, outputPath, profile, selectedFramePaths: null, selectedClipIndices: null);
        }

        public static InterchangeExportReport ExportAnimationClip(
            IImported imported,
            int clipIndex,
            string outputPath,
            ModelExportProfile profile)
        {
            ArgumentNullException.ThrowIfNull(imported);
            if (imported.AnimationList == null || clipIndex < 0 || clipIndex >= imported.AnimationList.Count)
            {
                throw new ArgumentOutOfRangeException(nameof(clipIndex), $"Animation clip index {clipIndex} is out of range.");
            }

            return ExportCore(imported, outputPath, profile, selectedFramePaths: null, selectedClipIndices: new HashSet<int> { clipIndex });
        }

        public static InterchangeExportReport ExportAnimationClip(
            IImported imported,
            string clipName,
            string outputPath,
            ModelExportProfile profile)
        {
            ArgumentNullException.ThrowIfNull(imported);
            if (string.IsNullOrWhiteSpace(clipName))
            {
                throw new ArgumentException("Clip name cannot be empty.", nameof(clipName));
            }

            int idx = -1;
            if (imported.AnimationList != null)
            {
                for (int i = 0; i < imported.AnimationList.Count; i++)
                {
                    if (string.Equals(imported.AnimationList[i]?.Name, clipName, StringComparison.Ordinal))
                    {
                        idx = i;
                        break;
                    }
                }
            }

            if (idx < 0)
            {
                throw new KeyNotFoundException($"Animation clip '{clipName}' was not found.");
            }

            return ExportAnimationClip(imported, idx, outputPath, profile);
        }

        public static InterchangeExportReport ExportAnimationSet(
            IImported imported,
            IReadOnlyList<string>? clipNames,
            string outputPath,
            ModelExportProfile profile)
        {
            ArgumentNullException.ThrowIfNull(imported);
            HashSet<int>? indices = null;
            if (clipNames != null && clipNames.Count > 0)
            {
                var nameSet = new HashSet<string>(clipNames, StringComparer.Ordinal);
                indices = new HashSet<int>();
                if (imported.AnimationList != null)
                {
                    for (int i = 0; i < imported.AnimationList.Count; i++)
                    {
                        var anim = imported.AnimationList[i];
                        if (anim != null && nameSet.Contains(anim.Name))
                        {
                            indices.Add(i);
                        }
                    }
                }
            }

            return ExportCore(imported, outputPath, profile, selectedFramePaths: null, selectedClipIndices: indices);
        }

        public static InterchangeExportReport ExportScene(
            IImported imported,
            string outputPath,
            ModelExportProfile profile,
            IReadOnlyCollection<string>? selectedFramePaths = null)
        {
            return ExportCore(imported, outputPath, profile, selectedFramePaths, selectedClipIndices: null);
        }

        private static InterchangeExportReport ExportCore(
            IImported imported,
            string outputPath,
            ModelExportProfile profile,
            IReadOnlyCollection<string>? selectedFramePaths,
            HashSet<int>? selectedClipIndices)
        {
            ArgumentNullException.ThrowIfNull(imported);
            ArgumentNullException.ThrowIfNull(profile);
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                throw new ArgumentException("Output path cannot be empty.", nameof(outputPath));
            }

            if (!Enum.IsDefined(profile.Format))
                throw new ArgumentOutOfRangeException(nameof(profile), profile.Format, "Unsupported model format.");

            var effectiveConvention = profile.CoordinateConvention.WithScale(profile.ScaleFactor);
            var sourceSummary = Summarize(imported);
            var losses = new List<InterchangeLossEntry>();
            var plan = PrepareExport(imported, profile, selectedFramePaths, selectedClipIndices,
                effectiveConvention, sourceSummary, losses);

            var dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var gltfStats = WriteModel(plan.Source, outputPath, profile, effectiveConvention);
            if (gltfStats != null)
                CollectGltfPostExportLosses(gltfStats, losses);

            var validation = profile.ValidateOutput
                ? ModelOutputValidation.Inspect(outputPath, profile.Format)
                : default;
            var file = ExportFileIntegrity.Read(outputPath);
            return new InterchangeExportReport
            {
                ProfileName = profile.Name,
                Format = profile.Format,
                OutputPath = outputPath,
                OutputBytes = file.Length,
                Sha256Hex = Convert.ToHexString(file.Digest),
                CoordinateConvention = effectiveConvention,
                SourceSummary = sourceSummary,
                ExportedSummary = plan.Summary,
                Losses = losses,
                GltfStats = gltfStats,
                GltfValidation = validation.Gltf,
                FbxValidation = validation.Fbx,
                UsdValidation = validation.Usd,
                UsdAssessment = plan.UsdAssessment
            };
        }

        private readonly record struct PreparedModel(IImported Source, InterchangeAssetSummary Summary,
            UsdCapabilityAssessment? UsdAssessment);

        private static PreparedModel PrepareExport(IImported imported, ModelExportProfile profile,
            IReadOnlyCollection<string>? selectedFramePaths, HashSet<int>? selectedClipIndices,
            ExportCoordinateConvention effectiveConvention, InterchangeAssetSummary sourceSummary,
            List<InterchangeLossEntry> losses)
        {
            bool isUsd = profile.Format is ModelExportFormat.Usda or ModelExportFormat.Usdz;
            bool hasSelectionOrClipFilter = selectedFramePaths is { Count: > 0 } || selectedClipIndices != null;
            bool directUsd = isUsd && !hasSelectionOrClipFilter;
            bool directModel = !isUsd && CanUseDirectView(imported, profile, effectiveConvention, hasSelectionOrClipFilter);
            bool useDirect = directUsd || directModel;
            IImported source = useDirect ? imported : BuildAdaptedView(imported, profile, effectiveConvention,
                selectedFramePaths, selectedClipIndices, losses);
            var summary = useDirect ? sourceSummary : Summarize(source);
            UsdCapabilityAssessment? assessment = null;
            if (isUsd)
            {
                assessment = UsdCapabilityEvaluator.Evaluate(source, profile.Format == ModelExportFormat.Usdz ? "USDZ" : "USDA");
                losses.AddRange(assessment.ExpectedLosses);
            }
            else
            {
                CollectPreExportLosses(imported, profile, effectiveConvention, losses);
            }

            if (!directUsd)
                source = ModelExporter.PrepareMeshView(source, profile.CombineMeshes);
            return new PreparedModel(source, summary, assessment);
        }

        private static bool CanUseDirectView(
            IImported source,
            ModelExportProfile profile,
            ExportCoordinateConvention convention,
            bool hasSelectionOrClipFilter)
        {
            if (hasSelectionOrClipFilter)
            {
                return false;
            }

            if (profile.Format == ModelExportFormat.Fbx && convention.UpAxis == UpAxisKind.ZUp)
            {
                return false;
            }

            bool hasAnimations = source.AnimationList is { Count: > 0 };
            if (hasAnimations && !profile.IncludeAnimations)
            {
                return false;
            }

            if (hasAnimations && profile.AnimationSampling is AnimationSamplingMode.Resample30Fps or AnimationSamplingMode.Resample60Fps)
            {
                return false;
            }

            if (!profile.IncludeBlendShapes && source.MorphList is { Count: > 0 })
            {
                return false;
            }

            int maxUvs = Math.Clamp(profile.MaxUvChannels, 0, 8);
            var meshes = source.MeshList;
            if (meshes != null)
            {
                for (int i = 0; i < meshes.Count; i++)
                {
                    var mesh = meshes[i];
                    if (mesh == null)
                    {
                        continue;
                    }

                    if (!profile.IncludeSkins && mesh.BoneList is { Count: > 0 })
                    {
                        return false;
                    }

                    if (!profile.IncludeTangents && mesh.hasTangent)
                    {
                        return false;
                    }

                    if (!profile.IncludeVertexColors && mesh.hasColor)
                    {
                        return false;
                    }

                    var hasUv = mesh.hasUV;
                    if (hasUv != null)
                    {
                        int activeUvCount = 0;
                        for (int u = 0; u < hasUv.Length; u++)
                        {
                            if (hasUv[u])
                            {
                                activeUvCount++;
                                if (activeUvCount > maxUvs)
                                {
                                    return false;
                                }
                            }
                        }
                    }
                }
            }

            return true;
        }

        private static GltfExportStatistics? WriteModel(IImported exportSource, string outputPath,
            ModelExportProfile profile, ExportCoordinateConvention effectiveConvention)
        {
            switch (profile.Format)
            {
                case ModelExportFormat.Glb:
                case ModelExportFormat.Gltf:
                {
                    bool binary = profile.Format == ModelExportFormat.Glb;
                    using var exporter = new GltfExporter(
                        binary: binary,
                        scaleFactor: effectiveConvention.EffectivePositionScale,
                        exportSkins: profile.IncludeSkins,
                        exportAnimations: profile.IncludeAnimations,
                        exportBlendShape: profile.IncludeBlendShapes,
                        exportVertexColors: profile.IncludeVertexColors,
                        enableInstancing: profile.EnableInstancing);
                    exporter.Export(exportSource, outputPath);
                    return exporter.LastExportStats;
                }
                case ModelExportFormat.Usda:
                case ModelExportFormat.Usdz:
                {
                    var usdOpts = profile.UsdOptions?.Clone() ?? new UsdExportOptions();
                    usdOpts.UpAxis = effectiveConvention.UpAxis;
                    usdOpts.ScaleFactor = effectiveConvention.EffectivePositionScale;
                    usdOpts.IncludeVertexColors = profile.IncludeVertexColors && usdOpts.IncludeVertexColors;
                    usdOpts.MaxUvChannels = Math.Clamp(profile.MaxUvChannels, 0, 8);

                    if (profile.Format == ModelExportFormat.Usdz)
                    {
                        UsdzPackageWriter.ExportFile(exportSource, outputPath, usdOpts);
                    }
                    else
                    {
                        UsdaWriter.ExportFile(exportSource, outputPath, usdOpts);
                    }
                    return null;
                }
                case ModelExportFormat.Fbx:
                {
                    bool is60Fps = profile.AnimationSampling == AnimationSamplingMode.Resample60Fps;
                    var fbxMeta = effectiveConvention.GetFbxAxisMetadata();
                    var exporter = new FbxSharpieExporter(
                        fileName: outputPath,
                        scaleFactor: profile.ScaleFactor,
                        versionIndex: profile.FbxVersionIndex,
                        isAscii: profile.FbxAscii,
                        is60Fps: is60Fps,
                        exportSkins: profile.IncludeSkins,
                        exportAnimations: profile.IncludeAnimations,
                        exportBlendShape: profile.IncludeBlendShapes,
                        castToBone: profile.CastToBone,
                        boneSize: profile.BoneSize,
                        exportMeshes: true,
                        writeExportReport: profile.WriteCompanionReport,
                        axisMetadata: fbxMeta,
                        deterministicTimestamps: true);
                    exporter.Export(exportSource, outputPath);
                    return null;
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(profile), profile.Format, "Unsupported model format.");
            }
        }

        public static InterchangeAssetSummary Summarize(IImported imported)
        {
            ArgumentNullException.ThrowIfNull(imported);

            int frameCount = CountFrames(imported.RootFrame);
            int meshCount = imported.MeshList?.Count ?? 0;
            int submeshCount = 0;
            int vertexCount = 0;
            int triangleCount = 0;
            int maxUvChannels = 0;
            bool hasNormals = false;
            bool hasTangents = false;
            bool hasVertexColors = false;
            int skinCount = 0;
            var uniqueBones = new HashSet<string>(StringComparer.Ordinal);

            if (imported.MeshList != null)
            {
                for (int i = 0; i < imported.MeshList.Count; i++)
                {
                    var mesh = imported.MeshList[i];
                    if (mesh == null) continue;

                    vertexCount += mesh.EffectiveVertexCount;
                    if (mesh.hasNormal) hasNormals = true;
                    if (mesh.hasTangent) hasTangents = true;
                    if (mesh.hasColor) hasVertexColors = true;

                    if (mesh.hasUV != null)
                    {
                        int uvCount = 0;
                        for (int u = 0; u < mesh.hasUV.Length; u++)
                        {
                            if (mesh.hasUV[u]) uvCount++;
                        }
                        if (uvCount > maxUvChannels) maxUvChannels = uvCount;
                    }

                    var flatSubs = mesh.GetFlatSubmeshes();
                    if (flatSubs != null)
                    {
                        submeshCount += flatSubs.Length;
                        for (int s = 0; s < flatSubs.Length; s++)
                        {
                            triangleCount += (flatSubs[s]?.IndexCount ?? 0) / 3;
                        }
                    }
                    else if (mesh.SubmeshList != null)
                    {
                        submeshCount += mesh.SubmeshList.Count;
                        for (int s = 0; s < mesh.SubmeshList.Count; s++)
                        {
                            triangleCount += mesh.SubmeshList[s]?.FaceList?.Count ?? 0;
                        }
                    }

                    if (mesh.BoneList != null && mesh.BoneList.Count > 0)
                    {
                        skinCount++;
                        for (int b = 0; b < mesh.BoneList.Count; b++)
                        {
                            var bonePath = mesh.BoneList[b]?.Path;
                            if (!string.IsNullOrEmpty(bonePath))
                            {
                                uniqueBones.Add(bonePath);
                            }
                        }
                    }
                }
            }

            int blendShapeCount = imported.MorphList?.Count ?? 0;
            int blendShapeChannelCount = 0;
            if (imported.MorphList != null)
            {
                for (int i = 0; i < imported.MorphList.Count; i++)
                {
                    blendShapeChannelCount += imported.MorphList[i]?.Channels?.Count ?? 0;
                }
            }

            return new InterchangeAssetSummary
            {
                FrameCount = frameCount,
                MeshCount = meshCount,
                SubmeshCount = submeshCount,
                VertexCount = vertexCount,
                TriangleCount = triangleCount,
                MaxUvChannels = maxUvChannels,
                HasNormals = hasNormals,
                HasTangents = hasTangents,
                HasVertexColors = hasVertexColors,
                MaterialCount = imported.MaterialList?.Count ?? 0,
                TextureCount = imported.TextureList?.Count ?? 0,
                SkinCount = skinCount,
                BoneCount = uniqueBones.Count,
                BlendShapeCount = blendShapeCount,
                BlendShapeChannelCount = blendShapeChannelCount,
                AnimationClipCount = imported.AnimationList?.Count ?? 0,
                CameraCount = imported.CameraList?.Count ?? 0,
                LightCount = imported.LightList?.Count ?? 0
            };
        }

        private static AdaptedImported BuildAdaptedView(
            IImported source,
            ModelExportProfile profile,
            ExportCoordinateConvention convention,
            IReadOnlyCollection<string>? selectedFramePaths,
            HashSet<int>? selectedClipIndices,
            List<InterchangeLossEntry> losses)
        {
            bool applyZUp = profile.Format == ModelExportFormat.Fbx && convention.UpAxis == UpAxisKind.ZUp;
            NumMat4 zUpBasis = applyZUp ? convention.GetBasisFromImportedRhYUp() : NumMat4.Identity;
            NumMat4 zUpBasisInv = applyZUp ? NumMat4.Transpose(zUpBasis) : NumMat4.Identity;

            HashSet<string>? allowedFramePaths = null;
            if (selectedFramePaths != null && selectedFramePaths.Count > 0 && source.RootFrame != null)
            {
                allowedFramePaths = ResolveSelectedDependencyFramePaths(source, selectedFramePaths, profile.DependencyScope);
            }

            var frameCloneMap = new Dictionary<ImportedFrame, ImportedFrame>();
            var clonedRoot = source.RootFrame != null
                ? CloneFrame(source.RootFrame, allowedFramePaths, applyZUp, zUpBasis, zUpBasisInv, frameCloneMap, isRoot: true)
                : new ImportedFrame { Name = "SceneRoot", LocalScale = Vector3.One };

            var adapted = new AdaptedImported
            {
                RootFrame = clonedRoot ?? new ImportedFrame { Name = "SceneRoot", LocalScale = Vector3.One }
            };

            var usedMaterialNames = new HashSet<string>(StringComparer.Ordinal);
            if (source.MeshList != null)
            {
                for (int i = 0; i < source.MeshList.Count; i++)
                {
                    var mesh = source.MeshList[i];
                    if (mesh == null) continue;
                    if (allowedFramePaths != null && !allowedFramePaths.Contains(NormalizePath(mesh.Path)))
                    {
                        continue;
                    }

                    var clonedMesh = CloneMesh(mesh, profile, applyZUp, zUpBasis, zUpBasisInv, frameCloneMap, losses);
                    adapted.MeshList.Add(clonedMesh);
                    var flatSubs = clonedMesh.GetFlatSubmeshes();
                    if (flatSubs != null)
                    {
                        for (int s = 0; s < flatSubs.Length; s++)
                        {
                            var matName = flatSubs[s]?.Material;
                            if (!string.IsNullOrEmpty(matName))
                            {
                                usedMaterialNames.Add(matName);
                            }
                        }
                    }
                    else
                    {
                        for (int s = 0; s < clonedMesh.SubmeshList.Count; s++)
                        {
                            var matName = clonedMesh.SubmeshList[s].Material;
                            if (!string.IsNullOrEmpty(matName))
                            {
                                usedMaterialNames.Add(matName);
                            }
                        }
                    }
                }
            }

            var usedTextureNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (source.MaterialList != null)
            {
                for (int i = 0; i < source.MaterialList.Count; i++)
                {
                    var mat = source.MaterialList[i];
                    if (mat == null) continue;
                    if (allowedFramePaths != null && usedMaterialNames.Count > 0 && !usedMaterialNames.Contains(mat.Name))
                    {
                        continue;
                    }

                    adapted.MaterialList.Add(mat);
                    if (mat.Textures != null)
                    {
                        for (int t = 0; t < mat.Textures.Count; t++)
                        {
                            if (!string.IsNullOrEmpty(mat.Textures[t].Name))
                            {
                                usedTextureNames.Add(mat.Textures[t].Name);
                            }
                        }
                    }
                }
            }

            if (source.TextureList != null)
            {
                for (int i = 0; i < source.TextureList.Count; i++)
                {
                    var tex = source.TextureList[i];
                    if (tex == null) continue;
                    if (allowedFramePaths != null && usedTextureNames.Count > 0 && !tex.ExplicitlySelected && !usedTextureNames.Contains(tex.Name))
                    {
                        continue;
                    }
                    adapted.TextureList.Add(tex);
                }
            }

            if (profile.IncludeBlendShapes && source.MorphList != null)
            {
                for (int i = 0; i < source.MorphList.Count; i++)
                {
                    var morph = source.MorphList[i];
                    if (morph == null) continue;
                    if (allowedFramePaths != null && !allowedFramePaths.Contains(NormalizePath(morph.Path)))
                    {
                        continue;
                    }
                    adapted.MorphList.Add(CloneMorph(morph, applyZUp, zUpBasis));
                }
            }

            if (profile.IncludeAnimations && source.AnimationList != null)
            {
                float? targetFps = profile.AnimationSampling switch
                {
                    AnimationSamplingMode.Resample30Fps => 30f,
                    AnimationSamplingMode.Resample60Fps => 60f,
                    _ => null
                };

                for (int i = 0; i < source.AnimationList.Count; i++)
                {
                    if (selectedClipIndices != null && !selectedClipIndices.Contains(i))
                    {
                        continue;
                    }
                    var anim = source.AnimationList[i];
                    if (anim == null) continue;
                    adapted.AnimationList.Add(CloneAnimation(anim, allowedFramePaths, applyZUp, zUpBasis, zUpBasisInv, targetFps));
                }
            }

            if (source.CameraList != null)
            {
                for (int i = 0; i < source.CameraList.Count; i++)
                {
                    var cam = source.CameraList[i];
                    if (cam == null) continue;
                    if (allowedFramePaths != null && !allowedFramePaths.Contains(NormalizePath(cam.Path)))
                    {
                        continue;
                    }
                    adapted.CameraList.Add(cam);
                }
            }

            if (source.LightList != null)
            {
                for (int i = 0; i < source.LightList.Count; i++)
                {
                    var light = source.LightList[i];
                    if (light == null) continue;
                    if (allowedFramePaths != null && !allowedFramePaths.Contains(NormalizePath(light.Path)))
                    {
                        continue;
                    }
                    adapted.LightList.Add(light);
                }
            }

            return adapted;
        }

        private static HashSet<string> ResolveSelectedDependencyFramePaths(
            IImported source,
            IReadOnlyCollection<string> selectedFramePaths,
            ModelDependencyScope scope)
        {
            var allowed = new HashSet<string>(StringComparer.Ordinal);
            var normalizedSelected = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in selectedFramePaths)
            {
                if (!string.IsNullOrWhiteSpace(p))
                {
                    normalizedSelected.Add(NormalizePath(p));
                }
            }

            if (source.RootFrame == null)
            {
                return allowed;
            }

            var allFrames = new List<ImportedFrame>();
            CollectFrames(source.RootFrame, allFrames);

            // Include selected frames, their ancestors (so hierarchy remains connected), and descendants.
            for (int i = 0; i < allFrames.Count; i++)
            {
                var frame = allFrames[i];
                var path = NormalizePath(frame.Path);
                if (!normalizedSelected.Contains(path))
                {
                    continue;
                }

                AddFrameWithAncestors(frame, allowed);
                AddFrameDescendants(frame, allowed);
            }

            // Include skinning bone hierarchies for selected meshes when dependencies are requested.
            if (scope != ModelDependencyScope.SelectedOnly && source.MeshList != null)
            {
                var frameByPath = new Dictionary<string, ImportedFrame>(StringComparer.Ordinal);
                for (int i = 0; i < allFrames.Count; i++)
                {
                    frameByPath[NormalizePath(allFrames[i].Path)] = allFrames[i];
                }

                for (int i = 0; i < source.MeshList.Count; i++)
                {
                    var mesh = source.MeshList[i];
                    if (mesh == null || !allowed.Contains(NormalizePath(mesh.Path)) || mesh.BoneList == null)
                    {
                        continue;
                    }

                    for (int b = 0; b < mesh.BoneList.Count; b++)
                    {
                        var bonePath = NormalizePath(mesh.BoneList[b]?.Path);
                        if (frameByPath.TryGetValue(bonePath, out var boneFrame))
                        {
                            AddFrameWithAncestors(boneFrame, allowed);
                        }
                    }
                }
            }

            return allowed;
        }

        private static void CollectFrames(ImportedFrame frame, List<ImportedFrame> list)
        {
            list.Add(frame);
            for (int i = 0; i < frame.Count; i++)
            {
                CollectFrames(frame[i], list);
            }
        }

        private static void AddFrameWithAncestors(ImportedFrame? frame, HashSet<string> allowed)
        {
            var curr = frame;
            while (curr != null)
            {
                allowed.Add(NormalizePath(curr.Path));
                curr = curr.Parent;
            }
        }

        private static void AddFrameDescendants(ImportedFrame frame, HashSet<string> allowed)
        {
            allowed.Add(NormalizePath(frame.Path));
            for (int i = 0; i < frame.Count; i++)
            {
                AddFrameDescendants(frame[i], allowed);
            }
        }

        private static ImportedFrame? CloneFrame(
            ImportedFrame source,
            HashSet<string>? allowedPaths,
            bool applyZUp,
            NumMat4 zUpBasis,
            NumMat4 zUpBasisInv,
            Dictionary<ImportedFrame, ImportedFrame> cloneMap,
            bool isRoot)
        {
            var path = NormalizePath(source.Path);
            if (!isRoot && allowedPaths != null && !allowedPaths.Contains(path))
            {
                return null;
            }

            var pos = source.LocalPosition;
            var rot = source.LocalRotation;
            var scale = source.LocalScale;

            if (applyZUp)
            {
                pos = ToAsVec3(NumVec3.Transform(ToNumVec3(pos), zUpBasis));
                var rotMat = EulerDegreesToMatrix(rot);
                var convertedRotMat = zUpBasisInv * rotMat * zUpBasis;
                rot = MatrixToEulerDegrees(convertedRotMat);
                // Permute local scale axes alongside the 90-degree X basis rotation (Y <-> Z).
                scale = new Vector3(scale.X, scale.Z, scale.Y);
            }

            var clone = new ImportedFrame(source.Count)
            {
                Name = source.Name,
                LocalPosition = pos,
                LocalRotation = rot,
                LocalScale = scale,
                Extras = source.Extras,
                IsInitiallyHidden = source.IsInitiallyHidden,
                HiddenReason = source.HiddenReason
            };
            cloneMap[source] = clone;

            for (int i = 0; i < source.Count; i++)
            {
                var childClone = CloneFrame(source[i], allowedPaths, applyZUp, zUpBasis, zUpBasisInv, cloneMap, isRoot: false);
                if (childClone != null)
                {
                    clone.AddChild(childClone);
                }
            }

            return clone;
        }

        private static ImportedMesh CloneMesh(
            ImportedMesh source,
            ModelExportProfile profile,
            bool applyZUp,
            NumMat4 zUpBasis,
            NumMat4 zUpBasisInv,
            Dictionary<ImportedFrame, ImportedFrame> frameCloneMap,
            List<InterchangeLossEntry> losses)
        {
            int maxUvs = Math.Clamp(profile.MaxUvChannels, 0, 8);
            bool[]? sourceHasUv = source.hasUV;
            bool[] clonedHasUv = sourceHasUv != null ? new bool[sourceHasUv.Length] : Array.Empty<bool>();
            int activeUvCount = 0;
            int droppedUvCount = 0;
            if (sourceHasUv != null)
            {
                for (int u = 0; u < sourceHasUv.Length; u++)
                {
                    if (!sourceHasUv[u]) continue;
                    activeUvCount++;
                    if (activeUvCount <= maxUvs)
                    {
                        clonedHasUv[u] = true;
                    }
                    else
                    {
                        droppedUvCount++;
                    }
                }
            }

            if (droppedUvCount > 0)
            {
                losses.Add(new InterchangeLossEntry
                {
                    Category = InterchangeLossCategory.UvChannel,
                    Severity = InterchangeLossSeverity.Loss,
                    Subject = source.Path,
                    Message = $"Mesh '{source.Path}' has {activeUvCount} UV channels; {droppedUvCount} extra UV channel(s) were omitted due to profile MaxUvChannels={maxUvs}.",
                    FormatLimit = $"MaxUvChannels={maxUvs}"
                });
            }

            List<ImportedBone>? clonedBones = null;
            if (profile.IncludeSkins && source.BoneList != null)
            {
                clonedBones = new List<ImportedBone>(source.BoneList.Count);
                for (int i = 0; i < source.BoneList.Count; i++)
                {
                    var b = source.BoneList[i];
                    var mat = b.Matrix;
                    if (applyZUp)
                    {
                        var numMat = ToNumMat4(mat);
                        var converted = zUpBasisInv * numMat * zUpBasis;
                        mat = ToAsMat4(converted);
                    }
                    clonedBones.Add(new ImportedBone
                    {
                        Path = b.Path,
                        Matrix = mat
                    });
                }
            }

            ImportedFrame? clonedTargetFrame = null;
            if (source.TargetFrame != null)
            {
                frameCloneMap.TryGetValue(source.TargetFrame, out clonedTargetFrame);
            }

            if (source.HasFlatData)
            {
                bool dropTangents = !profile.IncludeTangents && source.hasTangent;
                bool dropColors = !profile.IncludeVertexColors && source.hasColor;
                bool needsFlatTransform = applyZUp || droppedUvCount > 0 || dropTangents || dropColors;

                var flatClone = new ImportedMesh
                {
                    Path = source.Path,
                    SourceMeshName = source.SourceMeshName,
                    GeometryKey = applyZUp ? $"{source.GeometryKey}_zup" : source.GeometryKey,
                    TargetFrame = clonedTargetFrame,
                    BoneList = clonedBones,
                    hasNormal = source.hasNormal,
                    hasUV = clonedHasUv,
                    hasTangent = profile.IncludeTangents && source.hasTangent,
                    hasColor = profile.IncludeVertexColors && source.hasColor
                };

                if (!needsFlatTransform)
                {
                    if (source.FlatData != null)
                    {
                        flatClone.SetFlatData(source.FlatData);
                    }
                    else if (source.SpilledFlatData != null)
                    {
                        flatClone.SetSpilledFlatData(source.SpilledFlatData);
                    }
                    return flatClone;
                }

                var srcFlat = source.TryReadFlatData();
                if (srcFlat != null)
                {
                    flatClone.SetFlatData(CloneFlatMeshData(srcFlat, clonedHasUv, profile, source.hasTangent, applyZUp, zUpBasis));
                    return flatClone;
                }
            }

            var clonedVertices = new List<ImportedVertex>(source.VertexList?.Count ?? 0);
            if (source.VertexList != null)
            {
                for (int i = 0; i < source.VertexList.Count; i++)
                {
                    var v = source.VertexList[i];
                    var pos = applyZUp ? ToAsVec3(NumVec3.Transform(ToNumVec3(v.Vertex), zUpBasis)) : v.Vertex;
                    var norm = applyZUp ? ToAsVec3(NumVec3.TransformNormal(ToNumVec3(v.Normal), zUpBasis)) : v.Normal;
                    var tan = v.Tangent;
                    if (applyZUp && source.hasTangent)
                    {
                        var tVec = NumVec3.TransformNormal(new NumVec3(tan.X, tan.Y, tan.Z), zUpBasis);
                        tan = new Vector4(tVec.X, tVec.Y, tVec.Z, tan.W);
                    }

                    clonedVertices.Add(new ImportedVertex
                    {
                        Vertex = pos,
                        Normal = norm,
                        Tangent = profile.IncludeTangents ? tan : default,
                        Color = profile.IncludeVertexColors ? v.Color : default,
                        UV = v.UV,
                        Weights = v.Weights,
                        BoneIndices = v.BoneIndices
                    });
                }
            }

            return new ImportedMesh
            {
                Path = source.Path,
                SourceMeshName = source.SourceMeshName,
                GeometryKey = applyZUp ? $"{source.GeometryKey}_zup" : source.GeometryKey,
                TargetFrame = clonedTargetFrame,
                VertexList = clonedVertices,
                SubmeshList = source.SubmeshList ?? new List<ImportedSubmesh>(),
                BoneList = clonedBones,
                hasNormal = source.hasNormal,
                hasUV = clonedHasUv,
                hasTangent = profile.IncludeTangents && source.hasTangent,
                hasColor = profile.IncludeVertexColors && source.hasColor
            };
        }

        private static ImportedFlatMeshData CloneFlatMeshData(
            ImportedFlatMeshData source,
            bool[] clonedHasUv,
            ModelExportProfile profile,
            bool sourceHasTangent,
            bool applyZUp,
            NumMat4 zUpBasis)
        {
            float[] positions = source.Positions;
            if (applyZUp && positions.Length >= 3)
            {
                var transformed = new float[positions.Length];
                for (int i = 0; i + 2 < positions.Length; i += 3)
                {
                    var p = NumVec3.Transform(new NumVec3(positions[i], positions[i + 1], positions[i + 2]), zUpBasis);
                    transformed[i] = p.X;
                    transformed[i + 1] = p.Y;
                    transformed[i + 2] = p.Z;
                }
                positions = transformed;
            }

            float[]? normals = source.Normals;
            if (applyZUp && normals != null && normals.Length >= 3)
            {
                var transformed = new float[normals.Length];
                for (int i = 0; i + 2 < normals.Length; i += 3)
                {
                    var n = NumVec3.TransformNormal(new NumVec3(normals[i], normals[i + 1], normals[i + 2]), zUpBasis);
                    transformed[i] = n.X;
                    transformed[i + 1] = n.Y;
                    transformed[i + 2] = n.Z;
                }
                normals = transformed;
            }

            float[]? tangents = profile.IncludeTangents ? source.Tangents : null;
            if (applyZUp && sourceHasTangent && tangents != null && tangents.Length >= 4)
            {
                var transformed = new float[tangents.Length];
                for (int i = 0; i + 3 < tangents.Length; i += 4)
                {
                    var t = NumVec3.TransformNormal(new NumVec3(tangents[i], tangents[i + 1], tangents[i + 2]), zUpBasis);
                    transformed[i] = t.X;
                    transformed[i + 1] = t.Y;
                    transformed[i + 2] = t.Z;
                    transformed[i + 3] = tangents[i + 3];
                }
                tangents = transformed;
            }

            float[]? colors = profile.IncludeVertexColors ? source.Colors : null;

            float[]?[]? uvs = null;
            if (source.Uvs != null)
            {
                uvs = new float[]?[source.Uvs.Length];
                int limit = Math.Min(source.Uvs.Length, clonedHasUv.Length);
                for (int u = 0; u < limit; u++)
                {
                    if (clonedHasUv[u])
                    {
                        uvs[u] = source.Uvs[u];
                    }
                }
            }

            return new ImportedFlatMeshData
            {
                VertexCount = source.VertexCount,
                Positions = positions,
                Normals = normals,
                Tangents = tangents,
                Colors = colors,
                Uvs = uvs,
                Indices = source.Indices,
                Submeshes = source.Submeshes
            };
        }

        private static ImportedMorph CloneMorph(ImportedMorph source, bool applyZUp, NumMat4 zUpBasis)
        {
            if (!applyZUp)
            {
                return source;
            }

            var clone = new ImportedMorph { Path = source.Path };
            if (source.Channels != null)
            {
                for (int c = 0; c < source.Channels.Count; c++)
                {
                    var ch = source.Channels[c];
                    var chClone = new ImportedMorphChannel { Name = ch.Name };
                    if (ch.KeyframeList != null)
                    {
                        for (int k = 0; k < ch.KeyframeList.Count; k++)
                        {
                            var kf = ch.KeyframeList[k];
                            var kfClone = new ImportedMorphKeyframe
                            {
                                hasNormals = kf.hasNormals,
                                hasTangents = kf.hasTangents,
                                Weight = kf.Weight
                            };
                            if (kf.VertexList != null)
                            {
                                for (int v = 0; v < kf.VertexList.Count; v++)
                                {
                                    var mv = kf.VertexList[v];
                                    var pos = ToAsVec3(NumVec3.Transform(ToNumVec3(mv.Vertex.Vertex), zUpBasis));
                                    var norm = ToAsVec3(NumVec3.TransformNormal(ToNumVec3(mv.Vertex.Normal), zUpBasis));
                                    var tVec = NumVec3.TransformNormal(new NumVec3(mv.Vertex.Tangent.X, mv.Vertex.Tangent.Y, mv.Vertex.Tangent.Z), zUpBasis);
                                    kfClone.VertexList.Add(new ImportedMorphVertex
                                    {
                                        Index = mv.Index,
                                        Vertex = new ImportedVertex
                                        {
                                            Vertex = pos,
                                            Normal = norm,
                                            Tangent = new Vector4(tVec.X, tVec.Y, tVec.Z, mv.Vertex.Tangent.W)
                                        }
                                    });
                                }
                            }
                            chClone.KeyframeList.Add(kfClone);
                        }
                    }
                    clone.Channels.Add(chClone);
                }
            }
            return clone;
        }

        private static ImportedKeyframedAnimation CloneAnimation(
            ImportedKeyframedAnimation source,
            HashSet<string>? allowedPaths,
            bool applyZUp,
            NumMat4 zUpBasis,
            NumMat4 zUpBasisInv,
            float? resampleFps)
        {
            var clone = new ImportedKeyframedAnimation
            {
                Name = source.Name,
                SampleRate = resampleFps ?? source.SampleRate
            };

            if (source.TrackList == null)
            {
                return clone;
            }

            for (int i = 0; i < source.TrackList.Count; i++)
            {
                var track = source.TrackList[i];
                if (track == null) continue;
                if (allowedPaths != null && !string.IsNullOrEmpty(track.Path) && !allowedPaths.Contains(NormalizePath(track.Path)))
                {
                    continue;
                }

                var translations = TransformVec3Keyframes(track.Translations, applyZUp, v => ToAsVec3(NumVec3.Transform(ToNumVec3(v), zUpBasis)));
                var rotations = TransformVec3Keyframes(track.Rotations, applyZUp, v => MatrixToEulerDegrees(zUpBasisInv * EulerDegreesToMatrix(v) * zUpBasis));
                var scalings = TransformVec3Keyframes(track.Scalings, applyZUp, v => new Vector3(v.X, v.Z, v.Y));

                if (resampleFps.HasValue && resampleFps.Value > 0f)
                {
                    translations = ResampleVec3Keyframes(translations, resampleFps.Value);
                    rotations = ResampleVec3Keyframes(rotations, resampleFps.Value);
                    scalings = ResampleVec3Keyframes(scalings, resampleFps.Value);
                }

                var trackClone = new ImportedAnimationKeyframedTrack
                {
                    Path = track.Path,
                    Translations = translations,
                    Rotations = rotations,
                    Scalings = scalings,
                    Visibilities = new List<ImportedKeyframe<float>>(track.Visibilities),
                    BlendShapes = new List<ImportedBlendShape>(track.BlendShapes)
                };

                clone.TrackList.Add(trackClone);
            }

            return clone;
        }

        private static List<ImportedKeyframe<Vector3>> TransformVec3Keyframes(
            List<ImportedKeyframe<Vector3>> keys,
            bool transform,
            Func<Vector3, Vector3> fn)
        {
            var result = new List<ImportedKeyframe<Vector3>>(keys.Count);
            for (int i = 0; i < keys.Count; i++)
            {
                var k = keys[i];
                result.Add(new ImportedKeyframe<Vector3>(k.time, transform ? fn(k.value) : k.value, k.isStepped));
            }
            return result;
        }

        private static List<ImportedKeyframe<Vector3>> ResampleVec3Keyframes(List<ImportedKeyframe<Vector3>> keys, float fps)
        {
            if (keys.Count < 2 || fps <= 0f)
            {
                return keys;
            }

            float start = keys[0].time;
            float end = keys[keys.Count - 1].time;
            if (!float.IsFinite(start) || !float.IsFinite(end) || end <= start)
            {
                return keys;
            }

            float step = 1f / fps;
            int count = Math.Clamp((int)MathF.Ceiling((end - start) * fps) + 1, 2, 100_000);
            var resampled = new List<ImportedKeyframe<Vector3>>(count);
            int seg = 0;

            for (int i = 0; i < count; i++)
            {
                float t = i == count - 1 ? end : MathF.Min(end, start + i * step);
                while (seg + 1 < keys.Count - 1 && keys[seg + 1].time < t)
                {
                    seg++;
                }

                var k0 = keys[seg];
                var k1 = keys[seg + 1];
                Vector3 val;
                if (k0.isStepped || k1.time <= k0.time)
                {
                    val = k0.value;
                }
                else
                {
                    float alpha = Math.Clamp((t - k0.time) / (k1.time - k0.time), 0f, 1f);
                    val = new Vector3(
                        k0.value.X + (k1.value.X - k0.value.X) * alpha,
                        k0.value.Y + (k1.value.Y - k0.value.Y) * alpha,
                        k0.value.Z + (k1.value.Z - k0.value.Z) * alpha);
                }

                resampled.Add(new ImportedKeyframe<Vector3>(t, val, k0.isStepped));
            }

            return resampled;
        }

        private static void CollectPreExportLosses(
            IImported source,
            ModelExportProfile profile,
            ExportCoordinateConvention convention,
            List<InterchangeLossEntry> losses)
        {
            bool isFbx = profile.Format == ModelExportFormat.Fbx;
            bool isGltf = profile.Format == ModelExportFormat.Glb || profile.Format == ModelExportFormat.Gltf;

            if (source.MeshList != null)
            {
                for (int i = 0; i < source.MeshList.Count; i++)
                {
                    var mesh = source.MeshList[i];
                    if (mesh == null) continue;

                    if (mesh.hasColor && !profile.IncludeVertexColors)
                    {
                        losses.Add(new InterchangeLossEntry
                        {
                            Category = InterchangeLossCategory.VertexAttribute,
                            Severity = InterchangeLossSeverity.Loss,
                            Subject = mesh.Path,
                            Message = $"Vertex colors on mesh '{mesh.Path}' were excluded by profile '{profile.Name}'.",
                            FormatLimit = "IncludeVertexColors=false"
                        });
                    }

                    if (mesh.hasTangent && !profile.IncludeTangents)
                    {
                        losses.Add(new InterchangeLossEntry
                        {
                            Category = InterchangeLossCategory.VertexAttribute,
                            Severity = InterchangeLossSeverity.Loss,
                            Subject = mesh.Path,
                            Message = $"Tangents on mesh '{mesh.Path}' were excluded by profile '{profile.Name}'.",
                            FormatLimit = "IncludeTangents=false"
                        });
                    }
                    else if (mesh.hasTangent && isFbx)
                    {
                        losses.Add(new InterchangeLossEntry
                        {
                            Category = InterchangeLossCategory.VertexAttribute,
                            Severity = InterchangeLossSeverity.Info,
                            Subject = mesh.Path,
                            Message = $"FBX LayerElementTangent stores 3-component tangent vectors; tangent W handedness sign is represented via LayerElementBinormal on '{mesh.Path}'.",
                            FormatLimit = "FBX LayerElementTangent 3D"
                        });
                    }

                    if (mesh.BoneList != null && mesh.BoneList.Count > 0 && !profile.IncludeSkins)
                    {
                        losses.Add(new InterchangeLossEntry
                        {
                            Category = InterchangeLossCategory.Skinning,
                            Severity = InterchangeLossSeverity.Loss,
                            Subject = mesh.Path,
                            Message = $"Skinning ({mesh.BoneList.Count} bones) on mesh '{mesh.Path}' was excluded by profile '{profile.Name}'.",
                            FormatLimit = "IncludeSkins=false"
                        });
                    }
                }
            }

            if (source.MorphList != null && source.MorphList.Count > 0 && !profile.IncludeBlendShapes)
            {
                losses.Add(new InterchangeLossEntry
                {
                    Category = InterchangeLossCategory.BlendShape,
                    Severity = InterchangeLossSeverity.Loss,
                    Subject = "MorphList",
                    Message = $"{source.MorphList.Count} blend shape set(s) were excluded by profile '{profile.Name}'.",
                    FormatLimit = "IncludeBlendShapes=false"
                });
            }

            if (source.AnimationList != null && source.AnimationList.Count > 0 && !profile.IncludeAnimations)
            {
                losses.Add(new InterchangeLossEntry
                {
                    Category = InterchangeLossCategory.Animation,
                    Severity = InterchangeLossSeverity.Loss,
                    Subject = "AnimationList",
                    Message = $"{source.AnimationList.Count} animation clip(s) were excluded by profile '{profile.Name}'.",
                    FormatLimit = "IncludeAnimations=false"
                });
            }

            if (isFbx)
            {
                if (source.CameraList != null && source.CameraList.Count > 0)
                {
                    losses.Add(new InterchangeLossEntry
                    {
                        Category = InterchangeLossCategory.CameraOrLight,
                        Severity = InterchangeLossSeverity.Loss,
                        Subject = "CameraList",
                        Message = $"FBX exporter does not serialize {source.CameraList.Count} scene camera(s).",
                        FormatLimit = "FBX camera serialization unsupported"
                    });
                }

                if (source.LightList != null && source.LightList.Count > 0)
                {
                    losses.Add(new InterchangeLossEntry
                    {
                        Category = InterchangeLossCategory.CameraOrLight,
                        Severity = InterchangeLossSeverity.Loss,
                        Subject = "LightList",
                        Message = $"FBX exporter does not serialize {source.LightList.Count} scene light(s).",
                        FormatLimit = "FBX light serialization unsupported"
                    });
                }

                if (source.MaterialList != null)
                {
                    for (int i = 0; i < source.MaterialList.Count; i++)
                    {
                        var mat = source.MaterialList[i];
                        if (mat == null) continue;

                        if (mat.Metallic.HasValue || mat.Roughness.HasValue || mat.TransmissionFactor.HasValue || mat.Ior.HasValue)
                        {
                            losses.Add(new InterchangeLossEntry
                            {
                                Category = InterchangeLossCategory.ShaderProperty,
                                Severity = InterchangeLossSeverity.Loss,
                                Subject = mat.Name,
                                Message = $"FBX Phong material model cannot natively represent PBR properties (metallic/roughness/transmission/IOR) on material '{mat.Name}'.",
                                FormatLimit = "FBX Phong ShadingModel"
                            });
                        }

                        var meta = mat.UnityShaderMetadata;
                        if (meta != null && (meta.FloatProperties.Count > 0 || meta.ColorProperties.Count > 0 || meta.Keywords.Count > 0))
                        {
                            losses.Add(new InterchangeLossEntry
                            {
                                Category = InterchangeLossCategory.ShaderProperty,
                                Severity = InterchangeLossSeverity.Warning,
                                Subject = mat.Name,
                                Message = $"Custom Unity shader metadata ('{meta.ShaderName}', {meta.FloatProperties.Count} float / {meta.ColorProperties.Count} color properties) is approximated in FBX Phong material '{mat.Name}'.",
                                FormatLimit = "FBX Phong ShadingModel"
                            });
                        }
                    }
                }
            }
            else if (isGltf && convention.UpAxis == UpAxisKind.ZUp)
            {
                losses.Add(new InterchangeLossEntry
                {
                    Category = InterchangeLossCategory.CoordinateConvention,
                    Severity = InterchangeLossSeverity.Warning,
                    Subject = profile.Name,
                    Message = "glTF 2.0 specification mandates right-handed Y-up coordinates; Z-up axis override was normalized to glTF Y-up.",
                    FormatLimit = "glTF 2.0 Y-up specification"
                });
            }
        }

        private static void CollectGltfPostExportLosses(GltfExportStatistics? stats, List<InterchangeLossEntry> losses)
        {
            if (stats?.MaterialDiagnostics == null)
            {
                return;
            }

            for (int i = 0; i < stats.MaterialDiagnostics.Count; i++)
            {
                var diag = stats.MaterialDiagnostics[i];
                if (diag == null) continue;

                if (diag.Approximations != null)
                {
                    for (int a = 0; a < diag.Approximations.Count; a++)
                    {
                        losses.Add(new InterchangeLossEntry
                        {
                            Category = InterchangeLossCategory.ShaderProperty,
                            Severity = InterchangeLossSeverity.Loss,
                            Subject = diag.MaterialName,
                            Message = diag.Approximations[a],
                            FormatLimit = "glTF 2.0 PBR Metallic-Roughness"
                        });
                    }
                }

                if (diag.IgnoredTextureSlots != null)
                {
                    for (int s = 0; s < diag.IgnoredTextureSlots.Count; s++)
                    {
                        losses.Add(new InterchangeLossEntry
                        {
                            Category = InterchangeLossCategory.Material,
                            Severity = InterchangeLossSeverity.Warning,
                            Subject = diag.MaterialName,
                            Message = $"Texture slot '{diag.IgnoredTextureSlots[s]}' on material '{diag.MaterialName}' has no direct glTF 2.0 PBR slot.",
                            FormatLimit = "glTF 2.0 PBR texture slots"
                        });
                    }
                }
            }
        }

        private static int CountFrames(ImportedFrame? frame)
        {
            if (frame == null) return 0;
            int count = 1;
            for (int i = 0; i < frame.Count; i++)
            {
                count += CountFrames(frame[i]);
            }
            return count;
        }

        private static string NormalizePath(string? path)
        {
            return string.IsNullOrWhiteSpace(path) ? string.Empty : path.Replace('\\', '/').Trim('/');
        }

        private static NumVec3 ToNumVec3(Vector3 v) => new(v.X, v.Y, v.Z);
        private static Vector3 ToAsVec3(NumVec3 v) => new(v.X, v.Y, v.Z);

        private static NumMat4 ToNumMat4(Matrix4x4 m) => new(
            m.M00, m.M01, m.M02, m.M03,
            m.M10, m.M11, m.M12, m.M13,
            m.M20, m.M21, m.M22, m.M23,
            m.M30, m.M31, m.M32, m.M33);

        private static Matrix4x4 ToAsMat4(NumMat4 m)
        {
            var result = new Matrix4x4();
            result.M00 = m.M11; result.M01 = m.M12; result.M02 = m.M13; result.M03 = m.M14;
            result.M10 = m.M21; result.M11 = m.M22; result.M12 = m.M23; result.M13 = m.M24;
            result.M20 = m.M31; result.M21 = m.M32; result.M22 = m.M33; result.M23 = m.M34;
            result.M30 = m.M41; result.M31 = m.M42; result.M32 = m.M43; result.M33 = m.M44;
            return result;
        }

        private static NumMat4 EulerDegreesToMatrix(Vector3 eulerDegrees)
        {
            const float DegToRad = MathF.PI / 180f;
            float rx = eulerDegrees.X * DegToRad;
            float ry = eulerDegrees.Y * DegToRad;
            float rz = eulerDegrees.Z * DegToRad;
            return NumMat4.CreateRotationX(rx) * NumMat4.CreateRotationY(ry) * NumMat4.CreateRotationZ(rz);
        }

        private static Vector3 MatrixToEulerDegrees(NumMat4 m)
        {
            const float RadToDeg = 180f / MathF.PI;
            // Intrinsic XYZ / row-vector R = Rx * Ry * Rz:
            // M13 = -sin(ry), M12 = cos(ry)*sin(rz), M11 = cos(ry)*cos(rz), M23 = sin(rx)*cos(ry), M33 = cos(rx)*cos(ry)
            float sy = Math.Clamp(-m.M13, -1f, 1f);
            float ry = MathF.Asin(sy);
            float rx;
            float rz;
            if (MathF.Abs(MathF.Cos(ry)) > 1e-5f)
            {
                rx = MathF.Atan2(m.M23, m.M33);
                rz = MathF.Atan2(m.M12, m.M11);
            }
            else
            {
                rx = MathF.Atan2(-m.M32, m.M22);
                rz = 0f;
            }
            return new Vector3(rx * RadToDeg, ry * RadToDeg, rz * RadToDeg);
        }
    }
}
