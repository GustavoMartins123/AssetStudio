using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.AnimationExport;
using static AssetStudio.UnityYamlText;

namespace AssetStudio
{
    public static partial class AssetExportHelper
    {
        private static readonly StringComparer PathComparer =
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        private static readonly ConcurrentDictionary<string, Lazy<Dictionary<string, string>>> ShaderGuidCacheByProjectRoot =
            new(PathComparer);

        private static readonly ConcurrentDictionary<string, string?> UnityProjectRootByDirectoryCache =
            new(PathComparer);

        private static int shaderGuidDirectoryScanCount;

        public static int ShaderGuidDirectoryScanCount => Volatile.Read(ref shaderGuidDirectoryScanCount);

        public static void ClearShaderGuidCache(string? projectRoot = null)
        {
            if (string.IsNullOrWhiteSpace(projectRoot))
            {
                ShaderGuidCacheByProjectRoot.Clear();
                UnityProjectRootByDirectoryCache.Clear();
                Interlocked.Exchange(ref shaderGuidDirectoryScanCount, 0);
                return;
            }

            var resolvedRoot = FindUnityProjectRoot(projectRoot);
            if (string.IsNullOrEmpty(resolvedRoot))
            {
                try
                {
                    resolvedRoot = Path.GetFullPath(projectRoot);
                }
                catch
                {
                    resolvedRoot = projectRoot;
                }
            }

            ShaderGuidCacheByProjectRoot.TryRemove(resolvedRoot, out _);
            UnityProjectRootByDirectoryCache.Clear();
        }

        public static bool ExportMaterial(Material material, string fallbackName, string exportPath, ImageFormat textureFormat)
        {
            var exportName = string.IsNullOrEmpty(material.m_Name) ? fallbackName : material.m_Name;
            Directory.CreateDirectory(exportPath);
            var filePath = Path.Combine(exportPath, FixFileName(exportName) + ".mat");
            if (File.Exists(filePath)) return false;

            return ExportMaterialToFile(material, fallbackName, exportPath, filePath, textureFormat);
        }

        public static bool ExportMaterialToFile(
            Material material,
            string fallbackName,
            string exportPath,
            string targetFilePath,
            ImageFormat textureFormat)
        {
            return ExportMaterialToFile(material, fallbackName, exportPath, targetFilePath, textureFormat, textureGuidCache: null);
        }

        public static bool ExportMaterialToFile(
            Material material,
            string fallbackName,
            string exportPath,
            string targetFilePath,
            ImageFormat textureFormat,
            IDictionary<string, string>? textureGuidCache)
        {
            var exportName = string.IsNullOrEmpty(material.m_Name) ? fallbackName : material.m_Name;
            EnsureParentDirectory(targetFilePath);
            WriteStreamedTextFileAtomic(
                targetFilePath,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                writer => WriteUnityMaterial(writer, material, exportName, exportPath, textureFormat, textureGuidCache),
                bufferSize: 16 * 1024);
            return true;
        }

        private static string BuildUnityMaterial(Material material, string materialName, string exportPath, ImageFormat textureFormat)
        {
            using var writer = new StringWriter(CultureInfo.InvariantCulture);
            WriteUnityMaterial(writer, material, materialName, exportPath, textureFormat, textureGuidCache: null);
            return writer.ToString();
        }

        private static void WriteUnityMaterial(
            TextWriter writer,
            Material material,
            string materialName,
            string exportPath,
            ImageFormat textureFormat,
            IDictionary<string, string>? textureGuidCache)
        {
            Span<char> numBuf = stackalloc char[32];
            writer.WriteLine("%YAML 1.1");
            writer.WriteLine("%TAG !u! tag:unity3d.com,2011:");
            writer.WriteLine("--- !u!21 &2100000");
            writer.WriteLine("Material:");
            writer.WriteLine("  serializedVersion: 8");
            writer.WriteLine("  m_ObjectHideFlags: 0");
            writer.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
            writer.WriteLine("  m_PrefabInstance: {fileID: 0}");
            writer.WriteLine("  m_PrefabAsset: {fileID: 0}");
            writer.Write("  m_Name: ");
            writer.WriteLine(YamlString(materialName));
            writer.Write("  m_Shader: ");
            writer.WriteLine(GetShaderReference(material, exportPath));
            writer.WriteLine("  m_Parent: {fileID: 0}");
            writer.WriteLine("  m_ModifiedSerializedProperties: 0");
            writer.WriteLine("  m_ValidKeywords: []");
            writer.WriteLine("  m_InvalidKeywords: []");
            writer.WriteLine("  m_LightmapFlags: 4");
            writer.WriteLine("  m_EnableInstancingVariants: 0");
            writer.WriteLine("  m_DoubleSidedGI: 0");
            writer.WriteLine("  m_CustomRenderQueue: -1");
            writer.WriteLine("  stringTagMap: {}");
            writer.WriteLine("  disabledShaderPasses: []");
            writer.WriteLine("  m_LockedProperties: ");
            writer.WriteLine("  m_SavedProperties:");
            writer.WriteLine("    serializedVersion: 3");

            var texEnvs = material.m_SavedProperties?.m_TexEnvs;
            if (texEnvs == null || texEnvs.Length == 0)
            {
                writer.WriteLine("    m_TexEnvs: []");
            }
            else
            {
                writer.WriteLine("    m_TexEnvs:");
                foreach (var texEnv in texEnvs)
                {
                    WriteTextureEnv(writer, texEnv.Key, texEnv.Value, exportPath, textureFormat, textureGuidCache, numBuf);
                }
            }

            var ints = material.m_SavedProperties?.m_Ints;
            if (ints == null || ints.Length == 0)
            {
                writer.WriteLine("    m_Ints: []");
            }
            else
            {
                writer.WriteLine("    m_Ints:");
                foreach (var value in ints)
                {
                    writer.Write("    - ");
                    writer.Write(value.Key);
                    writer.Write(": ");
                    if (value.Value.TryFormat(numBuf, out int written, default, CultureInfo.InvariantCulture))
                    {
                        writer.Write(numBuf.Slice(0, written));
                    }
                    else
                    {
                        writer.Write(value.Value);
                    }
                    writer.WriteLine();
                }
            }

            var floats = material.m_SavedProperties?.m_Floats;
            if (floats == null || floats.Length == 0)
            {
                writer.WriteLine("    m_Floats: []");
            }
            else
            {
                writer.WriteLine("    m_Floats:");
                foreach (var value in floats)
                {
                    writer.Write("    - ");
                    writer.Write(value.Key);
                    writer.Write(": ");
                    WriteFloat(writer, value.Value, numBuf);
                    writer.WriteLine();
                }
            }

            var colors = material.m_SavedProperties?.m_Colors;
            if (colors == null || colors.Length == 0)
            {
                writer.WriteLine("    m_Colors: []");
            }
            else
            {
                writer.WriteLine("    m_Colors:");
                foreach (var value in colors)
                {
                    writer.Write("    - ");
                    writer.Write(value.Key);
                    writer.Write(": {r: ");
                    WriteFloat(writer, value.Value.R, numBuf);
                    writer.Write(", g: ");
                    WriteFloat(writer, value.Value.G, numBuf);
                    writer.Write(", b: ");
                    WriteFloat(writer, value.Value.B, numBuf);
                    writer.Write(", a: ");
                    WriteFloat(writer, value.Value.A, numBuf);
                    writer.WriteLine('}');
                }
            }

            writer.WriteLine("  m_BuildTextureStacks: []");
            writer.WriteLine("  m_AllowLocking: 1");
            WriteRenderPipelineAssetVersion(writer, material);
        }

        private static void WriteTextureEnv(
            TextWriter writer,
            string property,
            UnityTexEnv texEnv,
            string exportPath,
            ImageFormat textureFormat,
            IDictionary<string, string>? textureGuidCache,
            Span<char> numBuf)
        {
            writer.Write("    - ");
            writer.Write(property);
            writer.WriteLine(':');
            writer.Write("        m_Texture: ");
            if (texEnv != null
                && texEnv.m_Texture.TryGet<Texture2D>(out var texture)
                && TryGetExportedTextureGuid(exportPath, texture, textureFormat, textureGuidCache, out var guid))
            {
                writer.Write("{fileID: 2800000, guid: ");
                writer.Write(guid);
                writer.WriteLine(", type: 3}");
            }
            else
            {
                writer.WriteLine("{fileID: 0}");
            }

            var scale = texEnv?.m_Scale ?? new Vector2(1, 1);
            var offset = texEnv?.m_Offset ?? Vector2.Zero;
            writer.Write("        m_Scale: {x: ");
            WriteFloat(writer, scale.X, numBuf);
            writer.Write(", y: ");
            WriteFloat(writer, scale.Y, numBuf);
            writer.WriteLine('}');
            writer.Write("        m_Offset: {x: ");
            WriteFloat(writer, offset.X, numBuf);
            writer.Write(", y: ");
            WriteFloat(writer, offset.Y, numBuf);
            writer.WriteLine('}');
        }

        private static string GetShaderReference(Material material, string exportPath)
        {
            var shaderName = material.m_Shader.TryGet(out var shader)
                ? shader.m_ParsedForm?.m_Name ?? shader.m_Name
                : InferShaderName(material);

            if (shaderName == "Standard")
            {
                return "{fileID: 46, guid: 0000000000000000f0000000000000000, type: 0}";
            }

            if (TryGetShaderGuid(exportPath, shaderName, out var guid))
            {
                return $"{{fileID: 4800000, guid: {guid}, type: 3}}";
            }

            return "{fileID: 0}";
        }

