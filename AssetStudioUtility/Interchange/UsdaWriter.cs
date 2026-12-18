#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace AssetStudio.Interchange
{
    public sealed class UsdExportOptions
    {
        public UpAxisKind UpAxis { get; set; } = UpAxisKind.YUp;
        public float MetersPerUnit { get; set; } = 1.0f;
        public float ScaleFactor { get; set; } = 1.0f;
        public bool IncludeNormals { get; set; } = true;
        public bool IncludeUvs { get; set; } = true;
        public bool IncludeVertexColors { get; set; } = true;
        public bool IncludeMaterials { get; set; } = true;
        public bool WriteExternalTexturesForUsda { get; set; } = true;
        public bool EmbedTexturesInUsdz { get; set; } = true;
        public int MaxUvChannels { get; set; } = 8;

        public UsdExportOptions Clone() => new()
        {
            UpAxis = UpAxis,
            MetersPerUnit = MetersPerUnit,
            ScaleFactor = ScaleFactor,
            IncludeNormals = IncludeNormals,
            IncludeUvs = IncludeUvs,
            IncludeVertexColors = IncludeVertexColors,
            IncludeMaterials = IncludeMaterials,
            WriteExternalTexturesForUsda = WriteExternalTexturesForUsda,
            EmbedTexturesInUsdz = EmbedTexturesInUsdz,
            MaxUvChannels = MaxUvChannels
        };
    }

    public sealed class UsdWriteStatistics
    {
        public int XformCount { get; internal set; }
        public int MeshCount { get; internal set; }
        public int SubmeshCount { get; internal set; }
        public long VertexCount { get; internal set; }
        public long TriangleCount { get; internal set; }
        public int MaterialCount { get; internal set; }
        public int TextureCount { get; internal set; }
        public IReadOnlyList<string> WrittenTextureFiles { get; internal set; } = Array.Empty<string>();
    }

    /// <summary>
    /// Streaming, zero-dependency ASCII OpenUSD (#usda 1.0) scene writer for <see cref="IImported"/> models.
    /// Streams geometry arrays directly to a <see cref="TextWriter"/> without buffering full scenes in memory.
    /// </summary>
    public static class UsdaWriter
    {
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
        private const string RootPrimName = "Root";
        private const string MaterialsScopeName = "Materials";

        public static UsdWriteStatistics ExportFile(
            IImported imported,
            string outputPath,
            UsdExportOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(imported);
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                throw new ArgumentException("Output path cannot be empty.", nameof(outputPath));
            }

            options ??= new UsdExportOptions();
            string fullPath = Path.GetFullPath(outputPath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var texturePathMap = BuildDeterministicTextureMap(imported.TextureList, out var orderedTextures);
            var writtenTextures = new List<string>();

            if (options.IncludeMaterials && options.WriteExternalTexturesForUsda && orderedTextures.Count > 0 && !string.IsNullOrEmpty(dir))
            {
                string texDir = Path.Combine(dir, "textures");
                Directory.CreateDirectory(texDir);
                for (int i = 0; i < orderedTextures.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var (archiveRelPath, tex) = orderedTextures[i];
                    string fileName = Path.GetFileName(archiveRelPath);
                    string targetTexPath = Path.Combine(texDir, fileName);
                    string tmpTex = targetTexPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        using (var fs = new FileStream(tmpTex, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024))
                        {
                            tex.CopyDataTo(fs);
                        }
                        File.Move(tmpTex, targetTexPath, overwrite: true);
                        writtenTextures.Add(targetTexPath);
                    }
                    catch
                    {
                        TryDeleteFile(tmpTex);
                        throw;
                    }
                }
            }

            string tmpUsda = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            UsdWriteStatistics stats;
            try
            {
                using (var fs = new FileStream(tmpUsda, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024))
                using (var writer = new StreamWriter(fs, Utf8NoBom, 64 * 1024) { NewLine = "\n" })
                {
                    stats = WriteTo(
                        imported,
                        writer,
                        options,
                        textureAssetPathResolver: options.WriteExternalTexturesForUsda
                            ? name => TryResolveTexturePath(texturePathMap, name, prefixDotSlash: true)
                            : null,
                        cancellationToken: cancellationToken);
                }

                File.Move(tmpUsda, fullPath, overwrite: true);
            }
            catch
            {
                TryDeleteFile(tmpUsda);
                throw;
            }

            stats.WrittenTextureFiles = writtenTextures;
            return stats;
        }

        public static UsdWriteStatistics WriteTo(
            IImported imported,
            TextWriter writer,
            UsdExportOptions? options = null,
            Func<string, string?>? textureAssetPathResolver = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(imported);
            ArgumentNullException.ThrowIfNull(writer);

            options ??= new UsdExportOptions();
            var stats = new UsdWriteStatistics();

            float scale = float.IsFinite(options.ScaleFactor) && options.ScaleFactor > 0f ? options.ScaleFactor : 1f;
            float metersPerUnit = float.IsFinite(options.MetersPerUnit) && options.MetersPerUnit > 0f ? options.MetersPerUnit : 1f;
            bool zUp = options.UpAxis == UpAxisKind.ZUp;
            string upAxisToken = zUp ? "Z" : "Y";

            writer.Write("#usda 1.0\n");
            writer.Write("(\n");
            writer.Write($"    defaultPrim = \"{RootPrimName}\"\n");
            writer.Write($"    metersPerUnit = {FormatFloat(metersPerUnit)}\n");
            writer.Write($"    upAxis = \"{upAxisToken}\"\n");
            writer.Write("    doc = \"Exported by AssetStudio\"\n");
            writer.Write(")\n\n");

            writer.Write($"def Xform \"{RootPrimName}\" (\n");
            writer.Write("    kind = \"component\"\n");
            writer.Write(")\n{\n");
            stats.XformCount++;

            var materialPrimByName = new Dictionary<string, string>(StringComparer.Ordinal);
            var materialPrimByNameIgnoreCase = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (options.IncludeMaterials && imported.MaterialList != null && imported.MaterialList.Count > 0)
            {
                WriteMaterialsScope(
                    writer,
                    imported.MaterialList,
                    textureAssetPathResolver,
                    materialPrimByName,
                    materialPrimByNameIgnoreCase,
                    stats,
                    cancellationToken);
            }

            // Group meshes by their owning frame (or null for root-attached meshes).
            var meshesByFrame = new Dictionary<ImportedFrame, List<ImportedMesh>>(ReferenceEqualityComparer.Instance);
            var meshesByPath = new Dictionary<string, List<ImportedMesh>>(StringComparer.Ordinal);
            var orphanMeshes = new List<ImportedMesh>();

            if (imported.MeshList != null)
            {
                for (int i = 0; i < imported.MeshList.Count; i++)
                {
                    var mesh = imported.MeshList[i];
                    if (mesh == null || mesh.EffectiveVertexCount <= 0 || !mesh.HasAnySubmeshFaces())
                    {
                        continue;
                    }

                    if (mesh.TargetFrame != null)
                    {
                        if (!meshesByFrame.TryGetValue(mesh.TargetFrame, out var list))
                        {
                            list = new List<ImportedMesh>();
                            meshesByFrame[mesh.TargetFrame] = list;
                        }
                        list.Add(mesh);
                    }
                    else if (!string.IsNullOrWhiteSpace(mesh.Path))
                    {
                        string norm = NormalizePath(mesh.Path);
                        if (!meshesByPath.TryGetValue(norm, out var list))
                        {
                            list = new List<ImportedMesh>();
                            meshesByPath[norm] = list;
                        }
                        list.Add(mesh);
                    }
                    else
                    {
                        orphanMeshes.Add(mesh);
                    }
                }
            }

            var emittedMeshes = new HashSet<ImportedMesh>(ReferenceEqualityComparer.Instance);
            var rootUsedNames = new HashSet<string>(StringComparer.Ordinal) { MaterialsScopeName };

            if (imported.RootFrame != null)
            {
                WriteFrameRecursive(
                    writer,
                    imported.RootFrame,
                    indentLevel: 1,
                    siblingNames: rootUsedNames,
                    meshesByFrame: meshesByFrame,
                    meshesByPath: meshesByPath,
                    emittedMeshes: emittedMeshes,
                    materialPrimByName: materialPrimByName,
                    materialPrimByNameIgnoreCase: materialPrimByNameIgnoreCase,
                    options: options,
                    scale: scale,
                    zUp: zUp,
                    stats: stats,
                    cancellationToken: cancellationToken);
            }

            // Emit any meshes whose TargetFrame or Path was not visited during hierarchy traversal.
            if (imported.MeshList != null)
            {
                for (int i = 0; i < imported.MeshList.Count; i++)
                {
                    var mesh = imported.MeshList[i];
                    if (mesh == null || emittedMeshes.Contains(mesh) || mesh.EffectiveVertexCount <= 0 || !mesh.HasAnySubmeshFaces())
                    {
                        continue;
                    }
                    orphanMeshes.Add(mesh);
                }
            }

            for (int i = 0; i < orphanMeshes.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                WriteMeshPrim(
                    writer,
                    orphanMeshes[i],
                    indentLevel: 1,
                    siblingNames: rootUsedNames,
                    materialPrimByName: materialPrimByName,
                    materialPrimByNameIgnoreCase: materialPrimByNameIgnoreCase,
                    options: options,
                    scale: scale,
                    zUp: zUp,
                    stats: stats,
                    cancellationToken: cancellationToken);
            }

            writer.Write("}\n");
            writer.Flush();
            return stats;
        }

        internal static Dictionary<string, string> BuildDeterministicTextureMap(
            List<ImportedTexture>? textureList,
            out List<(string ArchiveRelativePath, ImportedTexture Texture)> orderedTextures)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            orderedTextures = new List<(string, ImportedTexture)>();
            if (textureList == null || textureList.Count == 0)
            {
                return map;
            }

            var usedFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < textureList.Count; i++)
            {
                var tex = textureList[i];
                if (tex == null || !tex.HasData)
                {
                    continue;
                }

                string rawName = string.IsNullOrWhiteSpace(tex.Name) ? $"texture_{i}" : tex.Name;
                if (map.ContainsKey(rawName))
                {
                    continue;
                }

                string ext = Path.GetExtension(rawName);
                if (string.IsNullOrWhiteSpace(ext) || ext.Length > 8)
                {
                    ext = DetectImageExtension(tex);
                }
                else
                {
                    ext = ext.ToLowerInvariant();
                }

                string stem = SanitizeFileStem(Path.GetFileNameWithoutExtension(rawName), $"texture_{i}");
                string candidate = stem + ext;
                int suffix = 2;
                while (!usedFileNames.Add(candidate))
                {
                    candidate = $"{stem}_{suffix}{ext}";
                    suffix++;
                }

                string relPath = "textures/" + candidate;
                map[rawName] = relPath;
                orderedTextures.Add((relPath, tex));
            }

            return map;
        }

        internal static string? TryResolveTexturePath(Dictionary<string, string> textureMap, string? textureName, bool prefixDotSlash)
        {
            if (string.IsNullOrWhiteSpace(textureName))
            {
                return null;
            }

            if (textureMap.TryGetValue(textureName, out string? relPath))
            {
                return prefixDotSlash ? "./" + relPath : relPath;
            }

            string fileNameOnly = Path.GetFileName(textureName);
            if (!string.IsNullOrEmpty(fileNameOnly) && textureMap.TryGetValue(fileNameOnly, out relPath))
            {
                return prefixDotSlash ? "./" + relPath : relPath;
            }

            return null;
        }

        private static void WriteMaterialsScope(
            TextWriter writer,
            List<ImportedMaterial> materials,
            Func<string, string?>? textureResolver,
            Dictionary<string, string> materialPrimByName,
            Dictionary<string, string> materialPrimByNameIgnoreCase,
            UsdWriteStatistics stats,
            CancellationToken cancellationToken)
        {
            writer.Write($"    def Scope \"{MaterialsScopeName}\"\n    {{\n");
            var usedMatNames = new HashSet<string>(StringComparer.Ordinal);
            var referencedTextures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < materials.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var mat = materials[i];
                if (mat == null)
                {
                    continue;
                }

                string matPrimName = AllocateUniqueIdentifier(mat.Name, $"Material_{i}", usedMatNames);
                string fullMatPath = $"/{RootPrimName}/{MaterialsScopeName}/{matPrimName}";
                if (!string.IsNullOrEmpty(mat.Name))
                {
                    materialPrimByName.TryAdd(mat.Name, fullMatPath);
                    materialPrimByNameIgnoreCase.TryAdd(mat.Name, fullMatPath);
                }

                string? diffuseTexPath = ResolveMaterialTexturePath(mat, textureResolver, dest: 0, "_BaseColorMap", "_BaseMap", "_MainTex");
                string? normalTexPath = ResolveMaterialTexturePath(mat, textureResolver, dest: 1, "_NormalMap", "_BumpMap");
                string? emissiveTexPath = ResolveMaterialTexturePath(mat, textureResolver, dest: 4, "_EmissionMap", "_EmissiveColorMap");

                if (diffuseTexPath != null) referencedTextures.Add(diffuseTexPath);
                if (normalTexPath != null) referencedTextures.Add(normalTexPath);
                if (emissiveTexPath != null) referencedTextures.Add(emissiveTexPath);

                bool hasAnyTexture = diffuseTexPath != null || normalTexPath != null || emissiveTexPath != null;

                float r = Clamp01(SanitizeFloat(mat.Diffuse.R, 0.8f));
                float g = Clamp01(SanitizeFloat(mat.Diffuse.G, 0.8f));
                float b = Clamp01(SanitizeFloat(mat.Diffuse.B, 0.8f));
                float alpha = Clamp01(SanitizeFloat(mat.Diffuse.A, 1f) * (1f - Clamp01(SanitizeFloat(mat.Transparency, 0f))));
                float metallic = Clamp01(SanitizeFloat(mat.Metallic ?? 0f, 0f));
                float roughness = mat.Roughness.HasValue
                    ? Clamp01(SanitizeFloat(mat.Roughness.Value, 0.5f))
                    : mat.Smoothness.HasValue
                        ? Clamp01(1f - SanitizeFloat(mat.Smoothness.Value, 0.5f))
                        : 0.5f;
                float ior = mat.Ior.HasValue && float.IsFinite(mat.Ior.Value) && mat.Ior.Value >= 1f
                    ? mat.Ior.Value
                    : 1.5f;
                float er = Clamp01(SanitizeFloat(mat.Emissive.R, 0f));
                float eg = Clamp01(SanitizeFloat(mat.Emissive.G, 0f));
                float eb = Clamp01(SanitizeFloat(mat.Emissive.B, 0f));

                writer.Write($"        def Material \"{matPrimName}\"\n        {{\n");
                writer.Write($"            token outputs:surface.connect = <{fullMatPath}/PreviewSurface.outputs:surface>\n\n");

                writer.Write("            def Shader \"PreviewSurface\"\n            {\n");
                writer.Write("                uniform token info:id = \"UsdPreviewSurface\"\n");
                if (diffuseTexPath != null)
                {
                    writer.Write($"                color3f inputs:diffuseColor.connect = <{fullMatPath}/DiffuseTexture.outputs:rgb>\n");
                }
                else
                {
                    writer.Write($"                color3f inputs:diffuseColor = ({FormatFloat(r)}, {FormatFloat(g)}, {FormatFloat(b)})\n");
                }

                if (emissiveTexPath != null)
                {
                    writer.Write($"                color3f inputs:emissiveColor.connect = <{fullMatPath}/EmissiveTexture.outputs:rgb>\n");
                }
                else if (er > 0f || eg > 0f || eb > 0f)
                {
                    writer.Write($"                color3f inputs:emissiveColor = ({FormatFloat(er)}, {FormatFloat(eg)}, {FormatFloat(eb)})\n");
                }

                if (normalTexPath != null)
                {
                    writer.Write($"                normal3f inputs:normal.connect = <{fullMatPath}/NormalTexture.outputs:rgb>\n");
                }

                writer.Write($"                float inputs:metallic = {FormatFloat(metallic)}\n");
                writer.Write($"                float inputs:roughness = {FormatFloat(roughness)}\n");
                writer.Write($"                float inputs:opacity = {FormatFloat(alpha)}\n");
                if (mat.AlphaCutoff.HasValue && float.IsFinite(mat.AlphaCutoff.Value) && mat.AlphaCutoff.Value > 0f)
                {
                    writer.Write($"                float inputs:opacityThreshold = {FormatFloat(Clamp01(mat.AlphaCutoff.Value))}\n");
                }
                writer.Write($"                float inputs:ior = {FormatFloat(ior)}\n");
                writer.Write("                token outputs:surface\n");
                writer.Write("            }\n");

                if (hasAnyTexture)
                {
                    writer.Write("\n            def Shader \"PrimvarReader_st\"\n            {\n");
                    writer.Write("                uniform token info:id = \"UsdPrimvarReader_float2\"\n");
                    writer.Write("                token inputs:varname = \"st\"\n");
                    writer.Write("                float2 outputs:result\n");
                    writer.Write("            }\n");
                }

                if (diffuseTexPath != null)
                {
                    WriteUvTextureShader(writer, "DiffuseTexture", diffuseTexPath, fullMatPath, colorSpace: "sRGB", fallback: (r, g, b, alpha));
                }
                if (normalTexPath != null)
                {
                    WriteUvTextureShader(writer, "NormalTexture", normalTexPath, fullMatPath, colorSpace: "raw", fallback: (0.5f, 0.5f, 1f, 1f));
                }
                if (emissiveTexPath != null)
                {
                    WriteUvTextureShader(writer, "EmissiveTexture", emissiveTexPath, fullMatPath, colorSpace: "sRGB", fallback: (er, eg, eb, 1f));
                }

                writer.Write("        }\n");
                stats.MaterialCount++;
            }

            stats.TextureCount = referencedTextures.Count;
            writer.Write("    }\n\n");
        }

        private static void WriteUvTextureShader(
            TextWriter writer,
            string shaderName,
            string assetPath,
            string fullMatPath,
            string colorSpace,
            (float R, float G, float B, float A) fallback)
        {
            writer.Write($"\n            def Shader \"{shaderName}\"\n            {{\n");
            writer.Write("                uniform token info:id = \"UsdUVTexture\"\n");
            writer.Write($"                asset inputs:file = @{EscapeAssetPath(assetPath)}@\n");
            writer.Write($"                float4 inputs:fallback = ({FormatFloat(fallback.R)}, {FormatFloat(fallback.G)}, {FormatFloat(fallback.B)}, {FormatFloat(fallback.A)})\n");
            writer.Write($"                token inputs:sourceColorSpace = \"{colorSpace}\"\n");
            writer.Write($"                float2 inputs:st.connect = <{fullMatPath}/PrimvarReader_st.outputs:result>\n");
            writer.Write("                token inputs:wrapS = \"repeat\"\n");
            writer.Write("                token inputs:wrapT = \"repeat\"\n");
            writer.Write("                float3 outputs:rgb\n");
            writer.Write("                float outputs:a\n");
            writer.Write("            }\n");
        }

        private static void WriteFrameRecursive(
            TextWriter writer,
            ImportedFrame frame,
            int indentLevel,
            HashSet<string> siblingNames,
            Dictionary<ImportedFrame, List<ImportedMesh>> meshesByFrame,
            Dictionary<string, List<ImportedMesh>> meshesByPath,
            HashSet<ImportedMesh> emittedMeshes,
            Dictionary<string, string> materialPrimByName,
            Dictionary<string, string> materialPrimByNameIgnoreCase,
            UsdExportOptions options,
            float scale,
            bool zUp,
            UsdWriteStatistics stats,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string indent = GetIndent(indentLevel);
            string innerIndent = GetIndent(indentLevel + 1);
            string primName = AllocateUniqueIdentifier(frame.Name, "Node", siblingNames);

            writer.Write($"{indent}def Xform \"{primName}\"\n{indent}{{\n");
            stats.XformCount++;

            WriteFrameTransform(writer, frame, innerIndent, scale, zUp);

            if (frame.IsInitiallyHidden)
            {
                writer.Write($"{innerIndent}token visibility = \"invisible\"\n");
            }

            var childNames = new HashSet<string>(StringComparer.Ordinal);

            if (meshesByFrame.TryGetValue(frame, out var attachedMeshes))
            {
                for (int i = 0; i < attachedMeshes.Count; i++)
                {
                    var mesh = attachedMeshes[i];
                    if (emittedMeshes.Add(mesh))
                    {
                        WriteMeshPrim(
                            writer,
                            mesh,
                            indentLevel + 1,
                            childNames,
                            materialPrimByName,
                            materialPrimByNameIgnoreCase,
                            options,
                            scale,
                            zUp,
                            stats,
                            cancellationToken);
                    }
                }
            }

            string normPath = NormalizePath(frame.Path);
            if (!string.IsNullOrEmpty(normPath) && meshesByPath.TryGetValue(normPath, out var pathMeshes))
            {
                for (int i = 0; i < pathMeshes.Count; i++)
                {
                    var mesh = pathMeshes[i];
                    if (emittedMeshes.Add(mesh))
                    {
                        WriteMeshPrim(
                            writer,
                            mesh,
                            indentLevel + 1,
                            childNames,
                            materialPrimByName,
                            materialPrimByNameIgnoreCase,
                            options,
                            scale,
                            zUp,
                            stats,
                            cancellationToken);
                    }
                }
            }

            for (int i = 0; i < frame.Count; i++)
            {
                WriteFrameRecursive(
                    writer,
                    frame[i],
                    indentLevel + 1,
                    childNames,
                    meshesByFrame,
                    meshesByPath,
                    emittedMeshes,
                    materialPrimByName,
                    materialPrimByNameIgnoreCase,
                    options,
                    scale,
                    zUp,
                    stats,
                    cancellationToken);
            }

            writer.Write($"{indent}}}\n");
        }

        private static void WriteFrameTransform(TextWriter writer, ImportedFrame frame, string indent, float scale, bool zUp)
        {
            var pos = TransformPoint(frame.LocalPosition, scale, zUp);
            var rot = frame.LocalRotation;
            var scl = zUp
                ? new Vector3(SanitizeFloat(frame.LocalScale.X, 1f), SanitizeFloat(frame.LocalScale.Z, 1f), SanitizeFloat(frame.LocalScale.Y, 1f))
                : new Vector3(SanitizeFloat(frame.LocalScale.X, 1f), SanitizeFloat(frame.LocalScale.Y, 1f), SanitizeFloat(frame.LocalScale.Z, 1f));

            bool hasTranslate = MathF.Abs(pos.X) > 1e-6f || MathF.Abs(pos.Y) > 1e-6f || MathF.Abs(pos.Z) > 1e-6f;
            float rx = SanitizeFloat(rot.X, 0f);
            float ry = SanitizeFloat(rot.Y, 0f);
            float rz = SanitizeFloat(rot.Z, 0f);
            bool hasRotate = MathF.Abs(rx) > 1e-5f || MathF.Abs(ry) > 1e-5f || MathF.Abs(rz) > 1e-5f;
            bool hasScale = MathF.Abs(scl.X - 1f) > 1e-6f || MathF.Abs(scl.Y - 1f) > 1e-6f || MathF.Abs(scl.Z - 1f) > 1e-6f;

            if (!hasTranslate && !hasRotate && !hasScale)
            {
                return;
            }

            var ops = new List<string>(3);
            if (hasTranslate)
            {
                writer.Write($"{indent}double3 xformOp:translate = ({FormatFloat(pos.X)}, {FormatFloat(pos.Y)}, {FormatFloat(pos.Z)})\n");
                ops.Add("\"xformOp:translate\"");
            }
            if (hasRotate)
            {
                writer.Write($"{indent}float3 xformOp:rotateXYZ = ({FormatFloat(rx)}, {FormatFloat(ry)}, {FormatFloat(rz)})\n");
                ops.Add("\"xformOp:rotateXYZ\"");
            }
            if (hasScale)
            {
                writer.Write($"{indent}float3 xformOp:scale = ({FormatFloat(scl.X)}, {FormatFloat(scl.Y)}, {FormatFloat(scl.Z)})\n");
                ops.Add("\"xformOp:scale\"");
            }

            writer.Write($"{indent}uniform token[] xformOpOrder = [{string.Join(", ", ops)}]\n");
        }

        private static void WriteMeshPrim(
            TextWriter writer,
            ImportedMesh mesh,
            int indentLevel,
            HashSet<string> siblingNames,
            Dictionary<string, string> materialPrimByName,
            Dictionary<string, string> materialPrimByNameIgnoreCase,
            UsdExportOptions options,
            float scale,
            bool zUp,
            UsdWriteStatistics stats,
            CancellationToken cancellationToken)
        {
            string indent = GetIndent(indentLevel);
            string inner = GetIndent(indentLevel + 1);
            string rawName = !string.IsNullOrWhiteSpace(mesh.SourceMeshName)
                ? mesh.SourceMeshName!
                : (!string.IsNullOrWhiteSpace(mesh.Path) ? Path.GetFileName(mesh.Path.Replace('\\', '/')) : "Mesh");
            string primName = AllocateUniqueIdentifier(rawName, "Mesh", siblingNames);

            var flat = mesh.HasFlatData ? mesh.TryReadFlatData() : null;
            int vertexCount = flat?.VertexCount ?? mesh.VertexList.Count;
            if (vertexCount <= 0)
            {
                return;
            }

            // Collect submesh triangle ranges without cloning vertices.
            var submeshRanges = CollectSubmeshRanges(mesh, flat, vertexCount, out int totalTriangles);
            if (totalTriangles <= 0)
            {
                return;
            }

            string? singleMaterialPath = null;
            if (options.IncludeMaterials && submeshRanges.Count == 1)
            {
                singleMaterialPath = ResolveMaterialPrimPath(submeshRanges[0].MaterialName, materialPrimByName, materialPrimByNameIgnoreCase);
            }

            if (singleMaterialPath != null)
            {
                writer.Write($"{indent}def Mesh \"{primName}\" (\n");
                writer.Write($"{inner}prepend apiSchemas = [\"MaterialBindingAPI\"]\n");
                writer.Write($"{indent})\n{indent}{{\n");
                writer.Write($"{inner}rel material:binding = <{singleMaterialPath}>\n");
            }
            else
            {
                writer.Write($"{indent}def Mesh \"{primName}\"\n{indent}{{\n");
            }

            writer.Write($"{inner}uniform token orientation = \"rightHanded\"\n");
            writer.Write($"{inner}uniform token subdivisionScheme = \"none\"\n");

            // Compute extent in a single streaming pass over positions.
            ComputeExtent(mesh, flat, vertexCount, scale, zUp, out var minP, out var maxP);
            writer.Write($"{inner}float3[] extent = [({FormatFloat(minP.X)}, {FormatFloat(minP.Y)}, {FormatFloat(minP.Z)}), ({FormatFloat(maxP.X)}, {FormatFloat(maxP.Y)}, {FormatFloat(maxP.Z)})]\n");

            // 1. faceVertexCounts = [3, 3, ...]
            writer.Write($"{inner}int[] faceVertexCounts = [");
            for (int t = 0; t < totalTriangles; t++)
            {
                if (t > 0)
                {
                    writer.Write(", ");
                    if ((t & 31) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        writer.Write('\n');
                        writer.Write(inner);
                        writer.Write("    ");
                    }
                }
                writer.Write('3');
            }
            writer.Write("]\n");

            // 2. faceVertexIndices
            writer.Write($"{inner}int[] faceVertexIndices = [");
            WriteFaceVertexIndices(writer, mesh, flat, vertexCount, inner, cancellationToken);
            writer.Write("]\n");

            // 3. points
            writer.Write($"{inner}point3f[] points = [");
            WritePoints(writer, mesh, flat, vertexCount, scale, zUp, inner, cancellationToken);
            writer.Write("]\n");

            // 4. normals
            if (options.IncludeNormals && mesh.hasNormal)
            {
                writer.Write($"{inner}normal3f[] normals = [");
                WriteNormals(writer, mesh, flat, vertexCount, zUp, inner, cancellationToken);
                writer.Write("] (\n");
                writer.Write($"{inner}    interpolation = \"vertex\"\n");
                writer.Write($"{inner})\n");
            }

            // 5. UVs (primvars:st, primvars:st1, ...)
            if (options.IncludeUvs && mesh.hasUV != null && options.MaxUvChannels > 0)
            {
                int emittedUvChannels = 0;
                int maxChannels = Math.Clamp(options.MaxUvChannels, 0, 8);
                for (int u = 0; u < mesh.hasUV.Length && emittedUvChannels < maxChannels; u++)
                {
                    if (!mesh.hasUV[u])
                    {
                        continue;
                    }

                    string uvName = emittedUvChannels == 0 ? "primvars:st" : $"primvars:st{emittedUvChannels}";
                    writer.Write($"{inner}texCoord2f[] {uvName} = [");
                    WriteUvChannel(writer, mesh, flat, vertexCount, u, inner, cancellationToken);
                    writer.Write("] (\n");
                    writer.Write($"{inner}    interpolation = \"vertex\"\n");
                    writer.Write($"{inner})\n");
                    emittedUvChannels++;
                }
            }

            // 6. Vertex colors
            if (options.IncludeVertexColors && mesh.hasColor)
            {
                writer.Write($"{inner}color3f[] primvars:displayColor = [");
                WriteVertexColors(writer, mesh, flat, vertexCount, inner, cancellationToken);
                writer.Write("] (\n");
                writer.Write($"{inner}    interpolation = \"vertex\"\n");
                writer.Write($"{inner})\n");

                writer.Write($"{inner}float[] primvars:displayOpacity = [");
                WriteVertexOpacity(writer, mesh, flat, vertexCount, inner, cancellationToken);
                writer.Write("] (\n");
                writer.Write($"{inner}    interpolation = \"vertex\"\n");
                writer.Write($"{inner})\n");
            }

            // 7. Multi-submesh GeomSubset material bindings
            if (options.IncludeMaterials && submeshRanges.Count > 1)
            {
                string subInner = GetIndent(indentLevel + 2);
                for (int s = 0; s < submeshRanges.Count; s++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var range = submeshRanges[s];
                    string? matPath = ResolveMaterialPrimPath(range.MaterialName, materialPrimByName, materialPrimByNameIgnoreCase);
                    if (matPath != null)
                    {
                        writer.Write($"{inner}def GeomSubset \"submesh_{s}\" (\n");
                        writer.Write($"{subInner}prepend apiSchemas = [\"MaterialBindingAPI\"]\n");
                        writer.Write($"{inner})\n{inner}{{\n");
                        writer.Write($"{subInner}rel material:binding = <{matPath}>\n");
                    }
                    else
                    {
                        writer.Write($"{inner}def GeomSubset \"submesh_{s}\"\n{inner}{{\n");
                    }

                    writer.Write($"{subInner}uniform token elementType = \"face\"\n");
                    writer.Write($"{subInner}uniform token familyName = \"materialBind\"\n");
                    writer.Write($"{subInner}int[] indices = [");
                    for (int f = 0; f < range.TriangleCount; f++)
                    {
                        if (f > 0)
                        {
                            writer.Write(", ");
                            if ((f & 31) == 0)
                            {
                                writer.Write('\n');
                                writer.Write(subInner);
                                writer.Write("    ");
                            }
                        }
                        writer.Write((range.StartTriangle + f).ToString(CultureInfo.InvariantCulture));
                    }
                    writer.Write("]\n");
                    writer.Write($"{inner}}}\n");
                }
            }

            writer.Write($"{indent}}}\n");

            stats.MeshCount++;
            stats.SubmeshCount += submeshRanges.Count;
            stats.VertexCount += vertexCount;
            stats.TriangleCount += totalTriangles;
        }

        private readonly record struct SubmeshFaceRange(string MaterialName, int StartTriangle, int TriangleCount);

        private static List<SubmeshFaceRange> CollectSubmeshRanges(
            ImportedMesh mesh,
            ImportedFlatMeshData? flat,
            int vertexCount,
            out int totalTriangles)
        {
            var ranges = new List<SubmeshFaceRange>();
            totalTriangles = 0;

            if (flat != null)
            {
                var subs = flat.Submeshes ?? Array.Empty<ImportedFlatSubmesh>();
                var indices = flat.Indices ?? Array.Empty<int>();
                for (int s = 0; s < subs.Length; s++)
                {
                    var sub = subs[s];
                    int startTri = totalTriangles;
                    int end = Math.Min(sub.IndexOffset + sub.IndexCount, indices.Length);
                    int validCount = 0;
                    for (int idx = sub.IndexOffset; idx + 2 < end; idx += 3)
                    {
                        int i0 = indices[idx] + sub.BaseVertex;
                        int i1 = indices[idx + 1] + sub.BaseVertex;
                        int i2 = indices[idx + 2] + sub.BaseVertex;
                        if ((uint)i0 < (uint)vertexCount && (uint)i1 < (uint)vertexCount && (uint)i2 < (uint)vertexCount)
                        {
                            validCount++;
                        }
                    }

                    if (validCount > 0)
                    {
                        ranges.Add(new SubmeshFaceRange(sub.Material ?? string.Empty, startTri, validCount));
                        totalTriangles += validCount;
                    }
                }
                return ranges;
            }

            var submeshes = mesh.SubmeshList;
            for (int s = 0; s < submeshes.Count; s++)
            {
                var sub = submeshes[s];
                if (sub?.FaceList == null || sub.FaceList.Count == 0)
                {
                    continue;
                }

                int startTri = totalTriangles;
                int validCount = 0;
                for (int f = 0; f < sub.FaceList.Count; f++)
                {
                    var vi = sub.FaceList[f]?.VertexIndices;
                    if (vi == null || vi.Length < 3)
                    {
                        continue;
                    }
                    int i0 = vi[0] + sub.BaseVertex;
                    int i1 = vi[1] + sub.BaseVertex;
                    int i2 = vi[2] + sub.BaseVertex;
                    if ((uint)i0 < (uint)vertexCount && (uint)i1 < (uint)vertexCount && (uint)i2 < (uint)vertexCount)
                    {
                        validCount++;
                    }
                }

                if (validCount > 0)
                {
                    ranges.Add(new SubmeshFaceRange(sub.Material ?? string.Empty, startTri, validCount));
                    totalTriangles += validCount;
                }
            }

            return ranges;
        }

        private static void WriteFaceVertexIndices(
            TextWriter writer,
            ImportedMesh mesh,
            ImportedFlatMeshData? flat,
            int vertexCount,
            string innerIndent,
            CancellationToken cancellationToken)
        {
            int emitted = 0;
            if (flat != null)
            {
                var subs = flat.Submeshes ?? Array.Empty<ImportedFlatSubmesh>();
                var indices = flat.Indices ?? Array.Empty<int>();
                for (int s = 0; s < subs.Length; s++)
                {
                    var sub = subs[s];
                    int end = Math.Min(sub.IndexOffset + sub.IndexCount, indices.Length);
                    for (int idx = sub.IndexOffset; idx + 2 < end; idx += 3)
                    {
                        int i0 = indices[idx] + sub.BaseVertex;
                        int i1 = indices[idx + 1] + sub.BaseVertex;
                        int i2 = indices[idx + 2] + sub.BaseVertex;
                        if ((uint)i0 >= (uint)vertexCount || (uint)i1 >= (uint)vertexCount || (uint)i2 >= (uint)vertexCount)
                        {
                            continue;
                        }
                        EmitTriangleIndices(writer, i0, i1, i2, ref emitted, innerIndent, cancellationToken);
                    }
                }
                return;
            }

            var submeshes = mesh.SubmeshList;
            for (int s = 0; s < submeshes.Count; s++)
            {
                var sub = submeshes[s];
                if (sub?.FaceList == null)
                {
                    continue;
                }
                for (int f = 0; f < sub.FaceList.Count; f++)
                {
                    var vi = sub.FaceList[f]?.VertexIndices;
                    if (vi == null || vi.Length < 3)
                    {
                        continue;
                    }
                    int i0 = vi[0] + sub.BaseVertex;
                    int i1 = vi[1] + sub.BaseVertex;
                    int i2 = vi[2] + sub.BaseVertex;
                    if ((uint)i0 >= (uint)vertexCount || (uint)i1 >= (uint)vertexCount || (uint)i2 >= (uint)vertexCount)
                    {
                        continue;
                    }
                    EmitTriangleIndices(writer, i0, i1, i2, ref emitted, innerIndent, cancellationToken);
                }
            }
        }

        private static void EmitTriangleIndices(
            TextWriter writer,
            int i0,
            int i1,
            int i2,
            ref int emittedTriangles,
            string innerIndent,
            CancellationToken cancellationToken)
        {
            if (emittedTriangles > 0)
            {
                writer.Write(", ");
                if ((emittedTriangles & 15) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.Write('\n');
                    writer.Write(innerIndent);
                    writer.Write("    ");
                }
            }

            writer.Write(i0.ToString(CultureInfo.InvariantCulture));
            writer.Write(", ");
            writer.Write(i1.ToString(CultureInfo.InvariantCulture));
            writer.Write(", ");
            writer.Write(i2.ToString(CultureInfo.InvariantCulture));
            emittedTriangles++;
        }

        private static void ComputeExtent(
            ImportedMesh mesh,
            ImportedFlatMeshData? flat,
            int vertexCount,
            float scale,
            bool zUp,
            out Vector3 minP,
            out Vector3 maxP)
        {
            float minX = float.PositiveInfinity, minY = float.PositiveInfinity, minZ = float.PositiveInfinity;
            float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity, maxZ = float.NegativeInfinity;

            if (flat != null)
            {
                var pos = flat.Positions;
                for (int i = 0; i < vertexCount; i++)
                {
                    int i3 = i * 3;
                    var p = TransformPoint(new Vector3(pos[i3], pos[i3 + 1], pos[i3 + 2]), scale, zUp);
                    if (p.X < minX) minX = p.X; if (p.X > maxX) maxX = p.X;
                    if (p.Y < minY) minY = p.Y; if (p.Y > maxY) maxY = p.Y;
                    if (p.Z < minZ) minZ = p.Z; if (p.Z > maxZ) maxZ = p.Z;
                }
            }
            else
            {
                var verts = mesh.VertexList;
                for (int i = 0; i < vertexCount; i++)
                {
                    var p = TransformPoint(verts[i].Vertex, scale, zUp);
                    if (p.X < minX) minX = p.X; if (p.X > maxX) maxX = p.X;
                    if (p.Y < minY) minY = p.Y; if (p.Y > maxY) maxY = p.Y;
                    if (p.Z < minZ) minZ = p.Z; if (p.Z > maxZ) maxZ = p.Z;
                }
            }

            if (!float.IsFinite(minX))
            {
                minP = Vector3.Zero;
                maxP = Vector3.Zero;
            }
            else
            {
                minP = new Vector3(minX, minY, minZ);
                maxP = new Vector3(maxX, maxY, maxZ);
            }
        }

        private static void WritePoints(
            TextWriter writer,
            ImportedMesh mesh,
            ImportedFlatMeshData? flat,
            int vertexCount,
            float scale,
            bool zUp,
            string innerIndent,
            CancellationToken cancellationToken)
        {
            var pos = flat?.Positions;
            var verts = flat == null ? mesh.VertexList : null;

            for (int i = 0; i < vertexCount; i++)
            {
                if (i > 0)
                {
                    writer.Write(", ");
                    if ((i & 7) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        writer.Write('\n');
                        writer.Write(innerIndent);
                        writer.Write("    ");
                    }
                }

                Vector3 raw = pos != null
                    ? new Vector3(pos[i * 3], pos[i * 3 + 1], pos[i * 3 + 2])
                    : verts![i].Vertex;
                var p = TransformPoint(raw, scale, zUp);
                WriteTuple3(writer, p.X, p.Y, p.Z);
            }
        }

        private static void WriteNormals(
            TextWriter writer,
            ImportedMesh mesh,
            ImportedFlatMeshData? flat,
            int vertexCount,
            bool zUp,
            string innerIndent,
            CancellationToken cancellationToken)
        {
            var norms = flat?.Normals;
            var verts = flat == null ? mesh.VertexList : null;

            for (int i = 0; i < vertexCount; i++)
            {
                if (i > 0)
                {
                    writer.Write(", ");
                    if ((i & 7) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        writer.Write('\n');
                        writer.Write(innerIndent);
                        writer.Write("    ");
                    }
                }

                Vector3 raw = norms != null && i * 3 + 2 < norms.Length
                    ? new Vector3(norms[i * 3], norms[i * 3 + 1], norms[i * 3 + 2])
                    : (verts != null ? verts[i].Normal : new Vector3(0f, 1f, 0f));

                var n = TransformNormal(raw, zUp);
                WriteTuple3(writer, n.X, n.Y, n.Z);
            }
        }

        private static void WriteUvChannel(
            TextWriter writer,
            ImportedMesh mesh,
            ImportedFlatMeshData? flat,
            int vertexCount,
            int channel,
            string innerIndent,
            CancellationToken cancellationToken)
        {
            float[]? uvArr = flat?.Uvs != null && channel < flat.Uvs.Length ? flat.Uvs[channel] : null;
            var verts = flat == null ? mesh.VertexList : null;

            for (int i = 0; i < vertexCount; i++)
            {
                if (i > 0)
                {
                    writer.Write(", ");
                    if ((i & 15) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        writer.Write('\n');
                        writer.Write(innerIndent);
                        writer.Write("    ");
                    }
                }

                float u = 0f;
                float v = 0f;
                if (uvArr != null && i * 2 + 1 < uvArr.Length)
                {
                    u = SanitizeFloat(uvArr[i * 2], 0f);
                    v = SanitizeFloat(uvArr[i * 2 + 1], 0f);
                }
                else if (verts != null)
                {
                    var vUv = verts[i].UV;
                    if (vUv != null && channel < vUv.Length && vUv[channel] != null && vUv[channel].Length >= 2)
                    {
                        u = SanitizeFloat(vUv[channel][0], 0f);
                        v = SanitizeFloat(vUv[channel][1], 0f);
                    }
                }

                writer.Write('(');
                writer.Write(FormatFloat(u));
                writer.Write(", ");
                writer.Write(FormatFloat(v));
                writer.Write(')');
            }
        }

        private static void WriteVertexColors(
            TextWriter writer,
            ImportedMesh mesh,
            ImportedFlatMeshData? flat,
            int vertexCount,
            string innerIndent,
            CancellationToken cancellationToken)
        {
            var cols = flat?.Colors;
            var verts = flat == null ? mesh.VertexList : null;

            for (int i = 0; i < vertexCount; i++)
            {
                if (i > 0)
                {
                    writer.Write(", ");
                    if ((i & 7) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        writer.Write('\n');
                        writer.Write(innerIndent);
                        writer.Write("    ");
                    }
                }

                float r = 1f, g = 1f, b = 1f;
                if (cols != null && i * 4 + 3 < cols.Length)
                {
                    r = Clamp01(SanitizeFloat(cols[i * 4], 1f));
                    g = Clamp01(SanitizeFloat(cols[i * 4 + 1], 1f));
                    b = Clamp01(SanitizeFloat(cols[i * 4 + 2], 1f));
                }
                else if (verts != null)
                {
                    var c = verts[i].Color;
                    r = Clamp01(SanitizeFloat(c.R, 1f));
                    g = Clamp01(SanitizeFloat(c.G, 1f));
                    b = Clamp01(SanitizeFloat(c.B, 1f));
                }

                WriteTuple3(writer, r, g, b);
            }
        }

        private static void WriteVertexOpacity(
            TextWriter writer,
            ImportedMesh mesh,
            ImportedFlatMeshData? flat,
            int vertexCount,
            string innerIndent,
            CancellationToken cancellationToken)
        {
            var cols = flat?.Colors;
            var verts = flat == null ? mesh.VertexList : null;

            for (int i = 0; i < vertexCount; i++)
            {
                if (i > 0)
                {
                    writer.Write(", ");
                    if ((i & 31) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        writer.Write('\n');
                        writer.Write(innerIndent);
                        writer.Write("    ");
                    }
                }

                float a = 1f;
                if (cols != null && i * 4 + 3 < cols.Length)
                {
                    a = Clamp01(SanitizeFloat(cols[i * 4 + 3], 1f));
                }
                else if (verts != null)
                {
                    a = Clamp01(SanitizeFloat(verts[i].Color.A, 1f));
                }

                writer.Write(FormatFloat(a));
            }
        }

        private static string? ResolveMaterialTexturePath(
            ImportedMaterial mat,
            Func<string, string?>? textureResolver,
            int dest,
            params string[] metadataPropertyNames)
        {
            if (textureResolver == null)
            {
                return null;
            }

            if (mat.Textures != null)
            {
                for (int i = 0; i < mat.Textures.Count; i++)
                {
                    var t = mat.Textures[i];
                    if (t != null && t.Dest == dest && !string.IsNullOrWhiteSpace(t.Name))
                    {
                        string? resolved = textureResolver(t.Name);
                        if (!string.IsNullOrEmpty(resolved))
                        {
                            return resolved;
                        }
                    }
                }
            }

            var meta = mat.UnityShaderMetadata;
            if (meta?.TextureProperties != null)
            {
                for (int i = 0; i < metadataPropertyNames.Length; i++)
                {
                    if (meta.TextureProperties.TryGetValue(metadataPropertyNames[i], out var texName)
                        && !string.IsNullOrWhiteSpace(texName))
                    {
                        string? resolved = textureResolver(texName);
                        if (!string.IsNullOrEmpty(resolved))
                        {
                            return resolved;
                        }
                    }
                }
            }

            return null;
        }

        private static string? ResolveMaterialPrimPath(
            string? materialName,
            Dictionary<string, string> exact,
            Dictionary<string, string> ignoreCase)
        {
            if (string.IsNullOrWhiteSpace(materialName))
            {
                return null;
            }
            if (exact.TryGetValue(materialName, out var path))
            {
                return path;
            }
            if (ignoreCase.TryGetValue(materialName, out path))
            {
                return path;
            }
            return null;
        }

        private static Vector3 TransformPoint(Vector3 v, float scale, bool zUp)
        {
            float x = SanitizeFloat(v.X, 0f) * scale;
            float y = SanitizeFloat(v.Y, 0f) * scale;
            float z = SanitizeFloat(v.Z, 0f) * scale;
            return zUp ? new Vector3(x, -z, y) : new Vector3(x, y, z);
        }

        private static Vector3 TransformNormal(Vector3 v, bool zUp)
        {
            float x = SanitizeFloat(v.X, 0f);
            float y = SanitizeFloat(v.Y, 1f);
            float z = SanitizeFloat(v.Z, 0f);
            if (zUp)
            {
                float ny = -z;
                float nz = y;
                y = ny;
                z = nz;
            }

            float lenSq = x * x + y * y + z * z;
            if (!float.IsFinite(lenSq) || lenSq <= 1e-12f)
            {
                return zUp ? new Vector3(0f, 0f, 1f) : new Vector3(0f, 1f, 0f);
            }

            float invLen = 1f / MathF.Sqrt(lenSq);
            return new Vector3(x * invLen, y * invLen, z * invLen);
        }

        private static void WriteTuple3(TextWriter writer, float x, float y, float z)
        {
            writer.Write('(');
            writer.Write(FormatFloat(x));
            writer.Write(", ");
            writer.Write(FormatFloat(y));
            writer.Write(", ");
            writer.Write(FormatFloat(z));
            writer.Write(')');
        }

        private static string FormatFloat(float value)
        {
            float clean = float.IsFinite(value) ? value : 0f;
            if (MathF.Abs(clean) < 1e-7f)
            {
                clean = 0f;
            }
            return clean.ToString("0.######", CultureInfo.InvariantCulture);
        }

        private static float SanitizeFloat(float value, float fallback) =>
            float.IsFinite(value) ? value : fallback;

        private static float Clamp01(float value) =>
            Math.Clamp(float.IsFinite(value) ? value : 0f, 0f, 1f);

        private static string NormalizePath(string? path) =>
            string.IsNullOrWhiteSpace(path) ? string.Empty : path.Replace('\\', '/').Trim('/');

        internal static string AllocateUniqueIdentifier(string? rawName, string fallback, HashSet<string> usedNames)
        {
            string baseId = SanitizeUsdIdentifier(rawName, fallback);
            if (usedNames.Add(baseId))
            {
                return baseId;
            }

            for (int suffix = 2; suffix < int.MaxValue; suffix++)
            {
                string candidate = $"{baseId}_{suffix.ToString(CultureInfo.InvariantCulture)}";
                if (usedNames.Add(candidate))
                {
                    return candidate;
                }
            }

            throw new InvalidOperationException($"Unable to allocate unique USD identifier for '{baseId}'.");
        }

        internal static string SanitizeUsdIdentifier(string? rawName, string fallback)
        {
            if (string.IsNullOrWhiteSpace(rawName))
            {
                return fallback;
            }

            var sb = new StringBuilder(rawName.Length + 1);
            for (int i = 0; i < rawName.Length; i++)
            {
                char c = rawName[i];
                bool isValid = (c >= 'A' && c <= 'Z')
                    || (c >= 'a' && c <= 'z')
                    || (c >= '0' && c <= '9')
                    || c == '_';
                sb.Append(isValid ? c : '_');
            }

            if (sb.Length == 0)
            {
                return fallback;
            }

            if (sb[0] >= '0' && sb[0] <= '9')
            {
                sb.Insert(0, '_');
            }

            return sb.ToString();
        }

        private static string SanitizeFileStem(string? rawStem, string fallback)
        {
            if (string.IsNullOrWhiteSpace(rawStem))
            {
                return fallback;
            }

            var sb = new StringBuilder(rawStem.Length);
            for (int i = 0; i < rawStem.Length; i++)
            {
                char c = rawStem[i];
                bool ok = (c >= 'A' && c <= 'Z')
                    || (c >= 'a' && c <= 'z')
                    || (c >= '0' && c <= '9')
                    || c is '_' or '-' or '.';
                sb.Append(ok ? c : '_');
            }

            string res = sb.ToString().Trim('.', ' ');
            return string.IsNullOrWhiteSpace(res) ? fallback : res;
        }

        private static string DetectImageExtension(ImportedTexture tex)
        {
            Span<byte> header = stackalloc byte[12];
            int read = tex.ReadHeader(header);
            if (read >= 8 && header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47)
            {
                return ".png";
            }
            if (read >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
            {
                return ".jpg";
            }
            if (read >= 12 && header[0] == (byte)'R' && header[1] == (byte)'I' && header[8] == (byte)'W' && header[9] == (byte)'E')
            {
                return ".webp";
            }
            return ".png";
        }

        private static string EscapeAssetPath(string path) =>
            path.Replace('\\', '/').Replace("@", string.Empty, StringComparison.Ordinal);

        private static string GetIndent(int level) =>
            level switch
            {
                0 => string.Empty,
                1 => "    ",
                2 => "        ",
                3 => "            ",
                4 => "                ",
                _ => new string(' ', level * 4)
            };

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
    }
}
