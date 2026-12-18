using System;
using System.Collections.Generic;

namespace AssetStudio.Interchange
{
    public enum ModelWorkflowKind
    {
        Modeling = 0,
        GameEngine = 1,
        Visualization = 2
    }

    public enum AnimationSamplingMode
    {
        NativeKeyframes = 0,
        Resample30Fps = 1,
        Resample60Fps = 2
    }

    public enum ModelDependencyScope
    {
        SelectedOnly = 0,
        SelectedWithDependencies = 1,
        FullScene = 2
    }

    /// <summary>
    /// Named 3D export profile specifying target format, coordinate convention, unit scale,
    /// vertex attribute preservation, animation sampling, and dependency inclusion.
    /// </summary>
    public sealed class ModelExportProfile
    {
        public required string Name { get; init; }
        public ModelWorkflowKind Workflow { get; init; } = ModelWorkflowKind.Modeling;
        public ModelExportFormat Format { get; init; } = ModelExportFormat.Glb;
        public bool FbxAscii { get; init; }
        public int FbxVersionIndex { get; init; } = 4; // 4 => FBX 7400, 5 => FBX 7500
        public ExportCoordinateConvention CoordinateConvention { get; init; } = ExportCoordinateConvention.GltfRightHandedYUpMeters;
        public float ScaleFactor { get; init; } = 1f;
        public bool IncludeSkins { get; init; } = true;
        public bool IncludeAnimations { get; init; } = true;
        public bool IncludeBlendShapes { get; init; } = true;
        public bool IncludeVertexColors { get; init; } = true;
        public bool IncludeTangents { get; init; } = true;
        public int MaxUvChannels { get; init; } = 8;
        public bool CombineMeshes { get; init; }
        public bool EnableInstancing { get; init; } = true;
        public bool CastToBone { get; init; }
        public float BoneSize { get; init; } = 10f;
        public AnimationSamplingMode AnimationSampling { get; init; } = AnimationSamplingMode.NativeKeyframes;
        public ModelDependencyScope DependencyScope { get; init; } = ModelDependencyScope.SelectedWithDependencies;
        public bool WriteCompanionReport { get; init; }
        public bool ValidateOutput { get; init; } = true;
        public UsdExportOptions? UsdOptions { get; init; }

        /// <summary>
        /// Blender modeling workflow: binary FBX 7400, right-handed Z-up, meters, full UV0..UV7, colors, tangents, skins, blend shapes, animations.
        /// </summary>
        public static ModelExportProfile ModelingBlender { get; } = new()
        {
            Name = "Modeling-Blender",
            Workflow = ModelWorkflowKind.Modeling,
            Format = ModelExportFormat.Fbx,
            FbxAscii = false,
            FbxVersionIndex = 4,
            CoordinateConvention = ExportCoordinateConvention.FbxRightHandedZUpMeters,
            ScaleFactor = 1f,
            IncludeSkins = true,
            IncludeAnimations = true,
            IncludeBlendShapes = true,
            IncludeVertexColors = true,
            IncludeTangents = true,
            MaxUvChannels = 8,
            CombineMeshes = false,
            EnableInstancing = true,
            CastToBone = false,
            BoneSize = 10f,
            AnimationSampling = AnimationSamplingMode.NativeKeyframes,
            DependencyScope = ModelDependencyScope.SelectedWithDependencies,
            WriteCompanionReport = false,
            ValidateOutput = true
        };

        /// <summary>
        /// Maya modeling workflow: binary FBX 7400, right-handed Y-up, centimeters (UnitScaleFactor = 100), full UV0..UV7 and attributes.
        /// </summary>
        public static ModelExportProfile ModelingMaya { get; } = new()
        {
            Name = "Modeling-Maya",
            Workflow = ModelWorkflowKind.Modeling,
            Format = ModelExportFormat.Fbx,
            FbxAscii = false,
            FbxVersionIndex = 4,
            CoordinateConvention = ExportCoordinateConvention.FbxRightHandedYUpCentimeters,
            ScaleFactor = 1f,
            IncludeSkins = true,
            IncludeAnimations = true,
            IncludeBlendShapes = true,
            IncludeVertexColors = true,
            IncludeTangents = true,
            MaxUvChannels = 8,
            CombineMeshes = false,
            EnableInstancing = true,
            CastToBone = false,
            BoneSize = 10f,
            AnimationSampling = AnimationSamplingMode.NativeKeyframes,
            DependencyScope = ModelDependencyScope.SelectedWithDependencies,
            WriteCompanionReport = false,
            ValidateOutput = true
        };

