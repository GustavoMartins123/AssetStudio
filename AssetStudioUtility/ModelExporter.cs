using System;

namespace AssetStudio
{
    public enum ModelExportFormat
    {
        Fbx = 0,
        Glb = 1,
        Gltf = 2,
        Usda = 3,
        Usdz = 4
    }

    public static class ModelExporter
    {
        public static string GetModelFileExtension(ModelExportFormat format)
        {
            return format switch
            {
                ModelExportFormat.Glb => ".glb",
                ModelExportFormat.Gltf => ".gltf",
                ModelExportFormat.Usda => ".usda",
                ModelExportFormat.Usdz => ".usdz",
                ModelExportFormat.Fbx => ".fbx",
                _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported model format.")
            };
        }

        internal static IImported PrepareMeshView(IImported imported, bool combineMeshes)
        {
            ArgumentNullException.ThrowIfNull(imported);
            if (!combineMeshes || imported.MeshList is not { Count: > 1 })
                return imported;
            return ModelConverter.CreateCombinedView(imported)
                ?? throw new InvalidOperationException("Mesh combination did not produce a model.");
        }

        public static void ExportFbx(string path, IImported imported,
            bool skins, bool animation, bool blendShape, bool castToBone, float boneSize, float scaleFactor, int versionIndex, bool isAscii,
            bool combineMeshes = false, bool writeExportReport = true, Func<string, string>? stageOutputPath = null)
        {
            var exportSource = PrepareMeshView(imported, combineMeshes);

            var exporter = new FbxSharpieExporter(path, scaleFactor, versionIndex, isAscii, is60Fps: false,
                skins, animation, blendShape, castToBone, boneSize, exportMeshes: true, writeExportReport: writeExportReport,
                axisMetadata: null, deterministicTimestamps: stageOutputPath != null || !isAscii,
                useRelativeTexturePaths: stageOutputPath != null)
            {
                StageOutputPath = stageOutputPath
            };
            exporter.Export(exportSource, path);
        }

        public static void ExportGltf(string path, IImported imported,
            bool binary = true, bool skins = true, bool animation = true, bool blendShape = true, float scaleFactor = 1f,
            bool combineMeshes = false, bool enableInstancing = true)
        {
            _ = ExportGltfWithStats(path, imported, binary, skins, animation, blendShape, scaleFactor, combineMeshes, enableInstancing);
        }

        public static GltfExportStatistics ExportGltfWithStats(string path, IImported imported,
            bool binary = true, bool skins = true, bool animation = true, bool blendShape = true, float scaleFactor = 1f,
            bool combineMeshes = false, bool enableInstancing = true, Func<string, string>? stageOutputPath = null)
        {
            var exportSource = PrepareMeshView(imported, combineMeshes);

            using var exporter = new GltfExporter(binary, scaleFactor, skins, animation, blendShape, enableInstancing: enableInstancing)
            {
                StageOutputPath = stageOutputPath
            };
            exporter.Export(exportSource, path);
            return exporter.LastExportStats;
        }

        public static void ExportModel(string path, IImported imported,
            ModelExportFormat format,
            bool skins, bool animation, bool blendShape, bool castToBone, float boneSize, float scaleFactor, int versionIndex, bool isAscii,
            bool combineMeshes = false, Action<GltfExportStatistics>? gltfStats = null, Func<string, string>? stageOutputPath = null)
        {
            switch (format)
            {
                case ModelExportFormat.Glb:
                case ModelExportFormat.Gltf:
                    var stats = ExportGltfWithStats(path, imported, binary: format == ModelExportFormat.Glb,
                        skins, animation, blendShape, scaleFactor, combineMeshes, stageOutputPath: stageOutputPath);
                    gltfStats?.Invoke(stats);
                    break;
                case ModelExportFormat.Usda:
                    AssetStudio.Interchange.UsdaWriter.ExportFile(imported, path, new AssetStudio.Interchange.UsdExportOptions
                    {
                        ScaleFactor = scaleFactor
                    });
                    break;
                case ModelExportFormat.Usdz:
                    AssetStudio.Interchange.UsdzPackageWriter.ExportFile(imported, path, new AssetStudio.Interchange.UsdExportOptions
                    {
                        ScaleFactor = scaleFactor
                    });
                    break;
                case ModelExportFormat.Fbx:
                    ExportFbx(path, imported, skins, animation, blendShape, castToBone, boneSize, scaleFactor,
                        versionIndex, isAscii, combineMeshes, stageOutputPath: stageOutputPath);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported model format.");
            }
        }
    }
}
