using System;

namespace AssetStudio.Interchange;

internal readonly record struct ModelOutputValidation(
    GltfValidationResult? Gltf = null,
    FbxValidationResult? Fbx = null,
    UsdValidationResult? Usd = null)
{
    internal static ModelOutputValidation Inspect(string path, ModelExportFormat format) => format switch
    {
        ModelExportFormat.Glb => new(Gltf: Gltf2StructuralValidator.ValidateGlbFile(path)),
        ModelExportFormat.Gltf => new(Gltf: Gltf2StructuralValidator.ValidateGltfFile(path)),
        ModelExportFormat.Fbx => new(Fbx: FbxFormatValidator.ValidateFile(path)),
        ModelExportFormat.Usda => new(Usd: UsdFormatValidator.ValidateUsdaFile(path)),
        ModelExportFormat.Usdz => new(Usd: UsdFormatValidator.ValidateUsdzFile(path)),
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported model validation format.")
    };
}