        /// <summary>
        /// Unreal Engine workflow: binary FBX 7400, Z-up centimeters, 60fps animation sampling, full skinning and morphs.
        /// </summary>
        public static ModelExportProfile GameEngineUnreal { get; } = new()
        {
            Name = "GameEngine-Unreal",
            Workflow = ModelWorkflowKind.GameEngine,
            Format = ModelExportFormat.Fbx,
            FbxAscii = false,
            FbxVersionIndex = 4,
            CoordinateConvention = ExportCoordinateConvention.FbxRightHandedZUpCentimeters,
            ScaleFactor = 1f,
            IncludeSkins = true,
            IncludeAnimations = true,
            IncludeBlendShapes = true,
            IncludeVertexColors = true,
            IncludeTangents = true,
            MaxUvChannels = 8,
            CombineMeshes = false,
            EnableInstancing = true,
            CastToBone = false,
            BoneSize = 10f,
            AnimationSampling = AnimationSamplingMode.Resample60Fps,
            DependencyScope = ModelDependencyScope.SelectedWithDependencies,
            WriteCompanionReport = false,
            ValidateOutput = true
        };

        /// <summary>
        /// Godot Engine workflow: binary GLB 2.0, right-handed Y-up meters, full PBR, UV0..UV7, vertex colors, tangents, skins, morphs, animations.
        /// </summary>
        public static ModelExportProfile GameEngineGodot { get; } = new()
        {
            Name = "GameEngine-Godot",
            Workflow = ModelWorkflowKind.GameEngine,
            Format = ModelExportFormat.Glb,
            CoordinateConvention = ExportCoordinateConvention.GltfRightHandedYUpMeters,
            ScaleFactor = 1f,
            IncludeSkins = true,
            IncludeAnimations = true,
            IncludeBlendShapes = true,
            IncludeVertexColors = true,
            IncludeTangents = true,
            MaxUvChannels = 8,
            CombineMeshes = false,
            EnableInstancing = true,
            AnimationSampling = AnimationSamplingMode.NativeKeyframes,
            DependencyScope = ModelDependencyScope.SelectedWithDependencies,
            WriteCompanionReport = false,
            ValidateOutput = true
        };

        /// <summary>
        /// Unity re-import workflow: binary FBX 7400, Y-up centimeters (UnitScaleFactor = 100), full vertex attributes and animations.
        /// </summary>
        public static ModelExportProfile GameEngineUnity { get; } = new()
        {
            Name = "GameEngine-Unity",
            Workflow = ModelWorkflowKind.GameEngine,
            Format = ModelExportFormat.Fbx,
            FbxAscii = false,
            FbxVersionIndex = 4,
            CoordinateConvention = ExportCoordinateConvention.FbxRightHandedYUpCentimeters,
            ScaleFactor = 1f,
            IncludeSkins = true,
            IncludeAnimations = true,
            IncludeBlendShapes = true,
            IncludeVertexColors = true,
            IncludeTangents = true,
            MaxUvChannels = 8,
            CombineMeshes = false,
            EnableInstancing = true,
            CastToBone = false,
            BoneSize = 10f,
            AnimationSampling = AnimationSamplingMode.NativeKeyframes,
            DependencyScope = ModelDependencyScope.SelectedWithDependencies,
            WriteCompanionReport = false,
            ValidateOutput = true
        };

        /// <summary>
        /// Web / visualization binary GLB workflow: right-handed Y-up meters, PBR materials, instancing enabled.
        /// </summary>
        public static ModelExportProfile VisualizationWebGlb { get; } = new()
        {
            Name = "Visualization-Web-GLB",
            Workflow = ModelWorkflowKind.Visualization,
            Format = ModelExportFormat.Glb,
            CoordinateConvention = ExportCoordinateConvention.GltfRightHandedYUpMeters,
            ScaleFactor = 1f,
            IncludeSkins = true,
            IncludeAnimations = true,
            IncludeBlendShapes = true,
            IncludeVertexColors = true,
            IncludeTangents = true,
            MaxUvChannels = 8,
            CombineMeshes = false,
            EnableInstancing = true,
            AnimationSampling = AnimationSamplingMode.Resample30Fps,
            DependencyScope = ModelDependencyScope.FullScene,
            WriteCompanionReport = false,
            ValidateOutput = true
        };