        private static string? InferShaderName(Material material)
        {
            var props = material.m_SavedProperties;
            if (props == null)
            {
                return null;
            }

            bool hasBaseMap = false;
            bool hasUrpProp = false;
            bool hasStandardProp = false;

            static void Inspect(string? key, ref bool baseMap, ref bool urpProp, ref bool standardProp)
            {
                switch (key)
                {
                    case "_BaseMap":
                        baseMap = true;
                        break;
                    case "_WorkflowMode":
                    case "_MetallicGlossMap":
                    case "_SpecGlossMap":
                    case "_BumpMap":
                        urpProp = true;
                        break;
                    case "_MainTex":
                    case "_Color":
                        standardProp = true;
                        break;
                }
            }

            if (props.m_TexEnvs != null)
            {
                for (int i = 0; i < props.m_TexEnvs.Length; i++)
                    Inspect(props.m_TexEnvs[i].Key, ref hasBaseMap, ref hasUrpProp, ref hasStandardProp);
            }
            if (props.m_Floats != null)
            {
                for (int i = 0; i < props.m_Floats.Length; i++)
                    Inspect(props.m_Floats[i].Key, ref hasBaseMap, ref hasUrpProp, ref hasStandardProp);
            }
            if (props.m_Colors != null)
            {
                for (int i = 0; i < props.m_Colors.Length; i++)
                    Inspect(props.m_Colors[i].Key, ref hasBaseMap, ref hasUrpProp, ref hasStandardProp);
            }

            if (hasBaseMap && hasUrpProp)
            {
                return "Universal Render Pipeline/Lit";
            }

            if (hasStandardProp)
            {
                return "Standard";
            }

            return null;
        }

        private static void WriteRenderPipelineAssetVersion(TextWriter writer, Material material)
        {
            var shaderName = material.m_Shader.TryGet(out var shader)
                ? shader.m_ParsedForm?.m_Name ?? shader.m_Name
                : null;

            if (shaderName == null || !shaderName.StartsWith("Universal Render Pipeline/", StringComparison.Ordinal))
            {
                return;
            }

            writer.WriteLine("--- !u!114 &8810925001771847065");
            writer.WriteLine("MonoBehaviour:");
            writer.WriteLine("  m_ObjectHideFlags: 11");
            writer.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
            writer.WriteLine("  m_PrefabInstance: {fileID: 0}");
            writer.WriteLine("  m_PrefabAsset: {fileID: 0}");
            writer.WriteLine("  m_GameObject: {fileID: 0}");
            writer.WriteLine("  m_Enabled: 1");
            writer.WriteLine("  m_EditorHideFlags: 0");
            writer.WriteLine("  m_Script: {fileID: 11500000, guid: d0353a89b1f911e48b9e16bdc9f2e058, type: 3}");
            writer.WriteLine("  m_Name: ");
            writer.WriteLine("  m_EditorClassIdentifier: Unity.RenderPipelines.Universal.Editor::UnityEditor.Rendering.Universal.AssetVersion");
            writer.WriteLine("  version: 10");
        }

        private static bool TryGetExportedTextureGuid(
            string materialExportPath,
            Texture2D texture,
            ImageFormat textureFormat,
            IDictionary<string, string>? textureGuidCache,
            [NotNullWhen(true)] out string? guid)
        {
            guid = null;
            var textureFolder = GetTextureExportFolder(materialExportPath);
            var extension = "." + textureFormat.ToString().ToLowerInvariant();
            var texturePath = Path.Combine(textureFolder, FixFileName(texture.m_Name) + extension);
            var metaPath = texturePath + ".meta";
            if (textureGuidCache != null && textureGuidCache.TryGetValue(metaPath, out var cachedGuid) && !string.IsNullOrEmpty(cachedGuid))
            {
                guid = cachedGuid;
                return true;
            }

            if (File.Exists(metaPath) && TryReadGuid(metaPath, out guid))
            {
                if (textureGuidCache != null)
                {
                    textureGuidCache[metaPath] = guid;
                }
                return true;
            }
            guid = GenerateStableGuid(texture);
            return true;
        }

        public static bool TryGetShaderGuid(string path, string? shaderName, [NotNullWhen(true)] out string? guid)
        {
            guid = null;
            if (string.IsNullOrEmpty(shaderName) || string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            var projectRoot = FindUnityProjectRootCached(path);
            if (projectRoot == null)
            {
                return false;
            }

            int slash = shaderName.LastIndexOf('/');
            var shaderFileName = (slash >= 0 ? shaderName.Substring(slash + 1) : shaderName) + ".shader.meta";
            var lazyIndex = ShaderGuidCacheByProjectRoot.GetOrAdd(
                projectRoot,
                root => new Lazy<Dictionary<string, string>>(
                    () => BuildShaderGuidIndexForProjectRoot(root),
                    LazyThreadSafetyMode.ExecutionAndPublication));

            return lazyIndex.Value.TryGetValue(shaderFileName, out guid) && !string.IsNullOrEmpty(guid);
        }

        private static Dictionary<string, string> BuildShaderGuidIndexForProjectRoot(string projectRoot)
        {
            Interlocked.Increment(ref shaderGuidDirectoryScanCount);
            var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var roots = new[]
            {
                Path.Combine(projectRoot, "Assets"),
                Path.Combine(projectRoot, "Packages"),
                Path.Combine(projectRoot, "Library", "PackageCache")
            };

            foreach (var root in roots.Where(Directory.Exists))
            {
                var matches = ImportHelper.GetFilesSafe(root, "*.shader.meta", true);
                foreach (var match in matches)
                {
                    var fileName = Path.GetFileName(match);
                    if (string.IsNullOrEmpty(fileName) || index.ContainsKey(fileName))
                    {
                        continue;
                    }

                    if (TryReadGuid(match, out var parsedGuid))
                    {
                        index[fileName] = parsedGuid;
                    }
                }
            }

            return index;
        }

        private static string? FindUnityProjectRootCached(string path)
        {
            string normalized;
            try
            {
                normalized = Path.GetFullPath(path);
            }
            catch
            {
                normalized = path;
            }

            return UnityProjectRootByDirectoryCache.GetOrAdd(normalized, FindUnityProjectRoot);
        }

        private static bool TryReadGuid(string metaPath, [NotNullWhen(true)] out string? guid)
        {
            guid = null;
            try
            {
                using var fs = new FileStream(metaPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024, FileOptions.SequentialScan);
                using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024);
                string? line;
                while ((line = sr.ReadLine()) != null)
                {
                    if (line.StartsWith("guid: ", StringComparison.Ordinal))
                    {
                        guid = line.Substring("guid: ".Length).Trim();
                        return guid.Length == 32;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        private static string? FindUnityProjectRoot(string path)
        {
            DirectoryInfo? directory;
            try
            {
                directory = new DirectoryInfo(path);
            }
            catch
            {
                return null;
            }

            while (directory != null)
            {
                if (string.Equals(directory.Name, "Assets", StringComparison.OrdinalIgnoreCase))
                {
                    return directory.Parent?.FullName;
                }
                if (Directory.Exists(Path.Combine(directory.FullName, "Assets"))
                    && Directory.Exists(Path.Combine(directory.FullName, "ProjectSettings")))
                {
                    return directory.FullName;
                }
                directory = directory.Parent;
            }
            return null;
        }

        private static string GetTextureExportFolder(string materialExportPath)
        {
            var normalized = materialExportPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(Path.GetFileName(normalized), "Material", StringComparison.OrdinalIgnoreCase))
            {
                return Path.Combine(Directory.GetParent(normalized)?.FullName ?? materialExportPath, "Texture2D");
            }
            return materialExportPath;
        }

        public static void WriteTextureMetaIfMissing(string texturePath)
        {
            WriteTextureMetaIfMissing(texturePath, null, false);
        }

        public static void WriteTextureMetaIfMissing(string texturePath, Object? obj)
        {
            WriteTextureMetaIfMissing(texturePath, obj, false);
        }

        public static void WriteTextureMetaIfMissing(string texturePath, Object? obj, bool isNormalMap)
        {
            var metaPath = texturePath + ".meta";
            if (File.Exists(metaPath))
            {
                return;
            }

            SafePathValidator.ValidateWritableOutputFilePath(metaPath);
            string guid = GenerateStableGuid(obj);
            WriteStreamedTextFileAtomic(
                metaPath,
                Encoding.UTF8,
                writer => WriteTextureMeta(writer, guid, obj, isNormalMap),
                bufferSize: 4096);
        }

        public static string GenerateStableGuid(Object? obj)
        {
            if (obj == null)
                return GenerateUnityGuid();

            var fileName = obj.assetsFile?.fileName ?? "";
            var name = "";
            if (obj is NamedObject namedObj)
            {
                name = namedObj.m_Name;
            }
            var pathID = obj.m_PathID;

            var input = $"{fileName}_{name}_{pathID}";
            return Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(input)));
        }

        private static string GenerateUnityGuid()
        {
            Span<byte> bytes = stackalloc byte[16];
            RandomNumberGenerator.Fill(bytes);
            return Convert.ToHexStringLower(bytes);
        }

        private static bool IsLikelyNormalMapTexture(Texture2D tex)
        {
            if (tex.m_TextureFormat == TextureFormat.BC5)
            {
                return true;
            }

            var name = tex.m_Name;
            if (string.IsNullOrWhiteSpace(name))
            {
                return false;
            }

            var lower = name.ToLowerInvariant();
            return lower.EndsWith("_n", StringComparison.Ordinal)
                || lower.EndsWith("_nrm", StringComparison.Ordinal)
                || lower.EndsWith("_norm", StringComparison.Ordinal)
                || lower.EndsWith("_normal", StringComparison.Ordinal)
                || lower.EndsWith("_normalmap", StringComparison.Ordinal)
                || lower.EndsWith("_bump", StringComparison.Ordinal)
                || lower.EndsWith("_bumpmap", StringComparison.Ordinal)
                || lower.Contains("normalmap", StringComparison.Ordinal)
                || lower.Contains("_normal_", StringComparison.Ordinal);
        }

        private static string BuildTextureMeta(string guid, Object? obj = null, bool isNormalMap = false)
        {
            using var writer = new StringWriter(CultureInfo.InvariantCulture);
            WriteTextureMeta(writer, guid, obj, isNormalMap);
            return writer.ToString();
        }

        private static void WriteTextureMeta(TextWriter writer, string guid, Object? obj = null, bool isNormalMap = false)
        {
            int enableMipMap = 1;
            int sRGBTexture = 1;
            int linearTexture = 0;
            int filterMode = 1;
            int aniso = 1;
            float mipBias = 0f;
            int wrapU = 0;
            int wrapV = 0;
            int wrapW = 0;
            int textureType = 0;

            if (obj is Sprite)
            {
                textureType = 8; // Sprite (2D and UI)
            }
            else if (obj is Texture2D tex)
            {
                bool normalMap = isNormalMap || IsLikelyNormalMapTexture(tex);
                if (normalMap)
                {
                    textureType = 1; // Normal map
                    sRGBTexture = 0;
                    linearTexture = 1;
                }
                else
                {
                    // Unity Texture2D.m_ColorSpace: 0 = Linear, 1 = sRGB
                    bool isLinear = tex.m_ColorSpace == 0;
                    sRGBTexture = isLinear ? 0 : 1;
                    linearTexture = isLinear ? 1 : 0;
                }

                if (tex.m_MipCount == 1)
                {
                    enableMipMap = 0;
                }

                if (tex.m_TextureSettings != null)
                {
                    if (tex.m_TextureSettings.m_FilterMode >= 0 && tex.m_TextureSettings.m_FilterMode <= 2)
                        filterMode = tex.m_TextureSettings.m_FilterMode;
                    if (tex.m_TextureSettings.m_Aniso >= 0)
                        aniso = tex.m_TextureSettings.m_Aniso;
                    if (float.IsFinite(tex.m_TextureSettings.m_MipBias))
                        mipBias = tex.m_TextureSettings.m_MipBias;
                    wrapU = tex.m_TextureSettings.m_WrapMode;
                    wrapV = tex.m_TextureSettings.m_WrapMode;
                    wrapW = tex.m_TextureSettings.m_WrapMode;
                }
            }
            else if (isNormalMap)
            {
                textureType = 1;
                sRGBTexture = 0;
                linearTexture = 1;
            }

            Span<char> numBuf = stackalloc char[32];
            writer.WriteLine("fileFormatVersion: 2");
            writer.Write("guid: ");
            writer.WriteLine(guid);
            writer.WriteLine("TextureImporter:");
            writer.WriteLine("  internalIDToNameTable: []");
            writer.WriteLine("  externalObjects: {}");
            writer.WriteLine("  serializedVersion: 13");
            writer.WriteLine("  mipmaps:");
            writer.WriteLine("    mipMapMode: 0");
            writer.Write("    enableMipMap: ");
            WriteInt(writer, enableMipMap, numBuf);
            writer.WriteLine();
            writer.Write("    sRGBTexture: ");
            WriteInt(writer, sRGBTexture, numBuf);
            writer.WriteLine();
            writer.Write("    linearTexture: ");
            WriteInt(writer, linearTexture, numBuf);
            writer.WriteLine();
            writer.WriteLine("    fadeOut: 0");
            writer.WriteLine("    borderMipMap: 0");
            writer.WriteLine("    mipMapsPreserveCoverage: 0");
            writer.WriteLine("    alphaTestReferenceValue: 0.5");
            writer.WriteLine("    mipMapFadeDistanceStart: 1");
            writer.WriteLine("    mipMapFadeDistanceEnd: 3");
            writer.WriteLine("  textureSettings:");
            writer.WriteLine("    serializedVersion: 2");
            writer.Write("    filterMode: ");
            WriteInt(writer, filterMode, numBuf);
            writer.WriteLine();
            writer.Write("    aniso: ");
            WriteInt(writer, aniso, numBuf);
            writer.WriteLine();
            writer.Write("    mipBias: ");
            WriteFloat(writer, mipBias, numBuf);
            writer.WriteLine();
            writer.Write("    wrapU: ");
            WriteInt(writer, wrapU, numBuf);
            writer.WriteLine();
            writer.Write("    wrapV: ");
            WriteInt(writer, wrapV, numBuf);
            writer.WriteLine();
            writer.Write("    wrapW: ");
            WriteInt(writer, wrapW, numBuf);
            writer.WriteLine();
            writer.Write("  textureType: ");
            WriteInt(writer, textureType, numBuf);
            writer.WriteLine();
            writer.WriteLine("  textureShape: 1");
            writer.WriteLine("  platformSettings: []");
            writer.WriteLine("  spriteSheet:");
            writer.WriteLine("    serializedVersion: 2");
            writer.WriteLine("    sprites: []");
            writer.WriteLine("    outline: []");
            writer.WriteLine("    physicsShape: []");
            writer.WriteLine("    bones: []");
            writer.WriteLine("    spriteID: ");
            writer.WriteLine("    internalID: 0");
            writer.WriteLine("    vertices: []");
            writer.WriteLine("    indices: ");
            writer.WriteLine("    edges: []");
            writer.WriteLine("    weights: []");
            writer.WriteLine("  userData: ");
            writer.WriteLine("  assetBundleName: ");
            writer.WriteLine("  assetBundleVariant: ");
        }

        private static string F(float value)
        {
            return value.ToString("0.########", CultureInfo.InvariantCulture);
        }

        private static void WriteFloat(TextWriter writer, float value, Span<char> buffer)
        {
            if (value.TryFormat(buffer, out int written, "0.########", CultureInfo.InvariantCulture))
            {
                writer.Write(buffer.Slice(0, written));
            }
            else
            {
                writer.Write(F(value));
            }
        }

        private static void WriteInt(TextWriter writer, int value, Span<char> buffer)
        {
            if (value.TryFormat(buffer, out int written, default, CultureInfo.InvariantCulture))
            {
                writer.Write(buffer.Slice(0, written));
            }
            else
            {
                writer.Write(value.ToString(CultureInfo.InvariantCulture));
            }
        }


        public static string FixFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return "unnamed";
            }

            var invalidChars = Path.GetInvalidFileNameChars();
            var builder = new StringBuilder(name.Length);
            foreach (var character in name)
            {
                if (character < 32
                    || character == '<' || character == '>' || character == ':'
                    || character == '"' || character == '/' || character == '\\'
                    || character == '|' || character == '?' || character == '*'
                    || Array.IndexOf(invalidChars, character) >= 0)
                {
                    builder.Append('_');
                }
                else
                {
                    builder.Append(character);
                }
            }

            name = builder.ToString().Replace("..", "_").Trim().TrimEnd('.');
            if (string.IsNullOrWhiteSpace(name))
            {
                return "unnamed";
            }

            var dotIndex = name.IndexOf('.');
            var deviceName = (dotIndex >= 0 ? name.Substring(0, dotIndex) : name).ToUpperInvariant();
            switch (deviceName)
            {
                case "CON":
                case "PRN":
                case "AUX":
                case "NUL":
                case "COM1":
                case "COM2":
                case "COM3":
                case "COM4":
                case "COM5":
                case "COM6":
                case "COM7":
                case "COM8":
                case "COM9":
                case "LPT1":
                case "LPT2":
                case "LPT3":
                case "LPT4":
                case "LPT5":
                case "LPT6":
                case "LPT7":
                case "LPT8":
                case "LPT9":
                    name = "_" + name;
                    break;
            }

            if (name.Length > 180)
            {
                var ext = Path.GetExtension(name);
                if (!string.IsNullOrEmpty(ext) && ext.Length <= 16)
                {
                    var stem = name.Substring(0, Math.Max(1, 180 - ext.Length)).TrimEnd(' ', '.');
                    name = (string.IsNullOrWhiteSpace(stem) ? "unnamed" : stem) + ext;
                }
                else
                {
                    name = name.Substring(0, 180).TrimEnd(' ', '.');
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        return "unnamed";
                    }
                }
            }