        /// <summary>
        /// Web / visualization split glTF + .bin + external textures workflow.
        /// </summary>
        public static ModelExportProfile VisualizationWebGltf { get; } = new()
        {
            Name = "Visualization-Web-glTF",
            Workflow = ModelWorkflowKind.Visualization,
            Format = ModelExportFormat.Gltf,
            CoordinateConvention = ExportCoordinateConvention.GltfRightHandedYUpMeters,
            ScaleFactor = 1f,
            IncludeSkins = true,
            IncludeAnimations = true,
            IncludeBlendShapes = true,
            IncludeVertexColors = true,
            IncludeTangents = true,
            MaxUvChannels = 8,
            CombineMeshes = false,
            EnableInstancing = true,
            AnimationSampling = AnimationSamplingMode.Resample30Fps,
            DependencyScope = ModelDependencyScope.FullScene,
            WriteCompanionReport = false,
            ValidateOutput = true
        };

        /// <summary>
        /// Visualization USDZ package workflow: uncompressed 64-byte aligned USDZ archive with UsdPreviewSurface PBR and embedded textures.
        /// </summary>
        public static ModelExportProfile VisualizationUsdz { get; } = new()
        {
            Name = "Visualization-USDZ",
            Workflow = ModelWorkflowKind.Visualization,
            Format = ModelExportFormat.Usdz,
            CoordinateConvention = ExportCoordinateConvention.GltfRightHandedYUpMeters,
            ScaleFactor = 1f,
            IncludeSkins = false,
            IncludeAnimations = false,
            IncludeBlendShapes = false,
            IncludeVertexColors = true,
            IncludeTangents = false,
            MaxUvChannels = 8,
            CombineMeshes = false,
            EnableInstancing = false,
            DependencyScope = ModelDependencyScope.FullScene,
            WriteCompanionReport = false,
            ValidateOutput = true,
            UsdOptions = new UsdExportOptions
            {
                UpAxis = UpAxisKind.YUp,
                MetersPerUnit = 1f,
                EmbedTexturesInUsdz = true,
                IncludeMaterials = true,
                IncludeNormals = true,
                IncludeUvs = true,
                IncludeVertexColors = true
            }
        };

        /// <summary>
        /// Visualization ASCII USDA workflow: human-readable OpenUSD layer with UsdPreviewSurface PBR and sibling textures.
        /// </summary>
        public static ModelExportProfile VisualizationUsda { get; } = new()
        {
            Name = "Visualization-USDA",
            Workflow = ModelWorkflowKind.Visualization,
            Format = ModelExportFormat.Usda,
            CoordinateConvention = ExportCoordinateConvention.GltfRightHandedYUpMeters,
            ScaleFactor = 1f,
            IncludeSkins = false,
            IncludeAnimations = false,
            IncludeBlendShapes = false,
            IncludeVertexColors = true,
            IncludeTangents = false,
            MaxUvChannels = 8,
            CombineMeshes = false,
            EnableInstancing = false,
            DependencyScope = ModelDependencyScope.FullScene,
            WriteCompanionReport = false,
            ValidateOutput = true,
            UsdOptions = new UsdExportOptions
            {
                UpAxis = UpAxisKind.YUp,
                MetersPerUnit = 1f,
                WriteExternalTexturesForUsda = true,
                IncludeMaterials = true,
                IncludeNormals = true,
                IncludeUvs = true,
                IncludeVertexColors = true
            }
        };

        private static readonly ModelExportProfile[] BuiltInProfiles =
        {
            ModelingBlender,
            ModelingMaya,
            GameEngineUnreal,
            GameEngineGodot,
            GameEngineUnity,
            VisualizationWebGlb,
            VisualizationWebGltf,
            VisualizationUsdz,
            VisualizationUsda
        };

        public static IReadOnlyList<ModelExportProfile> GetBuiltInProfiles() => BuiltInProfiles;

        public static bool TryGetByName(string? name, out ModelExportProfile? profile)
        {
            profile = null;
            if (string.IsNullOrWhiteSpace(name))
            {
                return false;
            }

            var trimmed = name.Trim();
            for (int i = 0; i < BuiltInProfiles.Length; i++)
            {
                if (string.Equals(BuiltInProfiles[i].Name, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    profile = BuiltInProfiles[i];
                    return true;
                }
            }

            return false;
        }
    }
}