            return name;
        }

        #region Animation

        public static Dictionary<uint, string> BuildBonePathHash(List<SerializedFile> assetsFileList)
        {
            var bonePathHash = new Dictionary<uint, string>();
            if (assetsFileList == null || assetsFileList.Count == 0)
            {
                return bonePathHash;
            }

            foreach (var assetsFile in SnapshotSerializedFiles(assetsFileList))
            {
                var objectsSnapshot = assetsFile.SnapshotObjects();
                for (int i = 0; i < objectsSnapshot.Length; i++)
                {
                    CollectBonePathHash(objectsSnapshot[i], bonePathHash);
                }
            }
            return bonePathHash;
        }

        public static void CollectBonePathHash(Object? obj, Dictionary<uint, string> bonePathHash)
        {
            if (obj == null || bonePathHash == null)
            {
                return;
            }

            if (obj is Transform transform)
            {
                var path = GetTransformPath(transform);
                if (!string.IsNullOrEmpty(path))
                {
                    AddPathToHash(bonePathHash, path);
                }
            }
            else if (obj is Avatar avatar && avatar.m_TOS != null)
            {
                foreach (var pair in avatar.m_TOS)
                {
                    if (!string.IsNullOrEmpty(pair.Value))
                    {
                        bonePathHash[pair.Key] = pair.Value;
                    }
                }
            }
        }

        private static string GetTransformPath(Transform transform)
        {
            return GetTransformPath(transform, new HashSet<Transform>());
        }

        private static string GetTransformPath(Transform transform, HashSet<Transform> visited)
        {
            if (transform == null || !visited.Add(transform))
            {
                return "";
            }
            if (transform.m_GameObject.TryGet(out var m_GameObject))
            {
                if (transform.m_Father.TryGet(out var father) && !visited.Contains(father))
                {
                    var fatherPath = GetTransformPath(father, visited);
                    return string.IsNullOrEmpty(fatherPath) ? m_GameObject.m_Name : fatherPath + "/" + m_GameObject.m_Name;
                }
                return m_GameObject.m_Name;
            }
            return "";
        }

        private static void AddPathToHash(Dictionary<uint, string> dict, string path)
        {
            dict[UnityBindingHash.Compute(path)] = path;
            int index;
            var subPath = path;
            while ((index = subPath.IndexOf("/", StringComparison.Ordinal)) >= 0)
            {
                subPath = subPath.Substring(index + 1);
                dict[UnityBindingHash.Compute(subPath)] = subPath;
            }
        }

        public static Dictionary<uint, string> BuildMorphChannelNames(List<SerializedFile> assetsFileList)
        {
            var morphChannelNames = new Dictionary<uint, string>();
            if (assetsFileList == null || assetsFileList.Count == 0)
            {
                return morphChannelNames;
            }

            foreach (var assetsFile in SnapshotSerializedFiles(assetsFileList))
            {
                var objectsSnapshot = assetsFile.SnapshotObjects();
                for (int i = 0; i < objectsSnapshot.Length; i++)
                {
                    CollectMorphChannelNames(objectsSnapshot[i], morphChannelNames);
                }
            }
            return morphChannelNames;
        }

        public static void CollectMorphChannelNames(Object? obj, Dictionary<uint, string> morphChannelNames)
        {
            if (obj is Mesh mesh && mesh.m_Shapes?.channels != null && morphChannelNames != null)
            {
                foreach (var channel in mesh.m_Shapes.channels)
                {
                    if (!string.IsNullOrEmpty(channel.name))
                    {
                        var blendShapeName = channel.name.StartsWith("blendShape.", StringComparison.OrdinalIgnoreCase)
                            ? channel.name
                            : "blendShape." + channel.name;
                        if (channel.nameHash != 0)
                        {
                            morphChannelNames[channel.nameHash] = blendShapeName;
                        }
                        morphChannelNames[UnityBindingHash.Compute(channel.name)] = blendShapeName;
                        morphChannelNames[UnityBindingHash.Compute(blendShapeName)] = blendShapeName;
                    }
                }
            }
        }

        private static SerializedFile[] SnapshotSerializedFiles(List<SerializedFile> assetsFileList)
        {
            if (assetsFileList.Count == 0)
            {
                return Array.Empty<SerializedFile>();
            }

            var manager = assetsFileList[0]?.assetsManager;
            if (manager != null)
            {
                lock (manager.loadLock)
                {
                    return assetsFileList.ToArray();
                }
            }

            return assetsFileList.ToArray();
        }

        public static bool ExportAnimationClip(AnimationClip clip, string fallbackName, string exportPath, Dictionary<uint, string> bonePathHash, Dictionary<uint, string> morphChannelNames)
        {
            var exportName = string.IsNullOrEmpty(clip.m_Name) ? fallbackName : clip.m_Name;
            Directory.CreateDirectory(exportPath);
            var filePath = Path.Combine(exportPath, FixFileName(exportName) + ".anim");
            if (File.Exists(filePath)) return false;

            return ExportAnimationClipToFile(clip, filePath, bonePathHash, morphChannelNames);
        }

        public static bool ExportAnimationClipToFile(
            AnimationClip clip,
            string targetFilePath,
            Dictionary<uint, string> bonePathHash,
            Dictionary<uint, string> morphChannelNames)
        {
            EnsureParentDirectory(targetFilePath);
            WriteStreamedTextFileAtomic(
                targetFilePath,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                writer => new NativeAnimationClipWriter(writer).Write(clip, bonePathHash, morphChannelNames));
            return true;
        }

        private static void WriteTextFileAtomic(string filePath, string content)
        {
            WriteStreamedTextFileAtomic(
                filePath,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                writer => writer.Write(content));
        }

        private static void WriteStreamedTextFileAtomic(string filePath, Encoding encoding, Action<StreamWriter> writeAction, int bufferSize = 64 * 1024)
        {
            var tempPath = filePath + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                using (var file = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize, FileOptions.SequentialScan))
                using (var writer = new StreamWriter(file, encoding, bufferSize))
                {
                    writeAction(writer);
                }

                File.Move(tempPath, filePath, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                }
                throw;
            }
        }

        #endregion

        #region Skeleton
        private static void WriteSkeleton(StringBuilder sb, string indent, Skeleton? skeleton)
        {
            if (skeleton == null)
            {
                sb.AppendLine($"{indent}m_Node: []");
                sb.AppendLine($"{indent}m_ID: []");
                sb.AppendLine($"{indent}m_AxesArray: []");
                return;
            }

            if (skeleton.m_Node == null || skeleton.m_Node.Length == 0)
            {
                sb.AppendLine($"{indent}m_Node: []");
            }
            else
            {
                sb.AppendLine($"{indent}m_Node:");
                foreach (var node in skeleton.m_Node)
                {
                    sb.AppendLine($"{indent}- m_ParentId: {node.m_ParentId}");
                    sb.AppendLine($"{indent}  m_AxesId: {node.m_AxesId}");
                }
            }

            if (skeleton.m_ID == null || skeleton.m_ID.Length == 0)
            {
                sb.AppendLine($"{indent}m_ID: []");
            }
            else
            {
                sb.AppendLine($"{indent}m_ID:");
                foreach (var id in skeleton.m_ID)
                {
                    sb.AppendLine($"{indent}- {id}");
                }
            }

            if (skeleton.m_AxesArray == null || skeleton.m_AxesArray.Length == 0)
            {
                sb.AppendLine($"{indent}m_AxesArray: []");
            }
            else
            {
                sb.AppendLine($"{indent}m_AxesArray:");
                foreach (var axes in skeleton.m_AxesArray)
                {
                    sb.AppendLine($"{indent}- m_PreQ: {{x: {F(axes.m_PreQ.X)}, y: {F(axes.m_PreQ.Y)}, z: {F(axes.m_PreQ.Z)}, w: {F(axes.m_PreQ.W)}}}");
                    sb.AppendLine($"{indent}  m_PostQ: {{x: {F(axes.m_PostQ.X)}, y: {F(axes.m_PostQ.Y)}, z: {F(axes.m_PostQ.Z)}, w: {F(axes.m_PostQ.W)}}}");
                    if (axes.m_Sgn is Vector3 sgn3)
                    {
                        sb.AppendLine($"{indent}  m_Sgn: {{x: {F(sgn3.X)}, y: {F(sgn3.Y)}, z: {F(sgn3.Z)}}}");
                    }
                    else if (axes.m_Sgn is Vector4 sgn4)
                    {
                        sb.AppendLine($"{indent}  m_Sgn: {{x: {F(sgn4.X)}, y: {F(sgn4.Y)}, z: {F(sgn4.Z)}, w: {F(sgn4.W)}}}");
                    }
                    else
                    {
                        sb.AppendLine($"{indent}  m_Sgn: {{x: 0, y: 0, z: 0}}");
                    }
                    sb.AppendLine($"{indent}  m_Limit:");
                    if (axes.m_Limit != null)
                    {
                        if (axes.m_Limit.m_Min is Vector3 min3 && axes.m_Limit.m_Max is Vector3 max3)
                        {
                            sb.AppendLine($"{indent}    m_Min: {{x: {F(min3.X)}, y: {F(min3.Y)}, z: {F(min3.Z)}}}");
                            sb.AppendLine($"{indent}    m_Max: {{x: {F(max3.X)}, y: {F(max3.Y)}, z: {F(max3.Z)}}}");
                        }
                        else if (axes.m_Limit.m_Min is Vector4 min4 && axes.m_Limit.m_Max is Vector4 max4)
                        {
                            sb.AppendLine($"{indent}    m_Min: {{x: {F(min4.X)}, y: {F(min4.Y)}, z: {F(min4.Z)}, w: {F(min4.W)}}}");
                            sb.AppendLine($"{indent}    m_Max: {{x: {F(max4.X)}, y: {F(max4.Y)}, z: {F(max4.Z)}, w: {F(max4.W)}}}");
                        }
                        else
                        {
                            sb.AppendLine($"{indent}    m_Min: {{x: 0, y: 0, z: 0}}");
                            sb.AppendLine($"{indent}    m_Max: {{x: 0, y: 0, z: 0}}");
                        }
                    }
                    else
                    {
                        sb.AppendLine($"{indent}    m_Min: {{x: 0, y: 0, z: 0}}");
                        sb.AppendLine($"{indent}    m_Max: {{x: 0, y: 0, z: 0}}");
                    }
                    sb.AppendLine($"{indent}  m_Length: {F(axes.m_Length)}");
                    sb.AppendLine($"{indent}  m_Type: {axes.m_Type}");
                }
            }
        }

        private static void WriteSkeletonPose(StringBuilder sb, string indent, SkeletonPose? pose)
        {
            if (pose == null || pose.m_X == null || pose.m_X.Length == 0)
            {
                sb.AppendLine($"{indent}m_X: []");
                return;
            }
            sb.AppendLine($"{indent}m_X:");
            foreach (var xf in pose.m_X)
            {
                sb.AppendLine($"{indent}- t: {{x: {F(xf.t.X)}, y: {F(xf.t.Y)}, z: {F(xf.t.Z)}}}");
                sb.AppendLine($"{indent}  q: {{x: {F(xf.q.X)}, y: {F(xf.q.Y)}, z: {F(xf.q.Z)}, w: {F(xf.q.W)}}}");
                sb.AppendLine($"{indent}  s: {{x: {F(xf.s.X)}, y: {F(xf.s.Y)}, z: {F(xf.s.Z)}}}");
            }
        }

        private static void WriteHuman(StringBuilder sb, string indent, Human? human)
        {
            if (human == null)
            {
                sb.AppendLine($"{indent}m_RootX:");
                sb.AppendLine($"{indent}  t: {{x: 0, y: 0, z: 0}}");
                sb.AppendLine($"{indent}  q: {{x: 0, y: 0, z: 0, w: 1}}");
                sb.AppendLine($"{indent}  s: {{x: 1, y: 1, z: 1}}");
                sb.AppendLine($"{indent}m_Skeleton:");
                WriteSkeleton(sb, indent + "  ", null);
                sb.AppendLine($"{indent}m_SkeletonPose:");
                WriteSkeletonPose(sb, indent + "  ", null);
                sb.AppendLine($"{indent}m_LeftHand:");
                sb.AppendLine($"{indent}  m_HandBoneIndex: []");
                sb.AppendLine($"{indent}m_RightHand:");
                sb.AppendLine($"{indent}  m_HandBoneIndex: []");
                sb.AppendLine($"{indent}m_Handles: []");
                sb.AppendLine($"{indent}m_ColliderArray: []");
                sb.AppendLine($"{indent}m_HumanBoneIndex: []");
                sb.AppendLine($"{indent}m_HumanBoneMass: []");
                sb.AppendLine($"{indent}m_ColliderIndex: []");
                sb.AppendLine($"{indent}m_Scale: 1");
                sb.AppendLine($"{indent}m_ArmTwist: 0.5");
                sb.AppendLine($"{indent}m_ForeArmTwist: 0.5");
                sb.AppendLine($"{indent}m_UpperLegTwist: 0.5");
                sb.AppendLine($"{indent}m_LegTwist: 0.5");
                sb.AppendLine($"{indent}m_ArmStretch: 0.05");
                sb.AppendLine($"{indent}m_LegStretch: 0.05");
                sb.AppendLine($"{indent}m_FeetSpacing: 0");
                sb.AppendLine($"{indent}m_HasLeftHand: 0");
                sb.AppendLine($"{indent}m_HasRightHand: 0");
                sb.AppendLine($"{indent}m_HasTDoF: 0");
                return;
            }

            sb.AppendLine($"{indent}m_RootX:");
            sb.AppendLine($"{indent}  t: {{x: {F(human.m_RootX.t.X)}, y: {F(human.m_RootX.t.Y)}, z: {F(human.m_RootX.t.Z)}}}");
            sb.AppendLine($"{indent}  q: {{x: {F(human.m_RootX.q.X)}, y: {F(human.m_RootX.q.Y)}, z: {F(human.m_RootX.q.Z)}, w: {F(human.m_RootX.q.W)}}}");
            sb.AppendLine($"{indent}  s: {{x: {F(human.m_RootX.s.X)}, y: {F(human.m_RootX.s.Y)}, z: {F(human.m_RootX.s.Z)}}}");

            sb.AppendLine($"{indent}m_Skeleton:");
            WriteSkeleton(sb, indent + "  ", human.m_Skeleton);

            sb.AppendLine($"{indent}m_SkeletonPose:");
            WriteSkeletonPose(sb, indent + "  ", human.m_SkeletonPose);

            sb.AppendLine($"{indent}m_LeftHand:");
            if (human.m_LeftHand?.m_HandBoneIndex == null || human.m_LeftHand.m_HandBoneIndex.Length == 0)
                sb.AppendLine($"{indent}  m_HandBoneIndex: []");
            else
            {
                sb.AppendLine($"{indent}  m_HandBoneIndex:");
                foreach (var val in human.m_LeftHand.m_HandBoneIndex)
                    sb.AppendLine($"{indent}  - {val}");
            }

            sb.AppendLine($"{indent}m_RightHand:");
            if (human.m_RightHand?.m_HandBoneIndex == null || human.m_RightHand.m_HandBoneIndex.Length == 0)
                sb.AppendLine($"{indent}  m_HandBoneIndex: []");
            else
            {
                sb.AppendLine($"{indent}  m_HandBoneIndex:");
                foreach (var val in human.m_RightHand.m_HandBoneIndex)
                    sb.AppendLine($"{indent}  - {val}");
            }

            if (human.m_Handles == null || human.m_Handles.Length == 0)
            {
                sb.AppendLine($"{indent}m_Handles: []");
            }
            else
            {
                sb.AppendLine($"{indent}m_Handles:");
                foreach (var handle in human.m_Handles)
                {
                    sb.AppendLine($"{indent}- m_X:");
                    sb.AppendLine($"{indent}    t: {{x: {F(handle.m_X.t.X)}, y: {F(handle.m_X.t.Y)}, z: {F(handle.m_X.t.Z)}}}");
                    sb.AppendLine($"{indent}    q: {{x: {F(handle.m_X.q.X)}, y: {F(handle.m_X.q.Y)}, z: {F(handle.m_X.q.Z)}, w: {F(handle.m_X.q.W)}}}");
                    sb.AppendLine($"{indent}    s: {{x: {F(handle.m_X.s.X)}, y: {F(handle.m_X.s.Y)}, z: {F(handle.m_X.s.Z)}}}");
                    sb.AppendLine($"{indent}  m_ParentHumanIndex: {handle.m_ParentHumanIndex}");
                    sb.AppendLine($"{indent}  m_ID: {handle.m_ID}");
                }
            }

            if (human.m_ColliderArray == null || human.m_ColliderArray.Length == 0)
            {
                sb.AppendLine($"{indent}m_ColliderArray: []");
            }
            else
            {
                sb.AppendLine($"{indent}m_ColliderArray:");
                foreach (var col in human.m_ColliderArray)
                {
                    sb.AppendLine($"{indent}- m_X:");
                    sb.AppendLine($"{indent}    t: {{x: {F(col.m_X.t.X)}, y: {F(col.m_X.t.Y)}, z: {F(col.m_X.t.Z)}}}");
                    sb.AppendLine($"{indent}    q: {{x: {F(col.m_X.q.X)}, y: {F(col.m_X.q.Y)}, z: {F(col.m_X.q.Z)}, w: {F(col.m_X.q.W)}}}");
                    sb.AppendLine($"{indent}    s: {{x: {F(col.m_X.s.X)}, y: {F(col.m_X.s.Y)}, z: {F(col.m_X.s.Z)}}}");
                    sb.AppendLine($"{indent}  m_Type: {col.m_Type}");
                    sb.AppendLine($"{indent}  m_XMotionType: {col.m_XMotionType}");
                    sb.AppendLine($"{indent}  m_YMotionType: {col.m_YMotionType}");
                    sb.AppendLine($"{indent}  m_ZMotionType: {col.m_ZMotionType}");
                    sb.AppendLine($"{indent}  m_MinLimitX: {F(col.m_MinLimitX)}");
                    sb.AppendLine($"{indent}  m_MaxLimitX: {F(col.m_MaxLimitX)}");
                    sb.AppendLine($"{indent}  m_MaxLimitY: {F(col.m_MaxLimitY)}");
                    sb.AppendLine($"{indent}  m_MaxLimitZ: {F(col.m_MaxLimitZ)}");
                }
            }

            if (human.m_HumanBoneIndex == null || human.m_HumanBoneIndex.Length == 0)
                sb.AppendLine($"{indent}m_HumanBoneIndex: []");
            else
            {
                sb.AppendLine($"{indent}m_HumanBoneIndex:");
                foreach (var idx in human.m_HumanBoneIndex)
                    sb.AppendLine($"{indent}- {idx}");
            }

            if (human.m_HumanBoneMass == null || human.m_HumanBoneMass.Length == 0)
                sb.AppendLine($"{indent}m_HumanBoneMass: []");
            else
            {
                sb.AppendLine($"{indent}m_HumanBoneMass:");
                foreach (var mass in human.m_HumanBoneMass)
                    sb.AppendLine($"{indent}- {F(mass)}");
            }

            if (human.m_ColliderIndex == null || human.m_ColliderIndex.Length == 0)
                sb.AppendLine($"{indent}m_ColliderIndex: []");
            else
            {
                sb.AppendLine($"{indent}m_ColliderIndex:");
                foreach (var idx in human.m_ColliderIndex)
                    sb.AppendLine($"{indent}- {idx}");
            }

            sb.AppendLine($"{indent}m_Scale: {F(human.m_Scale)}");
            sb.AppendLine($"{indent}m_ArmTwist: {F(human.m_ArmTwist)}");
            sb.AppendLine($"{indent}m_ForeArmTwist: {F(human.m_ForeArmTwist)}");
            sb.AppendLine($"{indent}m_UpperLegTwist: {F(human.m_UpperLegTwist)}");
            sb.AppendLine($"{indent}m_LegTwist: {F(human.m_LegTwist)}");
            sb.AppendLine($"{indent}m_ArmStretch: {F(human.m_ArmStretch)}");
            sb.AppendLine($"{indent}m_LegStretch: {F(human.m_LegStretch)}");
            sb.AppendLine($"{indent}m_FeetSpacing: {F(human.m_FeetSpacing)}");
            sb.AppendLine($"{indent}m_HasLeftHand: {(human.m_HasLeftHand ? 1 : 0)}");
            sb.AppendLine($"{indent}m_HasRightHand: {(human.m_HasRightHand ? 1 : 0)}");
            sb.AppendLine($"{indent}m_HasTDoF: {(human.m_HasTDoF ? 1 : 0)}");
        }

        public static bool ExportAvatar(Avatar avatar, string avatarFullPath)
        {
            if (File.Exists(avatarFullPath)) return false;

            var sb = new StringBuilder();
            sb.AppendLine("%YAML 1.1");
            sb.AppendLine("%TAG !u! tag:unity3d.com,2011:");
            sb.AppendLine("--- !u!90 &9000000");
            sb.AppendLine("Avatar:");
            sb.AppendLine("  m_ObjectHideFlags: 0");
            sb.AppendLine("  m_CorrespondingSourceObject: {fileID: 0}");
            sb.AppendLine("  m_PrefabInstance: {fileID: 0}");
            sb.AppendLine("  m_PrefabAsset: {fileID: 0}");
            sb.AppendLine($"  m_Name: {YamlString(avatar.m_Name)}");
            sb.AppendLine($"  m_AvatarSize: {avatar.m_AvatarSize}");

            var m_Avatar = avatar.m_Avatar;
            if (m_Avatar == null)
            {
                sb.AppendLine("  m_Avatar: {}");
            }
            else
            {
                sb.AppendLine("  m_Avatar:");
                sb.AppendLine("    m_AvatarSkeleton:");
                WriteSkeleton(sb, "      ", m_Avatar.m_AvatarSkeleton);
                sb.AppendLine("    m_AvatarSkeletonPose:");
                WriteSkeletonPose(sb, "      ", m_Avatar.m_AvatarSkeletonPose);
                sb.AppendLine("    m_DefaultPose:");
                WriteSkeletonPose(sb, "      ", m_Avatar.m_DefaultPose);

                if (m_Avatar.m_SkeletonNameIDArray == null || m_Avatar.m_SkeletonNameIDArray.Length == 0)
                    sb.AppendLine("    m_SkeletonNameIDArray: []");
                else
                {
                    sb.AppendLine("    m_SkeletonNameIDArray:");
                    foreach (var val in m_Avatar.m_SkeletonNameIDArray)
                        sb.AppendLine($"    - {val}");
                }

                sb.AppendLine("    m_Human:");
                WriteHuman(sb, "      ", m_Avatar.m_Human);

                if (m_Avatar.m_HumanSkeletonIndexArray == null || m_Avatar.m_HumanSkeletonIndexArray.Length == 0)
                    sb.AppendLine("    m_HumanSkeletonIndexArray: []");
                else
                {
                    sb.AppendLine("    m_HumanSkeletonIndexArray:");
                    foreach (var val in m_Avatar.m_HumanSkeletonIndexArray)
                        sb.AppendLine($"    - {val}");
                }

                if (m_Avatar.m_HumanSkeletonReverseIndexArray == null || m_Avatar.m_HumanSkeletonReverseIndexArray.Length == 0)
                    sb.AppendLine("    m_HumanSkeletonReverseIndexArray: []");
                else
                {
                    sb.AppendLine("    m_HumanSkeletonReverseIndexArray:");
                    foreach (var val in m_Avatar.m_HumanSkeletonReverseIndexArray)
                        sb.AppendLine($"    - {val}");
                }

                sb.AppendLine($"    m_RootMotionBoneIndex: {m_Avatar.m_RootMotionBoneIndex}");
                sb.AppendLine("    m_RootMotionBoneX:");
                if (m_Avatar.m_RootMotionBoneX is { } rootMotionBone)
                {
                    sb.AppendLine($"      t: {{x: {F(rootMotionBone.t.X)}, y: {F(rootMotionBone.t.Y)}, z: {F(rootMotionBone.t.Z)}}}");
                    sb.AppendLine($"      q: {{x: {F(rootMotionBone.q.X)}, y: {F(rootMotionBone.q.Y)}, z: {F(rootMotionBone.q.Z)}, w: {F(rootMotionBone.q.W)}}}");
                    sb.AppendLine($"      s: {{x: {F(rootMotionBone.s.X)}, y: {F(rootMotionBone.s.Y)}, z: {F(rootMotionBone.s.Z)}}}");
                }
                else
                {
                    sb.AppendLine("      t: {x: 0, y: 0, z: 0}");
                    sb.AppendLine("      q: {x: 0, y: 0, z: 0, w: 1}");
                    sb.AppendLine("      s: {x: 1, y: 1, z: 1}");
                }

                sb.AppendLine("    m_RootMotionSkeleton:");
                WriteSkeleton(sb, "      ", m_Avatar.m_RootMotionSkeleton);

                sb.AppendLine("    m_RootMotionSkeletonPose:");
                WriteSkeletonPose(sb, "      ", m_Avatar.m_RootMotionSkeletonPose);

                if (m_Avatar.m_RootMotionSkeletonIndexArray == null || m_Avatar.m_RootMotionSkeletonIndexArray.Length == 0)
                    sb.AppendLine("    m_RootMotionSkeletonIndexArray: []");
                else
                {
                    sb.AppendLine("    m_RootMotionSkeletonIndexArray:");
                    foreach (var val in m_Avatar.m_RootMotionSkeletonIndexArray)
                        sb.AppendLine($"    - {val}");
                }
            }

            if (avatar.m_TOS == null || avatar.m_TOS.Length == 0)
            {
                sb.AppendLine("  m_TOS: []");
            }
            else
            {
                sb.AppendLine("  m_TOS:");
                foreach (var pair in avatar.m_TOS)
                {
                    sb.AppendLine($"  - first: {pair.Key}");
                    sb.AppendLine($"    second: {YamlString(pair.Value)}");
                }
            }

            sb.AppendLine("  m_HumanDescription:");
            sb.AppendLine("    m_Human: []");
            if (m_Avatar?.m_AvatarSkeleton?.m_Node == null || m_Avatar.m_AvatarSkeleton.m_Node.Length == 0)
            {
                sb.AppendLine("    m_Skeleton: []");
            }
            else
            {
                sb.AppendLine("    m_Skeleton:");
                for (int i = 0; i < m_Avatar.m_AvatarSkeleton.m_Node.Length; i++)
                {
                    var node = m_Avatar.m_AvatarSkeleton.m_Node[i];
                    var nameHash = m_Avatar.m_AvatarSkeleton.m_ID[i];
                    var path = avatar.FindBonePath(nameHash) ?? string.Empty;
                    var name = path;
                    var slashIdx = path.LastIndexOf('/');
                    if (slashIdx >= 0)
                    {
                        name = path.Substring(slashIdx + 1);
                    }
                    if (string.IsNullOrEmpty(name))
                    {
                        name = i == 0 ? (avatar.m_Name.EndsWith("Avatar") ? avatar.m_Name.Substring(0, avatar.m_Name.Length - 6) : avatar.m_Name) : $"Bone_{i}";
                    }

                    var parentName = string.Empty;
                    if (node.m_ParentId >= 0 && node.m_ParentId < m_Avatar.m_AvatarSkeleton.m_Node.Length)
                    {
                        var parentHash = m_Avatar.m_AvatarSkeleton.m_ID[node.m_ParentId];
                        var parentPath = avatar.FindBonePath(parentHash) ?? string.Empty;
                        parentName = parentPath;
                        var pSlashIdx = parentPath.LastIndexOf('/');
                        if (pSlashIdx >= 0)
                        {
                            parentName = parentPath.Substring(pSlashIdx + 1);
                        }
                        if (string.IsNullOrEmpty(parentName))
                        {
                            parentName = node.m_ParentId == 0 ? (avatar.m_Name.EndsWith("Avatar") ? avatar.m_Name.Substring(0, avatar.m_Name.Length - 6) : avatar.m_Name) : $"Bone_{node.m_ParentId}";
                        }
                    }

                    var pos = Vector3.Zero;
                    var rot = new Quaternion(0, 0, 0, 1);
                    var scale = Vector3.One;
                    if (m_Avatar.m_AvatarSkeletonPose?.m_X != null && i < m_Avatar.m_AvatarSkeletonPose.m_X.Length)
                    {
                        var xf = m_Avatar.m_AvatarSkeletonPose.m_X[i];
                        pos = xf.t;
                        rot = xf.q;
                        scale = xf.s;
                    }

                    sb.AppendLine("    - m_Name: " + YamlString(name));
                    sb.AppendLine("      m_ParentName: " + YamlString(parentName));
                    sb.AppendLine($"      m_Position: {{x: {F(pos.X)}, y: {F(pos.Y)}, z: {F(pos.Z)}}}");
                    sb.AppendLine($"      m_Rotation: {{x: {F(rot.X)}, y: {F(rot.Y)}, z: {F(rot.Z)}, w: {F(rot.W)}}}");
                    sb.AppendLine($"      m_Scale: {{x: {F(scale.X)}, y: {F(scale.Y)}, z: {F(scale.Z)}}}");
                }
            }

            sb.AppendLine("    m_ArmTwist: 0.5");
            sb.AppendLine("    m_ForeArmTwist: 0.5");
            sb.AppendLine("    m_UpperLegTwist: 0.5");
            sb.AppendLine("    m_LegTwist: 0.5");
            sb.AppendLine("    m_ArmStretch: 0.05");
            sb.AppendLine("    m_LegStretch: 0.05");
            sb.AppendLine("    m_FeetSpacing: 0");
            sb.AppendLine("    m_GlobalScale: 1");
            string rootMotionBoneName = string.Empty;
            if (m_Avatar != null && m_Avatar.m_RootMotionBoneIndex >= 0 && m_Avatar.m_RootMotionBoneIndex < m_Avatar.m_AvatarSkeleton?.m_Node.Length)
            {
                var hash = m_Avatar.m_AvatarSkeleton.m_ID[m_Avatar.m_RootMotionBoneIndex];
                var rootPath = avatar.FindBonePath(hash) ?? string.Empty;
                rootMotionBoneName = rootPath;
                var slashIdx = rootPath.LastIndexOf('/');
                if (slashIdx >= 0)
                {
                    rootMotionBoneName = rootPath.Substring(slashIdx + 1);
                }
            }
            sb.AppendLine("    m_RootMotionBoneName: " + YamlString(rootMotionBoneName));
            sb.AppendLine("    m_HasTranslationDoF: 0");
            sb.AppendLine("    m_HasExtraRoot: 1");
            sb.AppendLine("    m_SkeletonHasParents: 1");

            EnsureParentDirectory(avatarFullPath);
            File.WriteAllText(avatarFullPath, sb.ToString(), Encoding.UTF8);
            return true;
        }

        public static bool ExportAnimatorController(AnimatorController controller, string exportFullPath)
            => UnityProjectExporterService.ExportStandaloneAnimator(controller, exportFullPath);

        public static bool ExportAnimatorOverrideController(AnimatorOverrideController overrideController, string exportFullPath)
            => UnityProjectExporterService.ExportStandaloneAnimator(overrideController, exportFullPath);
        #endregion

        private static void EnsureParentDirectory(string filePath)
        {
            var directory = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }
        }

        #region Unity Model and Animation Helpers
        public static void WriteModelMetaIfMissing(string modelFbxPath, Object? obj = null)
        {
            WriteModelMetaIfMissing(modelFbxPath, obj, imported: null, avatar: obj as Avatar);
        }

        public static void WriteModelMetaIfMissing(string modelFbxPath, Object? obj, IImported? imported, Avatar? avatar = null,
            string? guid = null, Func<string, string>? stageOutputPath = null)
        {
            var metaPath = modelFbxPath + ".meta";
            if (File.Exists(metaPath)) return;
            guid ??= GenerateStableGuid(obj);
            var resolvedAvatar = avatar ?? obj as Avatar ?? (imported as ModelConverter)?.SourceAvatar;
            int animType = DetermineModelAnimationType(imported, resolvedAvatar, isAnimationClipFbx: false);
            bool importAnimation = imported?.AnimationList?.Count > 0;
            var targetMetaPath = stageOutputPath?.Invoke(metaPath) ?? metaPath;
            WriteStreamedTextFileAtomic(
                targetMetaPath,
                Encoding.UTF8,
                writer => WriteModelMeta(writer, guid, animType, importAnimation, isAnimationClipFbx: false, resolvedAvatar),
                bufferSize: 4096);
        }

        public static void WriteAnimationMetaIfMissing(string animFbxPath, Object? obj = null)
        {
            WriteAnimationMetaIfMissing(animFbxPath, obj, imported: null, avatar: obj as Avatar);
        }

        public static void WriteAnimationMetaIfMissing(string animFbxPath, Object? obj, IImported? imported, Avatar? avatar = null,
            string? guid = null, Func<string, string>? stageOutputPath = null)
        {
            var metaPath = animFbxPath + ".meta";
            if (File.Exists(metaPath)) return;
            guid ??= GenerateStableGuid(obj);
            var resolvedAvatar = avatar ?? obj as Avatar ?? (imported as ModelConverter)?.SourceAvatar;
            int animType = DetermineModelAnimationType(imported, resolvedAvatar, isAnimationClipFbx: true);
            var targetMetaPath = stageOutputPath?.Invoke(metaPath) ?? metaPath;
            WriteStreamedTextFileAtomic(
                targetMetaPath,
                Encoding.UTF8,
                writer => WriteModelMeta(writer, guid, animType, importAnimation: true, isAnimationClipFbx: true, resolvedAvatar),
                bufferSize: 4096);
        }

        public static bool IsHumanoidAvatar(Avatar? avatar)
        {
            var human = avatar?.m_Avatar?.m_Human;
            if (human?.m_HumanBoneIndex == null || human.m_HumanBoneIndex.Length == 0)
            {
                return false;
            }
            for (int i = 0; i < human.m_HumanBoneIndex.Length; i++)
            {
                if (human.m_HumanBoneIndex[i] >= 0)
                {
                    return true;
                }
            }
            return false;
        }

        private static int DetermineModelAnimationType(IImported? imported, Avatar? avatar, bool isAnimationClipFbx)
        {
            // 3 = Humanoid ONLY when a genuine Humanoid Avatar is present
            if (IsHumanoidAvatar(avatar))
            {
                return 3;
            }

            if (isAnimationClipFbx || avatar != null)
            {
                return 2; // Generic
            }

            if (imported != null)
            {
                bool hasBones = imported.MeshList != null && imported.MeshList.Any(m => m?.BoneList != null && m.BoneList.Count > 0);
                bool hasAnims = imported.AnimationList != null && imported.AnimationList.Count > 0;
                if (hasBones || hasAnims)
                {
                    return 2; // Generic
                }
            }

            return 0; // None (static mesh)
        }

        private static string BuildModelMeta(string guid, int animationType, bool importAnimation, bool isAnimationClipFbx, Avatar? avatar)
        {
            using var writer = new StringWriter(CultureInfo.InvariantCulture);
            WriteModelMeta(writer, guid, animationType, importAnimation, isAnimationClipFbx, avatar);
            return writer.ToString();
        }

        private static void WriteModelMeta(TextWriter writer, string guid, int animationType, bool importAnimation, bool isAnimationClipFbx, Avatar? avatar)
        {
            Span<char> numBuf = stackalloc char[32];
            writer.WriteLine("fileFormatVersion: 2");
            writer.Write("guid: ");
            writer.WriteLine(guid);
            writer.WriteLine("ModelImporter:");
            writer.WriteLine("  serializedVersion: 24501");
            writer.WriteLine("  internalIDToNameTable: []");
            writer.WriteLine("  externalObjects: {}");
            writer.WriteLine("  materials:");
            writer.Write("    materialImportMode: ");
            writer.WriteLine(isAnimationClipFbx ? '0' : '2');
            writer.WriteLine("    materialName: 0");
            writer.WriteLine("    materialSearch: 1");
            writer.WriteLine("    materialLocation: 1");
            writer.WriteLine("    searchTexturesGlobally: 0");
            writer.WriteLine("  animations:");
            writer.WriteLine("    legacyGenerateAnimations: 4");
            writer.WriteLine("    bakeSimulation: 0");
            writer.WriteLine("    resampleCurves: 1");
            writer.WriteLine("    optimizeGameObjects: 0");
            writer.WriteLine("    removeConstantScaleCurves: 0");
            writer.WriteLine("    motionNodeName: ");
            writer.WriteLine("    animationImportErrors: ");
            writer.WriteLine("    animationImportWarnings: ");
            writer.WriteLine("    animationRetargetingWarnings: ");
            writer.WriteLine("    animationDoRetargetingWarnings: 0");
            writer.WriteLine("    importAnimatedCustomProperties: 0");
            writer.WriteLine("    importConstraints: 0");
            writer.Write("    animationCompression: ");
            writer.WriteLine(isAnimationClipFbx ? '1' : '3');
            writer.WriteLine("    animationRotationError: 0.5");
            writer.WriteLine("    animationPositionError: 0.5");
            writer.WriteLine("    animationScaleError: 0.5");
            writer.WriteLine("    animationWrapMode: 0");
            writer.WriteLine("    extraExposedTransformPaths: []");
            writer.WriteLine("    extraUserProperties: []");
            writer.WriteLine("    clipAnimations: []");
            writer.WriteLine("    isReadable: 0");
            writer.WriteLine("  meshes:");
            writer.WriteLine("    lODScreenPercentages: []");
            writer.WriteLine("    globalScale: 1");
            writer.WriteLine("    meshCompression: 0");
            writer.WriteLine("    addColliders: 0");
            writer.WriteLine("    useSRGBMaterialColor: 1");
            writer.WriteLine("    sortHierarchyByName: 1");
            writer.WriteLine("    importPhysicalCameras: 1");
            writer.WriteLine("    importVisibility: 1");
            writer.WriteLine("    importBlendShapes: 1");
            writer.WriteLine("    importCameras: 1");
            writer.WriteLine("    importLights: 1");
            writer.WriteLine("    nodeNameCollisionStrategy: 1");
            writer.WriteLine("    fileIdsGeneration: 2");
            writer.WriteLine("    swapUVChannels: 0");
            writer.WriteLine("    generateSecondaryUV: 0");
            writer.WriteLine("    useFileUnits: 1");
            writer.WriteLine("    keepQuads: 0");
            writer.WriteLine("    weldVertices: 1");
            writer.WriteLine("    bakeAxisConversion: 0");
            writer.WriteLine("    preserveHierarchy: 0");
            writer.WriteLine("    skinWeightsMode: 0");
            writer.WriteLine("    maxBonesPerVertex: 4");
            writer.WriteLine("    minBoneWeight: 0.001");
            writer.WriteLine("    optimizeBones: 1");
            writer.WriteLine("    generateMeshLods: 0");
            writer.WriteLine("    meshLodGenerationFlags: 0");
            writer.WriteLine("    maximumMeshLod: -1");
            writer.WriteLine("    importUVs: -1");
            writer.WriteLine("    importVertexColors: 1");
            writer.WriteLine("    meshOptimizationFlags: -1");
            writer.WriteLine("    indexFormat: 0");
            writer.WriteLine("    secondaryUVAngleDistortion: 8");
            writer.WriteLine("    secondaryUVAreaDistortion: 15.000001");
            writer.WriteLine("    secondaryUVHardAngle: 88");
            writer.WriteLine("    secondaryUVMarginMethod: 1");
            writer.WriteLine("    secondaryUVMinLightmapResolution: 40");
            writer.WriteLine("    secondaryUVMinObjectScale: 1");
            writer.WriteLine("    secondaryUVPackMargin: 4");
            writer.WriteLine("    useFileScale: 1");
            writer.WriteLine("    strictVertexDataChecks: 0");
            writer.WriteLine("  tangentSpace:");
            writer.WriteLine("    normalSmoothAngle: 60");
            writer.WriteLine("    normalImportMode: 0");
            writer.WriteLine("    tangentImportMode: 3");
            writer.WriteLine("    normalCalculationMode: 4");
            writer.WriteLine("    legacyComputeAllNormalsFromSmoothingGroupsWhenMeshHasBlendShapes: 0");
            writer.WriteLine("    blendShapeNormalImportMode: 1");
            writer.WriteLine("    normalSmoothingSource: 0");
            writer.WriteLine("    calculateBlendshapeNormalsDeltaFromImportedNormals: 0");
            writer.WriteLine("  referencedClips: []");
            writer.Write("  importAnimation: ");
            writer.WriteLine(importAnimation ? '1' : '0');
            writer.WriteLine("  humanDescription:");
            writer.WriteLine("    serializedVersion: 3");
            WriteHumanDescriptionYaml(writer, animationType == 3 ? avatar : null, numBuf);
            writer.WriteLine("  lastHumanDescriptionAvatarSource: {instanceID: 0}");
            writer.WriteLine("  autoGenerateAvatarMappingIfUnspecified: 1");
            writer.Write("  animationType: ");
            WriteInt(writer, animationType, numBuf);
            writer.WriteLine();
            writer.WriteLine("  humanoidOversampling: 1");
            writer.Write("  avatarSetup: ");
            writer.WriteLine(animationType == 0 ? '0' : '1');
            writer.WriteLine("  addHumanoidExtraRootOnlyWhenUsingAvatar: 1");
            writer.WriteLine("  importBlendShapeDeformPercent: 1");
            writer.WriteLine("  remapMaterialsIfMaterialImportModeIsNone: 0");
            writer.WriteLine("  additionalBone: 0");
            writer.WriteLine("  userData: ");
            writer.WriteLine("  assetBundleName: ");
            writer.WriteLine("  assetBundleVariant: ");
        }

        private static void WriteHumanDescriptionYaml(TextWriter writer, Avatar? avatar, Span<char> numBuf)
        {
            var desc = avatar?.m_HumanDescription;
            if (desc?.m_Human != null && desc.m_Human.Length > 0)
            {
                writer.WriteLine("    human:");
                foreach (var hb in desc.m_Human)
                {
                    writer.Write("    - boneName: ");
                    writer.WriteLine(YamlString(hb.m_BoneName));
                    writer.Write("      humanName: ");
                    writer.WriteLine(YamlString(hb.m_HumanName));
                    var l = hb.m_Limit;
                    if (l != null)
                    {
                        writer.Write("      limit: {min: {x: ");
                        WriteFloat(writer, l.m_Min.X, numBuf);
                        writer.Write(", y: ");
                        WriteFloat(writer, l.m_Min.Y, numBuf);
                        writer.Write(", z: ");
                        WriteFloat(writer, l.m_Min.Z, numBuf);
                        writer.Write("}, max: {x: ");
                        WriteFloat(writer, l.m_Max.X, numBuf);
                        writer.Write(", y: ");
                        WriteFloat(writer, l.m_Max.Y, numBuf);
                        writer.Write(", z: ");
                        WriteFloat(writer, l.m_Max.Z, numBuf);
                        writer.Write("}, value: {x: ");
                        WriteFloat(writer, l.m_Value.X, numBuf);
                        writer.Write(", y: ");
                        WriteFloat(writer, l.m_Value.Y, numBuf);
                        writer.Write(", z: ");
                        WriteFloat(writer, l.m_Value.Z, numBuf);
                        writer.Write("}, length: ");
                        WriteFloat(writer, l.m_Length, numBuf);
                        writer.Write(", modified: ");
                        writer.Write(l.m_Modified ? '1' : '0');
                        writer.WriteLine('}');
                    }
                    else
                    {
                        writer.WriteLine("      limit: {min: {x: 0, y: 0, z: 0}, max: {x: 0, y: 0, z: 0}, value: {x: 0, y: 0, z: 0}, length: 0, modified: 0}");
                    }
                }
                writer.WriteLine("    skeleton: []");
                writer.Write("    armTwist: "); WriteFloat(writer, desc.m_ArmTwist, numBuf); writer.WriteLine();
                writer.Write("    foreArmTwist: "); WriteFloat(writer, desc.m_ForeArmTwist, numBuf); writer.WriteLine();
                writer.Write("    upperLegTwist: "); WriteFloat(writer, desc.m_UpperLegTwist, numBuf); writer.WriteLine();
                writer.Write("    legTwist: "); WriteFloat(writer, desc.m_LegTwist, numBuf); writer.WriteLine();
                writer.Write("    armStretch: "); WriteFloat(writer, desc.m_ArmStretch, numBuf); writer.WriteLine();
                writer.Write("    legStretch: "); WriteFloat(writer, desc.m_LegStretch, numBuf); writer.WriteLine();
                writer.Write("    feetSpacing: "); WriteFloat(writer, desc.m_FeetSpacing, numBuf); writer.WriteLine();
                writer.WriteLine("    globalScale: 1");
                writer.Write("    rootMotionBoneName: "); writer.WriteLine(YamlString(desc.m_RootMotionBoneName));
                writer.Write("    hasTranslationDoF: "); writer.WriteLine(desc.m_HasTranslationDoF ? '1' : '0');
                writer.Write("    hasExtraRoot: "); writer.WriteLine(desc.m_HasExtraRoot ? '1' : '0');
                writer.Write("    skeletonHasParents: "); writer.WriteLine(desc.m_SkeletonHasParents ? '1' : '0');
                return;
            }

            var human = avatar?.m_Avatar?.m_Human;
            var avSkel = avatar?.m_Avatar?.m_AvatarSkeleton;
            var hIdxArr = avatar?.m_Avatar?.m_HumanSkeletonIndexArray;
            var mappedBones = new List<(string BoneName, string HumanName)>();

            if (avatar != null && human?.m_HumanBoneIndex != null && avSkel?.m_ID != null && hIdxArr != null)
            {
                string? ResolveLeafBoneName(int hSkelIdx)
                {
                    if (hSkelIdx < 0 || hSkelIdx >= hIdxArr.Length) return null;
                    int avNode = hIdxArr[hSkelIdx];
                    if (avNode < 0 || avNode >= avSkel.m_ID.Length) return null;
                    var path = avatar.FindBonePath(avSkel.m_ID[avNode]);
                    if (string.IsNullOrEmpty(path)) return null;
                    int slash = path.LastIndexOf('/');
                    return slash >= 0 ? path.Substring(slash + 1) : path;
                }

                var hipsLeaf = ResolveLeafBoneName(human.m_HumanBoneIndex[0]);
                if (!string.IsNullOrEmpty(hipsLeaf))
                {
                    mappedBones.Add((hipsLeaf, "Hips"));
                }

                bool isLegacy24 = human.m_HumanBoneIndex.Length < 25;
                foreach (var def in HumanoidMuscleDecoder.BodyBoneDefs)
                {
                    int bodyIdx = isLegacy24 ? def.BodyIndexLegacy : def.BodyIndex56;
                    if (bodyIdx < 0 || bodyIdx >= human.m_HumanBoneIndex.Length) continue;
                    var leaf = ResolveLeafBoneName(human.m_HumanBoneIndex[bodyIdx]);
                    if (!string.IsNullOrEmpty(leaf))
                    {
                        mappedBones.Add((leaf, def.UnityName));
                    }
                }

                if (human.m_LeftHand?.m_HandBoneIndex != null)
                {
                    int count = Math.Min(human.m_LeftHand.m_HandBoneIndex.Length, HumanoidMuscleDecoder.LeftHandBoneNames.Length);
                    for (int i = 0; i < count; i++)
                    {
                        var leaf = ResolveLeafBoneName(human.m_LeftHand.m_HandBoneIndex[i]);
                        if (!string.IsNullOrEmpty(leaf))
                        {
                            mappedBones.Add((leaf, HumanoidMuscleDecoder.LeftHandBoneNames[i]));
                        }
                    }
                }

                if (human.m_RightHand?.m_HandBoneIndex != null)
                {
                    int count = Math.Min(human.m_RightHand.m_HandBoneIndex.Length, HumanoidMuscleDecoder.RightHandBoneNames.Length);
                    for (int i = 0; i < count; i++)
                    {
                        var leaf = ResolveLeafBoneName(human.m_RightHand.m_HandBoneIndex[i]);
                        if (!string.IsNullOrEmpty(leaf))
                        {
                            mappedBones.Add((leaf, HumanoidMuscleDecoder.RightHandBoneNames[i]));
                        }
                    }
                }
            }

            if (mappedBones.Count == 0)
            {
                writer.WriteLine("    human: []");
            }
            else
            {
                writer.WriteLine("    human:");
                foreach (var (boneName, humanName) in mappedBones)
                {
                    writer.Write("    - boneName: ");
                    writer.WriteLine(YamlString(boneName));
                    writer.Write("      humanName: ");
                    writer.WriteLine(YamlString(humanName));
                    writer.WriteLine("      limit: {min: {x: 0, y: 0, z: 0}, max: {x: 0, y: 0, z: 0}, value: {x: 0, y: 0, z: 0}, length: 0, modified: 0}");
                }
            }

            writer.WriteLine("    skeleton: []");
            writer.Write("    armTwist: "); WriteFloat(writer, human?.m_ArmTwist ?? 0.5f, numBuf); writer.WriteLine();
            writer.Write("    foreArmTwist: "); WriteFloat(writer, human?.m_ForeArmTwist ?? 0.5f, numBuf); writer.WriteLine();
            writer.Write("    upperLegTwist: "); WriteFloat(writer, human?.m_UpperLegTwist ?? 0.5f, numBuf); writer.WriteLine();
            writer.Write("    legTwist: "); WriteFloat(writer, human?.m_LegTwist ?? 0.5f, numBuf); writer.WriteLine();
            writer.Write("    armStretch: "); WriteFloat(writer, human?.m_ArmStretch ?? 0.05f, numBuf); writer.WriteLine();
            writer.Write("    legStretch: "); WriteFloat(writer, human?.m_LegStretch ?? 0.05f, numBuf); writer.WriteLine();
            writer.Write("    feetSpacing: "); WriteFloat(writer, human?.m_FeetSpacing ?? 0f, numBuf); writer.WriteLine();
            writer.WriteLine("    globalScale: 1");
            writer.WriteLine("    rootMotionBoneName: ");
            writer.Write("    hasTranslationDoF: "); writer.WriteLine(human?.m_HasTDoF == true ? '1' : '0');
            writer.WriteLine("    hasExtraRoot: 0");
            writer.WriteLine("    skeletonHasParents: 1");
        }

        public static void ExportUnityAnimationClip(ImportedKeyframedAnimation anim, string outputPath)
        {
            ExportUnityAnimationClip(anim, outputPath, rootFrameName: null);
        }

        public static void ExportUnityAnimationClip(ImportedKeyframedAnimation anim, string outputPath, string? rootFrameName)
        {
            EnsureParentDirectory(outputPath);
            WriteStreamedTextFileAtomic(outputPath, Encoding.UTF8,
                writer => new ImportedAnimationClipWriter(writer).Write(anim, rootFrameName));
        }
        #endregion
    }
}
