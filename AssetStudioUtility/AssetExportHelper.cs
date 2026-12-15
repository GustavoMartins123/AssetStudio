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
            var exportName = string.IsNullOrEmpty(material.m_Name) ? fallbackName : material.m_Name;
            EnsureParentDirectory(targetFilePath);
            WriteTextFileAtomic(targetFilePath, BuildUnityMaterial(material, exportName, exportPath, textureFormat));
            return true;
        }

        private static string BuildUnityMaterial(Material material, string materialName, string exportPath, ImageFormat textureFormat)
        {
            var sb = new StringBuilder();
            sb.AppendLine("%YAML 1.1");
            sb.AppendLine("%TAG !u! tag:unity3d.com,2011:");
            sb.AppendLine("--- !u!21 &2100000");
            sb.AppendLine("Material:");
            sb.AppendLine("  serializedVersion: 8");
            sb.AppendLine("  m_ObjectHideFlags: 0");
            sb.AppendLine("  m_CorrespondingSourceObject: {fileID: 0}");
            sb.AppendLine("  m_PrefabInstance: {fileID: 0}");
            sb.AppendLine("  m_PrefabAsset: {fileID: 0}");
            sb.AppendLine($"  m_Name: {YamlString(materialName)}");
            sb.AppendLine($"  m_Shader: {GetShaderReference(material, exportPath)}");
            sb.AppendLine("  m_Parent: {fileID: 0}");
            sb.AppendLine("  m_ModifiedSerializedProperties: 0");
            sb.AppendLine("  m_ValidKeywords: []");
            sb.AppendLine("  m_InvalidKeywords: []");
            sb.AppendLine("  m_LightmapFlags: 4");
            sb.AppendLine("  m_EnableInstancingVariants: 0");
            sb.AppendLine("  m_DoubleSidedGI: 0");
            sb.AppendLine("  m_CustomRenderQueue: -1");
            sb.AppendLine("  stringTagMap: {}");
            sb.AppendLine("  disabledShaderPasses: []");
            sb.AppendLine("  m_LockedProperties: ");
            sb.AppendLine("  m_SavedProperties:");
            sb.AppendLine("    serializedVersion: 3");

            var texEnvs = material.m_SavedProperties?.m_TexEnvs;
            if (texEnvs == null || texEnvs.Length == 0)
            {
                sb.AppendLine("    m_TexEnvs: []");
            }
            else
            {
                sb.AppendLine("    m_TexEnvs:");
                foreach (var texEnv in texEnvs)
                {
                    AppendTextureEnv(sb, texEnv.Key, texEnv.Value, exportPath, textureFormat);
                }
            }

            var ints = material.m_SavedProperties?.m_Ints;
            if (ints == null || ints.Length == 0)
            {
                sb.AppendLine("    m_Ints: []");
            }
            else
            {
                sb.AppendLine("    m_Ints:");
                foreach (var value in ints)
                {
                    sb.AppendLine($"    - {value.Key}: {value.Value}");
                }
            }

            var floats = material.m_SavedProperties?.m_Floats;
            if (floats == null || floats.Length == 0)
            {
                sb.AppendLine("    m_Floats: []");
            }
            else
            {
                sb.AppendLine("    m_Floats:");
                foreach (var value in floats)
                {
                    sb.AppendLine($"    - {value.Key}: {F(value.Value)}");
                }
            }

            var colors = material.m_SavedProperties?.m_Colors;
            if (colors == null || colors.Length == 0)
            {
                sb.AppendLine("    m_Colors: []");
            }
            else
            {
                sb.AppendLine("    m_Colors:");
                foreach (var value in colors)
                {
                    sb.AppendLine($"    - {value.Key}: {{r: {F(value.Value.R)}, g: {F(value.Value.G)}, b: {F(value.Value.B)}, a: {F(value.Value.A)}}}");
                }
            }

            sb.AppendLine("  m_BuildTextureStacks: []");
            sb.AppendLine("  m_AllowLocking: 1");
            AppendRenderPipelineAssetVersion(sb, material);
            return sb.ToString();
        }

        private static void AppendTextureEnv(StringBuilder sb, string property, UnityTexEnv texEnv, string exportPath, ImageFormat textureFormat)
        {
            sb.AppendLine($"    - {property}:");
            sb.Append("        m_Texture: ");
            if (texEnv != null
                && texEnv.m_Texture.TryGet<Texture2D>(out var texture)
                && TryGetExportedTextureGuid(exportPath, texture, textureFormat, out var guid))
            {
                sb.AppendLine($"{{fileID: 2800000, guid: {guid}, type: 3}}");
            }
            else
            {
                sb.AppendLine("{fileID: 0}");
            }

            var scale = texEnv?.m_Scale ?? new Vector2(1, 1);
            var offset = texEnv?.m_Offset ?? Vector2.Zero;
            sb.AppendLine($"        m_Scale: {{x: {F(scale.X)}, y: {F(scale.Y)}}}");
            sb.AppendLine($"        m_Offset: {{x: {F(offset.X)}, y: {F(offset.Y)}}}");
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
            var texEnvNames = material.m_SavedProperties?.m_TexEnvs?.Select(x => x.Key) ?? Enumerable.Empty<string>();
            var floatNames = material.m_SavedProperties?.m_Floats?.Select(x => x.Key) ?? Enumerable.Empty<string>();
            var colorNames = material.m_SavedProperties?.m_Colors?.Select(x => x.Key) ?? Enumerable.Empty<string>();
            var names = new HashSet<string>(texEnvNames.Concat(floatNames).Concat(colorNames));

            if (names.Contains("_BaseMap")
                && (names.Contains("_WorkflowMode")
                    || names.Contains("_MetallicGlossMap")
                    || names.Contains("_SpecGlossMap")
                    || names.Contains("_BumpMap")))
            {
                return "Universal Render Pipeline/Lit";
            }

            if (names.Contains("_MainTex") || names.Contains("_Color"))
            {
                return "Standard";
            }

            return null;
        }

        private static void AppendRenderPipelineAssetVersion(StringBuilder sb, Material material)
        {
            var shaderName = material.m_Shader.TryGet(out var shader)
                ? shader.m_ParsedForm?.m_Name ?? shader.m_Name
                : null;

            if (shaderName == null || !shaderName.StartsWith("Universal Render Pipeline/", StringComparison.Ordinal))
            {
                return;
            }

            sb.AppendLine("--- !u!114 &8810925001771847065");
            sb.AppendLine("MonoBehaviour:");
            sb.AppendLine("  m_ObjectHideFlags: 11");
            sb.AppendLine("  m_CorrespondingSourceObject: {fileID: 0}");
            sb.AppendLine("  m_PrefabInstance: {fileID: 0}");
            sb.AppendLine("  m_PrefabAsset: {fileID: 0}");
            sb.AppendLine("  m_GameObject: {fileID: 0}");
            sb.AppendLine("  m_Enabled: 1");
            sb.AppendLine("  m_EditorHideFlags: 0");
            sb.AppendLine("  m_Script: {fileID: 11500000, guid: d0353a89b1f911e48b9e16bdc9f2e058, type: 3}");
            sb.AppendLine("  m_Name: ");
            sb.AppendLine("  m_EditorClassIdentifier: Unity.RenderPipelines.Universal.Editor::UnityEditor.Rendering.Universal.AssetVersion");
            sb.AppendLine("  version: 10");
        }

        private static bool TryGetExportedTextureGuid(string materialExportPath, Texture2D texture, ImageFormat textureFormat, [NotNullWhen(true)] out string? guid)
        {
            guid = null;
            var textureFolder = GetTextureExportFolder(materialExportPath);
            var extension = "." + textureFormat.ToString().ToLowerInvariant();
            var texturePath = Path.Combine(textureFolder, FixFileName(texture.m_Name) + extension);
            var metaPath = texturePath + ".meta";
            if (File.Exists(metaPath) && TryReadGuid(metaPath, out guid))
            {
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

            var shaderFileName = shaderName.Split('/').Last() + ".shader.meta";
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
                foreach (var line in File.ReadLines(metaPath))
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
            File.WriteAllText(metaPath, BuildTextureMeta(GenerateStableGuid(obj), obj, isNormalMap), Encoding.UTF8);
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

            return $@"fileFormatVersion: 2
guid: {guid}
TextureImporter:
  internalIDToNameTable: []
  externalObjects: {{}}
  serializedVersion: 13
  mipmaps:
    mipMapMode: 0
    enableMipMap: {enableMipMap}
    sRGBTexture: {sRGBTexture}
    linearTexture: {linearTexture}
    fadeOut: 0
    borderMipMap: 0
    mipMapsPreserveCoverage: 0
    alphaTestReferenceValue: 0.5
    mipMapFadeDistanceStart: 1
    mipMapFadeDistanceEnd: 3
  textureSettings:
    serializedVersion: 2
    filterMode: {filterMode}
    aniso: {aniso}
    mipBias: {F(mipBias)}
    wrapU: {wrapU}
    wrapV: {wrapV}
    wrapW: {wrapW}
  textureType: {textureType}
  textureShape: 1
  platformSettings: []
  spriteSheet:
    serializedVersion: 2
    sprites: []
    outline: []
    physicsShape: []
    bones: []
    spriteID: 
    internalID: 0
    vertices: []
    indices: 
    edges: []
    weights: []
  userData: 
  assetBundleName: 
  assetBundleVariant: 
";
        }

        private static string YamlString(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }
            if (value.IndexOfAny(new[] { ':', '#', '{', '}', '[', ']', ',', '"', '\r', '\n', '\t', '\\' }) >= 0)
            {
                return "\"" + value
                    .Replace("\\", "\\\\")
                    .Replace("\"", "\\\"")
                    .Replace("\r", "\\r")
                    .Replace("\n", "\\n")
                    .Replace("\t", "\\t") + "\"";
            }
            return value;
        }

        private static string F(float value)
        {
            return value.ToString("0.########", CultureInfo.InvariantCulture);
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

        private class CustomCurve<T>
        {
            public required string Path;
            public string Attribute = string.Empty;
            public ClassIDType ClassId = ClassIDType.SkinnedMeshRenderer;
            public byte CustomType;
            public uint BindingAttribute;
            public bool HasExplicitBindingAttribute;
            public List<CustomKeyframe<T>> Keyframes = new List<CustomKeyframe<T>>();
        }

        private readonly struct CustomKeyframe<T>
        {
            public readonly float Time;
            public readonly T Value;
            public readonly float InSlope;
            public readonly float OutSlope;

            public CustomKeyframe(float time, T value, float inSlope = 0f, float outSlope = 0f)
            {
                Time = time;
                Value = value;
                InSlope = inSlope;
                OutSlope = outSlope;
            }
        }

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
            var crc = new SevenZip.CRC();
            var bytes = Encoding.UTF8.GetBytes(path);
            crc.Update(bytes, 0, (uint)bytes.Length);
            dict[crc.GetDigest()] = path;

            int index;
            var subPath = path;
            while ((index = subPath.IndexOf("/", StringComparison.Ordinal)) >= 0)
            {
                subPath = subPath.Substring(index + 1);
                crc = new SevenZip.CRC();
                bytes = Encoding.UTF8.GetBytes(subPath);
                crc.Update(bytes, 0, (uint)bytes.Length);
                dict[crc.GetDigest()] = subPath;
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
                        morphChannelNames[ComputeUnityCrc32(channel.name)] = blendShapeName;
                        morphChannelNames[ComputeUnityCrc32(blendShapeName)] = blendShapeName;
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

        private static uint ComputeUnityCrc32(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return 0;
            }
            var crc = new SevenZip.CRC();
            var bytes = Encoding.UTF8.GetBytes(text);
            crc.Update(bytes, 0, (uint)bytes.Length);
            return crc.GetDigest();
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
                writer => WriteUnityAnimationClip(writer, clip, bonePathHash, morphChannelNames));
            return true;
        }

        private static void WriteTextFileAtomic(string filePath, string content)
        {
            WriteStreamedTextFileAtomic(
                filePath,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                writer => writer.Write(content));
        }

        private static void WriteStreamedTextFileAtomic(string filePath, Encoding encoding, Action<StreamWriter> writeAction)
        {
            try
            {
                using var file = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan);
                using var writer = new StreamWriter(file, encoding, 64 * 1024);
                writeAction(writer);
            }
            catch
            {
                try
                {
                    if (File.Exists(filePath))
                    {
                        File.Delete(filePath);
                    }
                }
                catch
                {
                }
                throw;
            }
        }

        private static void WriteFloat(TextWriter writer, float value)
        {
            Span<char> buffer = stackalloc char[64];
            if (value.TryFormat(buffer, out int written, "0.########", CultureInfo.InvariantCulture))
            {
                writer.Write(buffer.Slice(0, written));
            }
            else
            {
                writer.Write(value.ToString("0.########", CultureInfo.InvariantCulture));
            }
        }

        private static void WriteFloat6(TextWriter writer, float value)
        {
            Span<char> buffer = stackalloc char[64];
            if (value.TryFormat(buffer, out int written, "0.######", CultureInfo.InvariantCulture))
            {
                writer.Write(buffer.Slice(0, written));
            }
            else
            {
                writer.Write(value.ToString("0.######", CultureInfo.InvariantCulture));
            }
        }

        private static void WriteVector3ValueLine(TextWriter writer, Vector3 v)
        {
            writer.Write("        value: {x: ");
            WriteFloat(writer, v.X);
            writer.Write(", y: ");
            WriteFloat(writer, v.Y);
            writer.Write(", z: ");
            WriteFloat(writer, v.Z);
            writer.WriteLine("}");
        }

        private static void WriteQuaternionValueLine(TextWriter writer, Quaternion q)
        {
            writer.Write("        value: {x: ");
            WriteFloat(writer, q.X);
            writer.Write(", y: ");
            WriteFloat(writer, q.Y);
            writer.Write(", z: ");
            WriteFloat(writer, q.Z);
            writer.Write(", w: ");
            WriteFloat(writer, q.W);
            writer.WriteLine("}");
        }

        private static void WriteUnityAnimationClip(TextWriter writer, AnimationClip clip, Dictionary<uint, string> bonePathHash, Dictionary<uint, string> morphChannelNames)
        {
            writer.WriteLine("%YAML 1.1");
            writer.WriteLine("%TAG !u! tag:unity3d.com,2011:");
            writer.WriteLine("--- !u!74 &7400000");
            writer.WriteLine("AnimationClip:");
            writer.WriteLine("  m_ObjectHideFlags: 0");
            writer.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
            writer.WriteLine("  m_PrefabInstance: {fileID: 0}");
            writer.WriteLine("  m_PrefabAsset: {fileID: 0}");
            writer.Write("  m_Name: ");
            writer.WriteLine(YamlString(clip.m_Name));
            writer.WriteLine("  serializedVersion: 6");
            writer.WriteLine(clip.m_Legacy ? "  m_Legacy: 1" : "  m_Legacy: 0");
            writer.WriteLine(clip.m_Compressed ? "  m_Compressed: 1" : "  m_Compressed: 0");
            writer.WriteLine(clip.m_UseHighQualityCurve ? "  m_UseHighQualityCurve: 1" : "  m_UseHighQualityCurve: 0");

            var posCurves = new List<CustomCurve<Vector3>>();
            var rotCurves = new List<CustomCurve<Quaternion>>();
            var eulerCurves = new List<CustomCurve<Vector3>>();
            var scaleCurves = new List<CustomCurve<Vector3>>();
            var floatCurves = new List<CustomCurve<float>>();

            if (clip.m_PositionCurves != null)
            {
                foreach (var c in clip.m_PositionCurves)
                {
                    var curve = new CustomCurve<Vector3> { Path = c.path, Keyframes = new List<CustomKeyframe<Vector3>>(c.curve.m_Curve.Length) };
                    foreach (var k in c.curve.m_Curve)
                    {
                        curve.Keyframes.Add(new CustomKeyframe<Vector3>(k.time, k.value));
                    }
                    posCurves.Add(curve);
                }
            }

            if (clip.m_RotationCurves != null)
            {
                foreach (var c in clip.m_RotationCurves)
                {
                    var curve = new CustomCurve<Quaternion> { Path = c.path, Keyframes = new List<CustomKeyframe<Quaternion>>(c.curve.m_Curve.Length) };
                    foreach (var k in c.curve.m_Curve)
                    {
                        curve.Keyframes.Add(new CustomKeyframe<Quaternion>(k.time, k.value));
                    }
                    rotCurves.Add(curve);
                }
            }

            if (clip.m_CompressedRotationCurves != null)
            {
                foreach (var crc in clip.m_CompressedRotationCurves)
                {
                    var curve = new CustomCurve<Quaternion> { Path = crc.m_Path, Keyframes = new List<CustomKeyframe<Quaternion>>((int)crc.m_Times.m_NumItems) };
                    var numKeys = crc.m_Times.m_NumItems;
                    var timeData = crc.m_Times.UnpackInts();
                    var quats = crc.m_Values.UnpackQuats();
                    int t = 0;
                    for (int i = 0; i < numKeys; i++)
                    {
                        t += timeData[i];
                        float time = t * 0.01f;
                        curve.Keyframes.Add(new CustomKeyframe<Quaternion>(time, quats[i]));
                    }
                    rotCurves.Add(curve);
                }
            }

            if (clip.m_EulerCurves != null)
            {
                foreach (var c in clip.m_EulerCurves)
                {
                    var curve = new CustomCurve<Vector3> { Path = c.path, Keyframes = new List<CustomKeyframe<Vector3>>(c.curve.m_Curve.Length) };
                    foreach (var k in c.curve.m_Curve)
                    {
                        curve.Keyframes.Add(new CustomKeyframe<Vector3>(k.time, k.value));
                    }
                    eulerCurves.Add(curve);
                }
            }

            if (clip.m_ScaleCurves != null)
            {
                foreach (var c in clip.m_ScaleCurves)
                {
                    var curve = new CustomCurve<Vector3> { Path = c.path, Keyframes = new List<CustomKeyframe<Vector3>>(c.curve.m_Curve.Length) };
                    foreach (var k in c.curve.m_Curve)
                    {
                        curve.Keyframes.Add(new CustomKeyframe<Vector3>(k.time, k.value));
                    }
                    scaleCurves.Add(curve);
                }
            }

            if (clip.m_FloatCurves != null)
            {
                foreach (var c in clip.m_FloatCurves)
                {
                    var curve = new CustomCurve<float>
                    {
                        Path = c.path,
                        Attribute = c.attribute,
                        ClassId = c.classID != 0 ? c.classID : ClassIDType.SkinnedMeshRenderer,
                        Keyframes = new List<CustomKeyframe<float>>(c.curve.m_Curve.Length)
                    };
                    foreach (var k in c.curve.m_Curve)
                    {
                        curve.Keyframes.Add(new CustomKeyframe<float>(k.time, k.value, k.inSlope, k.outSlope));
                    }
                    floatCurves.Add(curve);
                }
            }

            bool hasGenericRootTransform = clip.m_HasGenericRootTransform;
            bool hasMotionFloatCurves = clip.m_HasMotionFloatCurves;

            if (clip.m_MuscleClip != null && clip.m_MuscleClip.m_Clip != null)
            {
                var m_Clip = clip.m_MuscleClip.m_Clip;
                var m_ClipBindingConstant = clip.m_ClipBindingConstant ?? m_Clip.ConvertValueArrayToGenericBinding();
                var bindingLookup = m_ClipBindingConstant.BuildBindingLookup();
                var bindings = m_ClipBindingConstant.genericBindings;
                bool isLegacy92 = AnimationClipHumanoidSlots.IsLegacy92MuscleClip(clip);
                var curveIndexToHumanoidSlot = AnimationClipHumanoidSlots.BuildCurveIndexToSlotMap(clip.m_MuscleClip);
                var coveredHumanoidSlots = curveIndexToHumanoidSlot.Count > 0 ? new HashSet<int>() : null;

                string GetPath(uint hash)
                {
                    if (hash == 0)
                    {
                        return string.Empty;
                    }
                    if (bonePathHash != null && bonePathHash.TryGetValue(hash, out var p))
                    {
                        return p;
                    }
                    return "unknown_" + hash;
                }

                string GetMorphChannelName(uint hash)
                {
                    if (morphChannelNames != null && morphChannelNames.TryGetValue(hash, out var name))
                    {
                        return name;
                    }
                    return "blendShape.unknown_" + hash;
                }

                var trackDict = new Dictionary<string, (List<CustomKeyframe<Vector3>> pos, List<CustomKeyframe<Quaternion>> rot, List<CustomKeyframe<Vector3>> euler, List<CustomKeyframe<Vector3>> scale, Dictionary<(ClassIDType ClassId, byte CustomType, uint BindingAttr, string Attribute), CustomCurve<float>> floats)>();

                (List<CustomKeyframe<Vector3>> pos, List<CustomKeyframe<Quaternion>> rot, List<CustomKeyframe<Vector3>> euler, List<CustomKeyframe<Vector3>> scale, Dictionary<(ClassIDType ClassId, byte CustomType, uint BindingAttr, string Attribute), CustomCurve<float>> floats) GetTrack(string path)
                {
                    if (!trackDict.TryGetValue(path, out var t))
                    {
                        t = (new List<CustomKeyframe<Vector3>>(), new List<CustomKeyframe<Quaternion>>(), new List<CustomKeyframe<Vector3>>(), new List<CustomKeyframe<Vector3>>(), new Dictionary<(ClassIDType, byte, uint, string), CustomCurve<float>>());
                        trackDict[path] = t;
                    }
                    return t;
                }

                // Cache target keyframe list per binding index lazily on first visit so we preserve exact
                // trackDict insertion order while eliminating millions of per-frame string/dictionary lookups.
                int bindingCount = bindings.Length;
                var cachedV3List = new List<CustomKeyframe<Vector3>>?[bindingCount];
                var cachedQuatList = new List<CustomKeyframe<Quaternion>>?[bindingCount];
                var cachedFloatList = new List<CustomKeyframe<float>>?[bindingCount];

                List<CustomKeyframe<Vector3>> ResolveVector3List(int bIdx, GenericBinding binding)
                {
                    var list = cachedV3List[bIdx];
                    if (list != null)
                    {
                        return list;
                    }

                    var path = GetPath(binding.path);
                    if (string.IsNullOrEmpty(path)) hasGenericRootTransform = true;
                    var track = GetTrack(path);
                    list = binding.attribute switch
                    {
                        1 => track.pos,
                        3 => track.scale,
                        4 => track.euler,
                        _ => track.pos
                    };
                    cachedV3List[bIdx] = list;
                    return list;
                }

                List<CustomKeyframe<Quaternion>> ResolveQuatList(int bIdx, GenericBinding binding)
                {
                    var list = cachedQuatList[bIdx];
                    if (list != null)
                    {
                        return list;
                    }

                    var path = GetPath(binding.path);
                    if (string.IsNullOrEmpty(path)) hasGenericRootTransform = true;
                    var track = GetTrack(path);
                    list = track.rot;
                    cachedQuatList[bIdx] = list;
                    return list;
                }

                List<CustomKeyframe<float>> GetOrCreateFloatCurveKeyframes(
                    string path,
                    string attribute,
                    ClassIDType classId,
                    byte customType,
                    uint bindingAttribute,
                    bool hasExplicitBindingAttr)
                {
                    var track = GetTrack(path);
                    var key = (classId, customType, hasExplicitBindingAttr ? bindingAttribute : 0u, attribute);
                    if (!track.floats.TryGetValue(key, out var curve))
                    {
                        curve = new CustomCurve<float>
                        {
                            Path = path,
                            Attribute = attribute,
                            ClassId = classId,
                            CustomType = customType,
                            BindingAttribute = bindingAttribute,
                            HasExplicitBindingAttribute = hasExplicitBindingAttr
                        };
                        track.floats[key] = curve;
                    }
                    return curve.Keyframes;
                }

                List<CustomKeyframe<float>> ResolveFloatList(int bIdx, GenericBinding binding, int globalCurveIndex)
                {
                    var list = cachedFloatList[bIdx];
                    if (list != null)
                    {
                        return list;
                    }

                    var path = GetPath(binding.path);
                    if (binding.typeID == ClassIDType.GameObject && binding.attribute == 2086281974)
                    {
                        list = GetOrCreateFloatCurveKeyframes(path, "m_IsActive", ClassIDType.GameObject, 0, 2086281974u, true);
                    }
                    else if (binding.typeID == ClassIDType.SkinnedMeshRenderer)
                    {
                        var attr = GetMorphChannelName(binding.attribute);
                        list = GetOrCreateFloatCurveKeyframes(path, attr, ClassIDType.SkinnedMeshRenderer, binding.customType, binding.attribute, true);
                    }
                    else if (binding.typeID == ClassIDType.Animator)
                    {
                        string attrName;
                        byte customType = binding.customType;
                        uint bindingAttr = binding.attribute;
                        int humanoidSlot = -1;

                        if (binding.customType == 8)
                        {
                            humanoidSlot = unchecked((int)binding.attribute);
                            attrName = AnimationClipHumanoidSlots.TryGetSlotAttributeName(humanoidSlot, isLegacy92, out var slotName)
                                ? slotName
                                : $"muscle_{binding.attribute}";
                        }
                        else if (curveIndexToHumanoidSlot.TryGetValue(globalCurveIndex, out int mappedSlot)
                            && AnimationClipHumanoidSlots.TryGetSlotAttributeName(mappedSlot, isLegacy92, out var mappedName))
                        {
                            humanoidSlot = mappedSlot;
                            attrName = mappedName;
                            customType = 8;
                            bindingAttr = (uint)mappedSlot;
                        }
                        else if (AnimationClipHumanoidSlots.TryGetSlotFromAttributeCrc(binding.attribute, isLegacy92, out int crcSlot, out var crcName))
                        {
                            humanoidSlot = crcSlot;
                            attrName = crcName;
                            customType = 8;
                            bindingAttr = (uint)crcSlot;
                        }
                        else
                        {
                            attrName = $"animator_{binding.attribute}";
                        }

                        if (humanoidSlot >= 0)
                        {
                            coveredHumanoidSlots?.Add(humanoidSlot);
                            if (humanoidSlot < AnimationClipHumanoidSlots.RootSlotOffset)
                            {
                                hasMotionFloatCurves = true;
                            }
                        }

                        list = GetOrCreateFloatCurveKeyframes(path, attrName, ClassIDType.Animator, customType, bindingAttr, true);
                    }
                    else
                    {
                        var attr = GetMorphChannelName(binding.attribute);
                        list = GetOrCreateFloatCurveKeyframes(path, attr, binding.typeID, binding.customType, binding.attribute, true);
                    }

                    cachedFloatList[bIdx] = list;
                    return list;
                }

                void AddCurveData(int index, float time, float[] data, int offset, ref int curveIndex)
                {
                    int bIdx = bindingLookup.FindBindingIndex(index);
                    if (bIdx < 0)
                    {
                        curveIndex++;
                        return;
                    }

                    var binding = bindings[bIdx];
                    if (binding.typeID == ClassIDType.Transform)
                    {
                        switch (binding.attribute)
                        {
                            case 1:
                            case 3:
                            case 4:
                            {
                                var list = ResolveVector3List(bIdx, binding);
                                if ((uint)(curveIndex + 2 + offset) < (uint)data.Length)
                                {
                                    list.Add(new CustomKeyframe<Vector3>(
                                        time,
                                        new Vector3(
                                            data[curveIndex + offset],
                                            data[curveIndex + 1 + offset],
                                            data[curveIndex + 2 + offset])));
                                }
                                curveIndex += 3;
                                break;
                            }
                            case 2:
                            {
                                var list = ResolveQuatList(bIdx, binding);
                                if ((uint)(curveIndex + 3 + offset) < (uint)data.Length)
                                {
                                    list.Add(new CustomKeyframe<Quaternion>(
                                        time,
                                        new Quaternion(
                                            data[curveIndex + offset],
                                            data[curveIndex + 1 + offset],
                                            data[curveIndex + 2 + offset],
                                            data[curveIndex + 3 + offset])));
                                }
                                curveIndex += 4;
                                break;
                            }
                            default:
                                _ = GetTrack(GetPath(binding.path));
                                curveIndex++;
                                break;
                        }
                    }
                    else if (binding.typeID == ClassIDType.SkinnedMeshRenderer || binding.typeID == ClassIDType.Animator)
                    {
                        var list = ResolveFloatList(bIdx, binding, index);
                        int valIdx = curveIndex++ + offset;
                        if ((uint)valIdx < (uint)data.Length)
                        {
                            list.Add(new CustomKeyframe<float>(time, data[valIdx]));
                        }
                    }
                    else if (binding.typeID == ClassIDType.GameObject && binding.attribute == 2086281974)
                    {
                        var list = ResolveFloatList(bIdx, binding, index);
                        int valIdx = curveIndex++ + offset;
                        if ((uint)valIdx < (uint)data.Length)
                        {
                            list.Add(new CustomKeyframe<float>(time, data[valIdx] >= 0.5f ? 1f : 0f));
                        }
                    }
                    else
                    {
                        curveIndex++;
                    }
                }

                // Direct zero-copy streaming decode of StreamedClip.data (skips sentinel frame 0 and final frameCount-1)
                if (m_Clip.m_StreamedClip != null
                    && m_Clip.m_StreamedClip.TryValidateFrameLayout(out int frameCount)
                    && frameCount >= 3)
                {
                    var raw = m_Clip.m_StreamedClip.data;
                    Dictionary<int, (float Time, float C0, float C1, float OutSlope, float Value)>? prevFloatStreamKeys = null;
                    int pos = 0;
                    // Skip frame 0 sentinel
                    m_Clip.m_StreamedClip.TryReadNextFrame(ref pos, out _);
                    for (int frameIndex = 1; frameIndex < frameCount - 1; frameIndex++)
                    {
                        m_Clip.m_StreamedClip.TryReadNextFrame(ref pos, out var header);
                        float time = header.Time;
                        int keyOffset = header.KeyOffset;
                        int numKeys = header.KeyCount;
                        for (int k = 0; k < numKeys;)
                        {
                            int slotIndex = unchecked((int)raw[keyOffset + k * 5]);
                            int bIdx = bindingLookup.FindBindingIndex(slotIndex);
                            if (bIdx < 0)
                            {
                                k++;
                                continue;
                            }

                            var binding = bindings[bIdx];
                            if (binding.typeID == ClassIDType.Transform)
                            {
                                switch (binding.attribute)
                                {
                                    case 1:
                                    case 3:
                                    case 4:
                                    {
                                        var list = ResolveVector3List(bIdx, binding);
                                        if (k + 2 < numKeys)
                                        {
                                            list.Add(new CustomKeyframe<Vector3>(
                                                time,
                                                new Vector3(
                                                    BitConverter.UInt32BitsToSingle(raw[keyOffset + k * 5 + 4]),
                                                    BitConverter.UInt32BitsToSingle(raw[keyOffset + (k + 1) * 5 + 4]),
                                                    BitConverter.UInt32BitsToSingle(raw[keyOffset + (k + 2) * 5 + 4]))));
                                        }
                                        k += 3;
                                        break;
                                    }
                                    case 2:
                                    {
                                        var list = ResolveQuatList(bIdx, binding);
                                        if (k + 3 < numKeys)
                                        {
                                            list.Add(new CustomKeyframe<Quaternion>(
                                                time,
                                                new Quaternion(
                                                    BitConverter.UInt32BitsToSingle(raw[keyOffset + k * 5 + 4]),
                                                    BitConverter.UInt32BitsToSingle(raw[keyOffset + (k + 1) * 5 + 4]),
                                                    BitConverter.UInt32BitsToSingle(raw[keyOffset + (k + 2) * 5 + 4]),
                                                    BitConverter.UInt32BitsToSingle(raw[keyOffset + (k + 3) * 5 + 4]))));
                                        }
                                        k += 4;
                                        break;
                                    }
                                    default:
                                        _ = GetTrack(GetPath(binding.path));
                                        k++;
                                        break;
                                }
                            }
                            else if (binding.typeID == ClassIDType.SkinnedMeshRenderer || binding.typeID == ClassIDType.Animator)
                            {
                                var list = ResolveFloatList(bIdx, binding, slotIndex);
                                float c0 = BitConverter.UInt32BitsToSingle(raw[keyOffset + k * 5 + 1]);
                                float c1 = BitConverter.UInt32BitsToSingle(raw[keyOffset + k * 5 + 2]);
                                float outSlope = BitConverter.UInt32BitsToSingle(raw[keyOffset + k * 5 + 3]);
                                float val = BitConverter.UInt32BitsToSingle(raw[keyOffset + k * 5 + 4]);
                                float inSlope = 0f;
                                if (binding.typeID == ClassIDType.Animator)
                                {
                                    prevFloatStreamKeys ??= new Dictionary<int, (float, float, float, float, float)>();
                                    if (prevFloatStreamKeys.TryGetValue(slotIndex, out var prev))
                                    {
                                        float calc = StreamedClip.CalculateNextInSlope(prev.C0, prev.C1, prev.OutSlope, prev.Value, time - prev.Time, val);
                                        inSlope = float.IsNaN(calc) ? 0f : calc;
                                    }
                                    prevFloatStreamKeys[slotIndex] = (time, c0, c1, float.IsNaN(outSlope) ? 0f : outSlope, val);
                                    if (float.IsNaN(outSlope)) outSlope = 0f;
                                    list.Add(new CustomKeyframe<float>(time, val, inSlope, outSlope));
                                }
                                else
                                {
                                    list.Add(new CustomKeyframe<float>(time, val));
                                }
                                k++;
                            }
                            else if (binding.typeID == ClassIDType.GameObject && binding.attribute == 2086281974)
                            {
                                var list = ResolveFloatList(bIdx, binding, slotIndex);
                                float val = BitConverter.UInt32BitsToSingle(raw[keyOffset + k * 5 + 4]);
                                list.Add(new CustomKeyframe<float>(time, val >= 0.5f ? 1f : 0f));
                                k++;
                            }
                            else
                            {
                                k++;
                            }
                        }
                    }
                }

                if (m_Clip.m_DenseClip != null && m_Clip.m_DenseClip.m_FrameCount > 0 && m_Clip.m_DenseClip.m_CurveCount > 0)
                {
                    var m_DenseClip = m_Clip.m_DenseClip;
                    var streamCount = m_Clip.m_StreamedClip?.curveCount ?? 0;
                    float denseRate = m_DenseClip.m_SampleRate > 0f && float.IsFinite(m_DenseClip.m_SampleRate)
                        ? m_DenseClip.m_SampleRate
                        : (clip.m_SampleRate > 0f && float.IsFinite(clip.m_SampleRate) ? clip.m_SampleRate : 30f);
                    for (int frameIndex = 0; frameIndex < m_DenseClip.m_FrameCount; frameIndex++)
                    {
                        var time = m_DenseClip.m_BeginTime + frameIndex / denseRate;
                        var frameOffset = frameIndex * m_DenseClip.m_CurveCount;
                        for (int curveIndex = 0; curveIndex < m_DenseClip.m_CurveCount;)
                        {
                            var index = streamCount + curveIndex;
                            AddCurveData((int)index, time, m_DenseClip.m_SampleArray, (int)frameOffset, ref curveIndex);
                        }
                    }
                }

                if (m_Clip.m_ConstantClip?.data != null && m_Clip.m_ConstantClip.data.Length > 0)
                {
                    var m_ConstantClip = m_Clip.m_ConstantClip;
                    var denseCount = m_Clip.m_DenseClip?.m_CurveCount ?? 0;
                    var streamCount = m_Clip.m_StreamedClip?.curveCount ?? 0;
                    float constStartTime = clip.m_MuscleClip != null && float.IsFinite(clip.m_MuscleClip.m_StartTime) && clip.m_MuscleClip.m_StartTime > 0f
                        ? clip.m_MuscleClip.m_StartTime
                        : 0f;
                    float constStopTime = clip.m_MuscleClip != null && float.IsFinite(clip.m_MuscleClip.m_StopTime) && clip.m_MuscleClip.m_StopTime > constStartTime
                        ? clip.m_MuscleClip.m_StopTime
                        : constStartTime;
                    int passes = constStopTime > constStartTime + 1e-6f ? 2 : 1;
                    for (int i = 0; i < passes; i++)
                    {
                        float time2 = i == 0 ? constStartTime : constStopTime;
                        for (int curveIndex = 0; curveIndex < m_ConstantClip.data.Length;)
                        {
                            var index = streamCount + denseCount + curveIndex;
                            AddCurveData((int)index, time2, m_ConstantClip.data, 0, ref curveIndex);
                        }
                    }
                }

                // Fallback for Humanoid clips whose m_IndexArray carries active muscle/root/motion/goal/TDoF slots
                // not present in m_ClipBindingConstant.genericBindings (e.g. stripped or synthetic Humanoid clips).
                if (clip.m_MuscleClip?.m_IndexArray is { Length: > 0 } idxArr)
                {
                    Dictionary<int, List<int>>? uncoveredByCurveIndex = null;
                    for (int slot = 0; slot < idxArr.Length; slot++)
                    {
                        int cIdx = idxArr[slot];
                        if (cIdx < 0 || (coveredHumanoidSlots != null && coveredHumanoidSlots.Contains(slot)))
                        {
                            continue;
                        }
                        if (!AnimationClipHumanoidSlots.TryGetSlotAttributeName(slot, isLegacy92, out _))
                        {
                            continue;
                        }
                        uncoveredByCurveIndex ??= new Dictionary<int, List<int>>();
                        if (!uncoveredByCurveIndex.TryGetValue(cIdx, out var slotList))
                        {
                            slotList = new List<int>(1);
                            uncoveredByCurveIndex[cIdx] = slotList;
                        }
                        slotList.Add(slot);
                    }

                    if (uncoveredByCurveIndex != null && uncoveredByCurveIndex.Count > 0)
                    {
                        var orphanLists = new Dictionary<int, List<CustomKeyframe<float>>>(uncoveredByCurveIndex.Count);
                        List<CustomKeyframe<float>> GetOrphanSlotList(int slot)
                        {
                            if (!orphanLists.TryGetValue(slot, out var list))
                            {
                                AnimationClipHumanoidSlots.TryGetSlotAttributeName(slot, isLegacy92, out var attrName);
                                if (slot < AnimationClipHumanoidSlots.RootSlotOffset) hasMotionFloatCurves = true;
                                list = GetOrCreateFloatCurveKeyframes(string.Empty, attrName, ClassIDType.Animator, 8, (uint)slot, true);
                                orphanLists[slot] = list;
                            }
                            return list;
                        }

                        uint streamCountU = m_Clip.m_StreamedClip?.curveCount ?? 0;
                        uint denseCountU = m_Clip.m_DenseClip?.m_CurveCount ?? 0;

                        if (m_Clip.m_StreamedClip != null
                            && streamCountU > 0
                            && m_Clip.m_StreamedClip.TryValidateFrameLayout(out int orphanFrameCount)
                            && orphanFrameCount >= 3)
                        {
                            var raw = m_Clip.m_StreamedClip.data;
                            var prevOrphan = new Dictionary<int, (float Time, float C0, float C1, float OutSlope, float Value)>();
                            int pos = 0;
                            m_Clip.m_StreamedClip.TryReadNextFrame(ref pos, out _);
                            for (int f = 1; f < orphanFrameCount - 1; f++)
                            {
                                m_Clip.m_StreamedClip.TryReadNextFrame(ref pos, out var header);
                                float t = header.Time < 0f ? 0f : header.Time;
                                int keyOff = header.KeyOffset;
                                for (int k = 0; k < header.KeyCount; k++)
                                {
                                    int cIdx = unchecked((int)raw[keyOff + k * 5]);
                                    if (!uncoveredByCurveIndex.TryGetValue(cIdx, out var targetSlots))
                                    {
                                        continue;
                                    }
                                    float c0 = BitConverter.UInt32BitsToSingle(raw[keyOff + k * 5 + 1]);
                                    float c1 = BitConverter.UInt32BitsToSingle(raw[keyOff + k * 5 + 2]);
                                    float outSlope = BitConverter.UInt32BitsToSingle(raw[keyOff + k * 5 + 3]);
                                    float val = BitConverter.UInt32BitsToSingle(raw[keyOff + k * 5 + 4]);
                                    if (!float.IsFinite(val)) continue;
                                    float inSlope = 0f;
                                    if (prevOrphan.TryGetValue(cIdx, out var prev))
                                    {
                                        float calc = StreamedClip.CalculateNextInSlope(prev.C0, prev.C1, prev.OutSlope, prev.Value, t - prev.Time, val);
                                        inSlope = float.IsNaN(calc) ? 0f : calc;
                                    }
                                    if (float.IsNaN(outSlope)) outSlope = 0f;
                                    prevOrphan[cIdx] = (t, c0, c1, outSlope, val);
                                    for (int s = 0; s < targetSlots.Count; s++)
                                    {
                                        GetOrphanSlotList(targetSlots[s]).Add(new CustomKeyframe<float>(t, val, inSlope, outSlope));
                                    }
                                }
                            }
                        }

                        if (m_Clip.m_DenseClip != null && m_Clip.m_DenseClip.m_FrameCount > 0 && denseCountU > 0 && m_Clip.m_DenseClip.m_SampleArray != null)
                        {
                            var dc = m_Clip.m_DenseClip;
                            float denseRate = dc.m_SampleRate > 0f && float.IsFinite(dc.m_SampleRate)
                                ? dc.m_SampleRate
                                : (clip.m_SampleRate > 0f && float.IsFinite(clip.m_SampleRate) ? clip.m_SampleRate : 30f);
                            foreach (var kv in uncoveredByCurveIndex)
                            {
                                if (kv.Key < streamCountU || kv.Key >= streamCountU + denseCountU) continue;
                                int denseLocal = (int)(kv.Key - streamCountU);
                                for (int f = 0; f < dc.m_FrameCount; f++)
                                {
                                    float t = dc.m_BeginTime + f / denseRate;
                                    if (t < 0f) t = 0f;
                                    int sampleIdx = f * (int)denseCountU + denseLocal;
                                    if ((uint)sampleIdx >= (uint)dc.m_SampleArray.Length) continue;
                                    float val = dc.m_SampleArray[sampleIdx];
                                    for (int s = 0; s < kv.Value.Count; s++)
                                    {
                                        GetOrphanSlotList(kv.Value[s]).Add(new CustomKeyframe<float>(t, val));
                                    }
                                }
                            }
                        }

                        if (m_Clip.m_ConstantClip?.data != null && m_Clip.m_ConstantClip.data.Length > 0)
                        {
                            var constData = m_Clip.m_ConstantClip.data;
                            float startT = float.IsFinite(clip.m_MuscleClip.m_StartTime) && clip.m_MuscleClip.m_StartTime > 0f ? clip.m_MuscleClip.m_StartTime : 0f;
                            float stopT = float.IsFinite(clip.m_MuscleClip.m_StopTime) && clip.m_MuscleClip.m_StopTime > startT ? clip.m_MuscleClip.m_StopTime : startT;
                            int passes = stopT > startT + 1e-6f ? 2 : 1;
                            foreach (var kv in uncoveredByCurveIndex)
                            {
                                int constIdx = (int)(kv.Key - (streamCountU + denseCountU));
                                if ((uint)constIdx >= (uint)constData.Length) continue;
                                float val = constData[constIdx];
                                for (int p = 0; p < passes; p++)
                                {
                                    float t = p == 0 ? startT : stopT;
                                    for (int s = 0; s < kv.Value.Count; s++)
                                    {
                                        GetOrphanSlotList(kv.Value[s]).Add(new CustomKeyframe<float>(t, val));
                                    }
                                }
                            }
                        }
                    }
                }

                foreach (var kvp in trackDict)
                {
                    var path = kvp.Key;
                    var track = kvp.Value;

                    if (track.pos.Count > 0)
                    {
                        posCurves.Add(new CustomCurve<Vector3> { Path = path, Keyframes = track.pos });
                    }
                    if (track.rot.Count > 0)
                    {
                        rotCurves.Add(new CustomCurve<Quaternion> { Path = path, Keyframes = track.rot });
                    }
                    if (track.euler.Count > 0)
                    {
                        eulerCurves.Add(new CustomCurve<Vector3> { Path = path, Keyframes = track.euler });
                    }
                    if (track.scale.Count > 0)
                    {
                        scaleCurves.Add(new CustomCurve<Vector3> { Path = path, Keyframes = track.scale });
                    }
                    foreach (var fCurve in track.floats.Values)
                    {
                        if (fCurve.Keyframes.Count > 0)
                        {
                            floatCurves.Add(fCurve);
                        }
                    }
                }

                trackDict.Clear();
            }

            if (rotCurves.Count == 0)
            {
                writer.WriteLine("  m_RotationCurves: []");
            }
            else
            {
                writer.WriteLine("  m_RotationCurves:");
                for (int cIdx = 0; cIdx < rotCurves.Count; cIdx++)
                {
                    var c = rotCurves[cIdx];
                    writer.WriteLine("  - curve:");
                    writer.WriteLine("      serializedVersion: 2");
                    writer.WriteLine("      m_Curve:");
                    var kfs = c.Keyframes;
                    for (int kIdx = 0; kIdx < kfs.Count; kIdx++)
                    {
                        var k = kfs[kIdx];
                        writer.WriteLine("      - serializedVersion: 3");
                        writer.Write("        time: ");
                        WriteFloat(writer, k.Time);
                        writer.WriteLine();
                        WriteQuaternionValueLine(writer, k.Value);
                        writer.WriteLine("        inSlope: {x: 0, y: 0, z: 0, w: 0}");
                        writer.WriteLine("        outSlope: {x: 0, y: 0, z: 0, w: 0}");
                        writer.WriteLine("        tangentMode: 0");
                        writer.WriteLine("        weightedMode: 0");
                        writer.WriteLine("        inWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334, w: 0.33333334}");
                        writer.WriteLine("        outWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334, w: 0.33333334}");
                    }
                    writer.WriteLine("      m_PreInfinity: 2");
                    writer.WriteLine("      m_PostInfinity: 2");
                    writer.WriteLine("      m_RotationOrder: 4");
                    writer.Write("    path: ");
                    writer.WriteLine(YamlString(c.Path));
                    // Release keyframe buffer once streamed; genericBindings only needs c.Path
                    c.Keyframes = new List<CustomKeyframe<Quaternion>>(0);
                }
            }

            writer.WriteLine("  m_CompressedRotationCurves: []");

            if (eulerCurves.Count == 0)
            {
                writer.WriteLine("  m_EulerCurves: []");
            }
            else
            {
                writer.WriteLine("  m_EulerCurves:");
                for (int cIdx = 0; cIdx < eulerCurves.Count; cIdx++)
                {
                    var c = eulerCurves[cIdx];
                    writer.WriteLine("  - curve:");
                    writer.WriteLine("      serializedVersion: 2");
                    writer.WriteLine("      m_Curve:");
                    var kfs = c.Keyframes;
                    for (int kIdx = 0; kIdx < kfs.Count; kIdx++)
                    {
                        var k = kfs[kIdx];
                        writer.WriteLine("      - serializedVersion: 3");
                        writer.Write("        time: ");
                        WriteFloat(writer, k.Time);
                        writer.WriteLine();
                        WriteVector3ValueLine(writer, k.Value);
                        writer.WriteLine("        inSlope: {x: 0, y: 0, z: 0}");
                        writer.WriteLine("        outSlope: {x: 0, y: 0, z: 0}");
                        writer.WriteLine("        tangentMode: 0");
                        writer.WriteLine("        weightedMode: 0");
                        writer.WriteLine("        inWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334}");
                        writer.WriteLine("        outWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334}");
                    }
                    writer.WriteLine("      m_PreInfinity: 2");
                    writer.WriteLine("      m_PostInfinity: 2");
                    writer.WriteLine("      m_RotationOrder: 4");
                    writer.Write("    path: ");
                    writer.WriteLine(YamlString(c.Path));
                    c.Keyframes = new List<CustomKeyframe<Vector3>>(0);
                }
            }

            if (posCurves.Count == 0)
            {
                writer.WriteLine("  m_PositionCurves: []");
            }
            else
            {
                writer.WriteLine("  m_PositionCurves:");
                for (int cIdx = 0; cIdx < posCurves.Count; cIdx++)
                {
                    var c = posCurves[cIdx];
                    writer.WriteLine("  - curve:");
                    writer.WriteLine("      serializedVersion: 2");
                    writer.WriteLine("      m_Curve:");
                    var kfs = c.Keyframes;
                    for (int kIdx = 0; kIdx < kfs.Count; kIdx++)
                    {
                        var k = kfs[kIdx];
                        writer.WriteLine("      - serializedVersion: 3");
                        writer.Write("        time: ");
                        WriteFloat(writer, k.Time);
                        writer.WriteLine();
                        WriteVector3ValueLine(writer, k.Value);
                        writer.WriteLine("        inSlope: {x: 0, y: 0, z: 0}");
                        writer.WriteLine("        outSlope: {x: 0, y: 0, z: 0}");
                        writer.WriteLine("        tangentMode: 0");
                        writer.WriteLine("        weightedMode: 0");
                        writer.WriteLine("        inWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334}");
                        writer.WriteLine("        outWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334}");
                    }
                    writer.WriteLine("      m_PreInfinity: 2");
                    writer.WriteLine("      m_PostInfinity: 2");
                    writer.WriteLine("      m_RotationOrder: 4");
                    writer.Write("    path: ");
                    writer.WriteLine(YamlString(c.Path));
                    c.Keyframes = new List<CustomKeyframe<Vector3>>(0);
                }
            }

            if (scaleCurves.Count == 0)
            {
                writer.WriteLine("  m_ScaleCurves: []");
            }
            else
            {
                writer.WriteLine("  m_ScaleCurves:");
                for (int cIdx = 0; cIdx < scaleCurves.Count; cIdx++)
                {
                    var c = scaleCurves[cIdx];
                    writer.WriteLine("  - curve:");
                    writer.WriteLine("      serializedVersion: 2");
                    writer.WriteLine("      m_Curve:");
                    var kfs = c.Keyframes;
                    for (int kIdx = 0; kIdx < kfs.Count; kIdx++)
                    {
                        var k = kfs[kIdx];
                        writer.WriteLine("      - serializedVersion: 3");
                        writer.Write("        time: ");
                        WriteFloat(writer, k.Time);
                        writer.WriteLine();
                        WriteVector3ValueLine(writer, k.Value);
                        writer.WriteLine("        inSlope: {x: 0, y: 0, z: 0}");
                        writer.WriteLine("        outSlope: {x: 0, y: 0, z: 0}");
                        writer.WriteLine("        tangentMode: 0");
                        writer.WriteLine("        weightedMode: 0");
                        writer.WriteLine("        inWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334}");
                        writer.WriteLine("        outWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334}");
                    }
                    writer.WriteLine("      m_PreInfinity: 2");
                    writer.WriteLine("      m_PostInfinity: 2");
                    writer.WriteLine("      m_RotationOrder: 4");
                    writer.Write("    path: ");
                    writer.WriteLine(YamlString(c.Path));
                    c.Keyframes = new List<CustomKeyframe<Vector3>>(0);
                }
            }

            if (floatCurves.Count == 0)
            {
                writer.WriteLine("  m_FloatCurves: []");
            }
            else
            {
                writer.WriteLine("  m_FloatCurves:");
                for (int cIdx = 0; cIdx < floatCurves.Count; cIdx++)
                {
                    var c = floatCurves[cIdx];
                    writer.WriteLine("  - curve:");
                    writer.WriteLine("      serializedVersion: 2");
                    writer.WriteLine("      m_Curve:");
                    var kfs = c.Keyframes;
                    for (int kIdx = 0; kIdx < kfs.Count; kIdx++)
                    {
                        var k = kfs[kIdx];
                        writer.WriteLine("      - serializedVersion: 3");
                        writer.Write("        time: ");
                        WriteFloat(writer, k.Time);
                        writer.WriteLine();
                        writer.Write("        value: ");
                        WriteFloat(writer, k.Value);
                        writer.WriteLine();
                        writer.Write("        inSlope: ");
                        WriteFloat(writer, float.IsFinite(k.InSlope) ? k.InSlope : 0f);
                        writer.WriteLine();
                        writer.Write("        outSlope: ");
                        WriteFloat(writer, float.IsFinite(k.OutSlope) ? k.OutSlope : 0f);
                        writer.WriteLine();
                        writer.WriteLine("        tangentMode: 0");
                        writer.WriteLine("        weightedMode: 0");
                        writer.WriteLine("        inWeight: 0.33333334");
                        writer.WriteLine("        outWeight: 0.33333334");
                    }
                    writer.WriteLine("      m_PreInfinity: 2");
                    writer.WriteLine("      m_PostInfinity: 2");
                    writer.WriteLine("      m_RotationOrder: 4");
                    writer.Write("    attribute: ");
                    writer.WriteLine(YamlString(c.Attribute));
                    writer.Write("    path: ");
                    writer.WriteLine(YamlString(c.Path));
                    writer.Write("    classID: ");
                    writer.WriteLine((int)c.ClassId);
                    writer.WriteLine("    script: {fileID: 0}");
                    c.Keyframes = new List<CustomKeyframe<float>>(0);
                }
            }

            if (clip.m_PPtrCurves == null || clip.m_PPtrCurves.Length == 0)
            {
                writer.WriteLine("  m_PPtrCurves: []");
            }
            else
            {
                writer.WriteLine("  m_PPtrCurves:");
                foreach (var pptrCurve in clip.m_PPtrCurves)
                {
                    writer.WriteLine("  - serializedVersion: 2");
                    writer.WriteLine("    curve:");
                    if (pptrCurve.curve != null)
                    {
                        foreach (var kf in pptrCurve.curve)
                        {
                            writer.WriteLine("    - serializedVersion: 2");
                            writer.Write("      time: ");
                            WriteFloat(writer, kf.time);
                            writer.WriteLine();

                            string valStr = "{fileID: 0}";
                            if (kf.value != null && !kf.value.IsNull)
                            {
                                if (kf.value.TryGet(out var targetObj))
                                {
                                    var fileID = (int)targetObj.type * 100000;
                                    var targetGuid = GenerateStableGuid(targetObj);
                                    valStr = $"{{fileID: {fileID}, guid: {targetGuid}, type: 3}}";
                                }
                            }
                            writer.Write("      value: ");
                            writer.WriteLine(valStr);
                        }
                    }
                    writer.Write("    attribute: ");
                    writer.WriteLine(pptrCurve.attribute);
                    writer.Write("    path: ");
                    writer.WriteLine(YamlString(pptrCurve.path));
                    writer.Write("    classID: ");
                    writer.WriteLine(pptrCurve.classID);
                    writer.WriteLine("    script: {fileID: 0}");
                }
            }
            if (clip.assetsFile?.header?.m_Version == SerializedFileFormatVersion.SharedTypeTrees)
            {
                writer.WriteLine(clip.m_DiscreteCurves.Length == 0 ? "  m_DiscreteCurves: []" : "  m_DiscreteCurves:");
                foreach (var discrete in clip.m_DiscreteCurves)
                {
                    writer.WriteLine(discrete.Keys.Length == 0 ? "  - curve: []" : "  - curve:");
                    foreach (var key in discrete.Keys)
                    {
                        writer.Write("    - time: ");
                        WriteFloat(writer, key.Time);
                        writer.WriteLine();
                        writer.Write("      value: ");
                        writer.WriteLine(key.Value);
                    }
                    writer.Write("    attribute: ");
                    writer.WriteLine(YamlString(discrete.Attribute));
                    writer.Write("    path: ");
                    writer.WriteLine(YamlString(discrete.Path));
                    writer.Write("    classID: ");
                    writer.WriteLine((int)discrete.ClassId);
                    if (!discrete.Script.IsNull && discrete.Script.TryGet(out var script))
                    {
                        writer.Write("    script: {fileID: 11500000, guid: ");
                        writer.Write(GenerateStableGuid(script));
                        writer.WriteLine(", type: 3}");
                    }
                    else if (!discrete.Script.IsNull)
                        throw new InvalidDataException($"Unresolved script for discrete animation curve '{discrete.Attribute}'.");
                    else
                        writer.WriteLine("    script: {fileID: 0}");
                    writer.Write("    flags: ");
                    writer.WriteLine(discrete.Flags);
                }
            }
            writer.Write("  m_SampleRate: ");
            WriteFloat(writer, clip.m_SampleRate);
            writer.WriteLine();
            writer.Write("  m_WrapMode: ");
            writer.WriteLine(clip.m_WrapMode);

            var boundsCenter = clip.m_Bounds?.m_Center ?? Vector3.Zero;
            var boundsExtent = clip.m_Bounds?.m_Extent ?? Vector3.Zero;
            writer.WriteLine("  m_Bounds:");
            writer.Write("    m_Center: {x: ");
            WriteFloat(writer, boundsCenter.X);
            writer.Write(", y: ");
            WriteFloat(writer, boundsCenter.Y);
            writer.Write(", z: ");
            WriteFloat(writer, boundsCenter.Z);
            writer.WriteLine("}");
            writer.Write("    m_Extent: {x: ");
            WriteFloat(writer, boundsExtent.X);
            writer.Write(", y: ");
            WriteFloat(writer, boundsExtent.Y);
            writer.Write(", z: ");
            WriteFloat(writer, boundsExtent.Z);
            writer.WriteLine("}");

            writer.WriteLine("  m_ClipBindingConstant:");
            var pptrCurvesCount = clip.m_PPtrCurves?.Length ?? 0;
            var totalBindings = posCurves.Count + rotCurves.Count + eulerCurves.Count + scaleCurves.Count + floatCurves.Count + pptrCurvesCount;
            if (totalBindings == 0)
            {
                writer.WriteLine("    genericBindings: []");
            }
            else
            {
                writer.WriteLine("    genericBindings:");
                foreach (var c in posCurves)
                {
                    writer.WriteLine("    - serializedVersion: 2");
                    writer.Write("      path: ");
                    writer.WriteLine(GetCrc(c.Path));
                    writer.WriteLine("      attribute: 1");
                    writer.WriteLine("      script: {fileID: 0}");
                    writer.WriteLine("      typeID: 4");
                    writer.WriteLine("      customType: 0");
                    writer.WriteLine("      isPPtrCurve: 0");
                }
                foreach (var c in rotCurves)
                {
                    writer.WriteLine("    - serializedVersion: 2");
                    writer.Write("      path: ");
                    writer.WriteLine(GetCrc(c.Path));
                    writer.WriteLine("      attribute: 2");
                    writer.WriteLine("      script: {fileID: 0}");
                    writer.WriteLine("      typeID: 4");
                    writer.WriteLine("      customType: 0");
                    writer.WriteLine("      isPPtrCurve: 0");
                }
                foreach (var c in eulerCurves)
                {
                    writer.WriteLine("    - serializedVersion: 2");
                    writer.Write("      path: ");
                    writer.WriteLine(GetCrc(c.Path));
                    writer.WriteLine("      attribute: 4");
                    writer.WriteLine("      script: {fileID: 0}");
                    writer.WriteLine("      typeID: 4");
                    writer.WriteLine("      customType: 4");
                    writer.WriteLine("      isPPtrCurve: 0");
                }
                foreach (var c in scaleCurves)
                {
                    writer.WriteLine("    - serializedVersion: 2");
                    writer.Write("      path: ");
                    writer.WriteLine(GetCrc(c.Path));
                    writer.WriteLine("      attribute: 3");
                    writer.WriteLine("      script: {fileID: 0}");
                    writer.WriteLine("      typeID: 4");
                    writer.WriteLine("      customType: 0");
                    writer.WriteLine("      isPPtrCurve: 0");
                }
                foreach (var c in floatCurves)
                {
                    writer.WriteLine("    - serializedVersion: 2");
                    writer.Write("      path: ");
                    writer.WriteLine(GetCrc(c.Path));
                    writer.Write("      attribute: ");
                    writer.WriteLine(c.HasExplicitBindingAttribute ? c.BindingAttribute : GetCrc(c.Attribute));
                    writer.WriteLine("      script: {fileID: 0}");
                    writer.Write("      typeID: ");
                    writer.WriteLine((int)c.ClassId);
                    writer.Write("      customType: ");
                    writer.WriteLine(c.CustomType);
                    writer.WriteLine("      isPPtrCurve: 0");
                }
                if (clip.m_PPtrCurves != null)
                {
                    foreach (var pptrCurve in clip.m_PPtrCurves)
                    {
                        var pathHash = GetCrc(pptrCurve.path);
                        var attrHash = GetCrc(pptrCurve.attribute);

                        GenericBinding? match = null;
                        if (clip.m_ClipBindingConstant?.genericBindings != null)
                        {
                            match = clip.m_ClipBindingConstant.genericBindings.FirstOrDefault(b => b.path == pathHash && b.isPPtrCurve == 1);
                        }

                        var typeID = match != null ? (int)match.typeID : pptrCurve.classID;
                        var customType = match != null ? match.customType : 0;
                        var attribute = match != null ? match.attribute : attrHash;

                        writer.WriteLine("    - serializedVersion: 2");
                        writer.Write("      path: ");
                        writer.WriteLine(pathHash);
                        writer.Write("      attribute: ");
                        writer.WriteLine(attribute);
                        writer.WriteLine("      script: {fileID: 0}");
                        writer.Write("      typeID: ");
                        writer.WriteLine(typeID);
                        writer.Write("      customType: ");
                        writer.WriteLine(customType);
                        writer.WriteLine("      isPPtrCurve: 1");
                    }
                }
            }
            if (clip.m_ClipBindingConstant?.pptrCurveMapping == null || clip.m_ClipBindingConstant.pptrCurveMapping.Length == 0)
            {
                writer.WriteLine("    pptrCurveMapping: []");
            }
            else
            {
                writer.WriteLine("    pptrCurveMapping:");
                foreach (var pptr in clip.m_ClipBindingConstant.pptrCurveMapping)
                {
                    string valStr = "{fileID: 0}";
                    if (pptr != null && !pptr.IsNull)
                    {
                        if (pptr.TryGet(out var targetObj))
                        {
                            var fileID = (int)targetObj.type * 100000;
                            var targetGuid = GenerateStableGuid(targetObj);
                            valStr = $"{{fileID: {fileID}, guid: {targetGuid}, type: 3}}";
                        }
                    }
                    writer.Write("    - ");
                    writer.WriteLine(valStr);
                }
            }

            var startTime = clip.m_MuscleClip?.m_StartTime ?? 0f;
            var stopTime = clip.m_MuscleClip?.m_StopTime ?? 0f;
            var orientationOffset = clip.m_MuscleClip?.m_OrientationOffsetY ?? 0f;
            var level = clip.m_MuscleClip?.m_Level ?? 0f;
            var cycleOffset = clip.m_MuscleClip?.m_CycleOffset ?? 0f;
            var loopTime = clip.m_MuscleClip != null && clip.m_MuscleClip.m_LoopTime ? 1 : 0;
            var loopBlend = clip.m_MuscleClip != null && clip.m_MuscleClip.m_LoopBlend ? 1 : 0;
            var loopBlendOri = clip.m_MuscleClip != null && clip.m_MuscleClip.m_LoopBlendOrientation ? 1 : 0;
            var loopBlendPosY = clip.m_MuscleClip != null && clip.m_MuscleClip.m_LoopBlendPositionY ? 1 : 0;
            var loopBlendPosXZ = clip.m_MuscleClip != null && clip.m_MuscleClip.m_LoopBlendPositionXZ ? 1 : 0;
            var keepOri = clip.m_MuscleClip != null && clip.m_MuscleClip.m_KeepOriginalOrientation ? 1 : 0;
            var keepPosY = clip.m_MuscleClip != null && clip.m_MuscleClip.m_KeepOriginalPositionY ? 1 : 0;
            var keepPosXZ = clip.m_MuscleClip != null && clip.m_MuscleClip.m_KeepOriginalPositionXZ ? 1 : 0;
            var heightFromFeet = clip.m_MuscleClip != null && clip.m_MuscleClip.m_HeightFromFeet ? 1 : 0;
            var mirror = clip.m_MuscleClip != null && clip.m_MuscleClip.m_Mirror ? 1 : 0;

            writer.WriteLine("  m_AnimationClipSettings:");
            writer.WriteLine("    serializedVersion: 2");
            writer.WriteLine("    m_AdditiveReferencePoseClip: {fileID: 0}");
            writer.WriteLine("    m_AdditiveReferencePoseTime: 0");
            writer.Write("    m_StartTime: ");
            WriteFloat(writer, startTime);
            writer.WriteLine();
            writer.Write("    m_StopTime: ");
            WriteFloat(writer, stopTime);
            writer.WriteLine();
            writer.Write("    m_OrientationOffsetY: ");
            WriteFloat(writer, orientationOffset);
            writer.WriteLine();
            writer.Write("    m_Level: ");
            WriteFloat(writer, level);
            writer.WriteLine();
            writer.Write("    m_CycleOffset: ");
            WriteFloat(writer, cycleOffset);
            writer.WriteLine();
            writer.WriteLine("    m_HasAdditiveReferencePose: 0");
            writer.Write("    m_LoopTime: ");
            writer.WriteLine(loopTime);
            writer.Write("    m_LoopBlend: ");
            writer.WriteLine(loopBlend);
            writer.Write("    m_LoopBlendOrientation: ");
            writer.WriteLine(loopBlendOri);
            writer.Write("    m_LoopBlendPositionY: ");
            writer.WriteLine(loopBlendPosY);
            writer.Write("    m_LoopBlendPositionXZ: ");
            writer.WriteLine(loopBlendPosXZ);
            writer.Write("    m_KeepOriginalOrientation: ");
            writer.WriteLine(keepOri);
            writer.Write("    m_KeepOriginalPositionY: ");
            writer.WriteLine(keepPosY);
            writer.Write("    m_KeepOriginalPositionXZ: ");
            writer.WriteLine(keepPosXZ);
            writer.Write("    m_HeightFromFeet: ");
            writer.WriteLine(heightFromFeet);
            writer.Write("    m_Mirror: ");
            writer.WriteLine(mirror);

            writer.WriteLine("  m_EditorCurves: []");
            writer.WriteLine("  m_EulerEditorCurves: []");
            writer.WriteLine(hasGenericRootTransform ? "  m_HasGenericRootTransform: 1" : "  m_HasGenericRootTransform: 0");
            writer.WriteLine(hasMotionFloatCurves ? "  m_HasMotionFloatCurves: 1" : "  m_HasMotionFloatCurves: 0");

            if (clip.m_Events == null || clip.m_Events.Length == 0)
            {
                writer.WriteLine("  m_Events: []");
            }
            else
            {
                writer.WriteLine("  m_Events:");
                foreach (var ev in clip.m_Events)
                {
                    writer.Write("  - time: ");
                    WriteFloat(writer, ev.time);
                    writer.WriteLine();
                    writer.Write("    functionName: ");
                    writer.WriteLine(YamlString(ev.functionName));
                    writer.Write("    data: ");
                    writer.WriteLine(YamlString(ev.data));
                    writer.WriteLine("    objectReferenceParameter: {fileID: 0}");
                    writer.Write("    floatParameter: ");
                    WriteFloat(writer, ev.floatParameter);
                    writer.WriteLine();
                    writer.Write("    intParameter: ");
                    writer.WriteLine(ev.intParameter);
                    writer.Write("    messageOptions: ");
                    writer.WriteLine(ev.messageOptions);
                }
            }
        }

        private static uint GetCrc(string value)
        {
            if (string.IsNullOrEmpty(value)) return 0;
            var crc = new SevenZip.CRC();
            var bytes = Encoding.UTF8.GetBytes(value);
            crc.Update(bytes, 0, (uint)bytes.Length);
            return crc.GetDigest();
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
                sb.AppendLine($"      t: {{x: {F(m_Avatar.m_RootMotionBoneX.t.X)}, y: {F(m_Avatar.m_RootMotionBoneX.t.Y)}, z: {F(m_Avatar.m_RootMotionBoneX.t.Z)}}}");
                sb.AppendLine($"      q: {{x: {F(m_Avatar.m_RootMotionBoneX.q.X)}, y: {F(m_Avatar.m_RootMotionBoneX.q.Y)}, z: {F(m_Avatar.m_RootMotionBoneX.q.Z)}, w: {F(m_Avatar.m_RootMotionBoneX.q.W)}}}");
                sb.AppendLine($"      s: {{x: {F(m_Avatar.m_RootMotionBoneX.s.X)}, y: {F(m_Avatar.m_RootMotionBoneX.s.Y)}, z: {F(m_Avatar.m_RootMotionBoneX.s.Z)}}}");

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
        {
            if (File.Exists(exportFullPath)) return false;

            var sb = new StringBuilder();
            sb.AppendLine("%YAML 1.1");
            sb.AppendLine("%TAG !u! tag:unity3d.com,2011:");
            sb.AppendLine("--- !u!91 &9100000");
            sb.AppendLine("AnimatorController:");
            sb.AppendLine("  m_ObjectHideFlags: 0");
            sb.AppendLine("  m_CorrespondingSourceObject: {fileID: 0}");
            sb.AppendLine("  m_PrefabInstance: {fileID: 0}");
            sb.AppendLine("  m_PrefabAsset: {fileID: 0}");
            sb.AppendLine($"  m_Name: {YamlString(controller.m_Name)}");
            sb.AppendLine("  serializedVersion: 5");
            sb.AppendLine("  m_AnimatorParameters: []");
            sb.AppendLine("  m_AnimatorLayers: []");
            if (controller.m_AnimationClips != null && controller.m_AnimationClips.Length > 0)
            {
                sb.AppendLine("  # Animation Clips referenced by this controller:");
                foreach (var clipPtr in controller.m_AnimationClips)
                {
                    if (clipPtr.TryGet(out var clip))
                    {
                        sb.AppendLine($"  # - Name: {clip.m_Name}, PathID: {clipPtr.m_PathID}");
                    }
                }
            }

            EnsureParentDirectory(exportFullPath);
            File.WriteAllText(exportFullPath, sb.ToString(), Encoding.UTF8);
            return true;
        }

        public static bool ExportAnimatorOverrideController(AnimatorOverrideController overrideController, string exportFullPath)
        {
            if (File.Exists(exportFullPath)) return false;

            var sb = new StringBuilder();
            sb.AppendLine("%YAML 1.1");
            sb.AppendLine("%TAG !u! tag:unity3d.com,2011:");
            sb.AppendLine("--- !u!221 &22100000");
            sb.AppendLine("AnimatorOverrideController:");
            sb.AppendLine("  m_ObjectHideFlags: 0");
            sb.AppendLine("  m_CorrespondingSourceObject: {fileID: 0}");
            sb.AppendLine("  m_PrefabInstance: {fileID: 0}");
            sb.AppendLine("  m_PrefabAsset: {fileID: 0}");
            sb.AppendLine($"  m_Name: {YamlString(overrideController.m_Name)}");
            if (overrideController.m_Controller.TryGet(out var baseController))
            {
                sb.AppendLine($"  m_Controller: {{fileID: 0}} # Base Controller: {baseController.m_Name}");
            }
            else
            {
                sb.AppendLine("  m_Controller: {fileID: 0}");
            }
            sb.AppendLine("  m_Clips:");
            if (overrideController.m_Clips != null)
            {
                foreach (var clipOverride in overrideController.m_Clips)
                {
                    string origName = clipOverride.m_OriginalClip.TryGet(out var origClip) ? origClip.m_Name : "None";
                    string overrideName = clipOverride.m_OverrideClip.TryGet(out var overClip) ? overClip.m_Name : "None";
                    sb.AppendLine($"  - m_OriginalClip: {{fileID: 0}} # {origName}");
                    sb.AppendLine($"    m_OverrideClip: {{fileID: 0}} # {overrideName}");
                }
            }

            EnsureParentDirectory(exportFullPath);
            File.WriteAllText(exportFullPath, sb.ToString(), Encoding.UTF8);
            return true;
        }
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
            var metaContent = BuildModelMeta(guid, animType, importAnimation: imported?.AnimationList?.Count > 0, isAnimationClipFbx: false, resolvedAvatar);
            File.WriteAllText(stageOutputPath?.Invoke(metaPath) ?? metaPath, metaContent, Encoding.UTF8);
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
            var metaContent = BuildModelMeta(guid, animType, importAnimation: true, isAnimationClipFbx: true, resolvedAvatar);
            File.WriteAllText(stageOutputPath?.Invoke(metaPath) ?? metaPath, metaContent, Encoding.UTF8);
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
            var sb = new StringBuilder();
            sb.AppendLine("fileFormatVersion: 2");
            sb.AppendLine($"guid: {guid}");
            sb.AppendLine("ModelImporter:");
            sb.AppendLine("  serializedVersion: 24501");
            sb.AppendLine("  internalIDToNameTable: []");
            sb.AppendLine("  externalObjects: {}");
            sb.AppendLine("  materials:");
            sb.AppendLine($"    materialImportMode: {(isAnimationClipFbx ? 0 : 2)}");
            sb.AppendLine("    materialName: 0");
            sb.AppendLine("    materialSearch: 1");
            sb.AppendLine("    materialLocation: 1");
            sb.AppendLine("    searchTexturesGlobally: 0");
            sb.AppendLine("  animations:");
            sb.AppendLine("    legacyGenerateAnimations: 4");
            sb.AppendLine("    bakeSimulation: 0");
            sb.AppendLine("    resampleCurves: 1");
            sb.AppendLine("    optimizeGameObjects: 0");
            sb.AppendLine("    removeConstantScaleCurves: 0");
            sb.AppendLine("    motionNodeName: ");
            sb.AppendLine("    animationImportErrors: ");
            sb.AppendLine("    animationImportWarnings: ");
            sb.AppendLine("    animationRetargetingWarnings: ");
            sb.AppendLine("    animationDoRetargetingWarnings: 0");
            sb.AppendLine("    importAnimatedCustomProperties: 0");
            sb.AppendLine("    importConstraints: 0");
            sb.AppendLine($"    animationCompression: {(isAnimationClipFbx ? 1 : 3)}");
            sb.AppendLine("    animationRotationError: 0.5");
            sb.AppendLine("    animationPositionError: 0.5");
            sb.AppendLine("    animationScaleError: 0.5");
            sb.AppendLine("    animationWrapMode: 0");
            sb.AppendLine("    extraExposedTransformPaths: []");
            sb.AppendLine("    extraUserProperties: []");
            sb.AppendLine("    clipAnimations: []");
            sb.AppendLine("    isReadable: 0");
            sb.AppendLine("  meshes:");
            sb.AppendLine("    lODScreenPercentages: []");
            sb.AppendLine("    globalScale: 1");
            sb.AppendLine("    meshCompression: 0");
            sb.AppendLine("    addColliders: 0");
            sb.AppendLine("    useSRGBMaterialColor: 1");
            sb.AppendLine("    sortHierarchyByName: 1");
            sb.AppendLine("    importPhysicalCameras: 1");
            sb.AppendLine("    importVisibility: 1");
            sb.AppendLine("    importBlendShapes: 1");
            sb.AppendLine("    importCameras: 1");
            sb.AppendLine("    importLights: 1");
            sb.AppendLine("    nodeNameCollisionStrategy: 1");
            sb.AppendLine("    fileIdsGeneration: 2");
            sb.AppendLine("    swapUVChannels: 0");
            sb.AppendLine("    generateSecondaryUV: 0");
            sb.AppendLine("    useFileUnits: 1");
            sb.AppendLine("    keepQuads: 0");
            sb.AppendLine("    weldVertices: 1");
            sb.AppendLine("    bakeAxisConversion: 0");
            sb.AppendLine("    preserveHierarchy: 0");
            sb.AppendLine("    skinWeightsMode: 0");
            sb.AppendLine("    maxBonesPerVertex: 4");
            sb.AppendLine("    minBoneWeight: 0.001");
            sb.AppendLine("    optimizeBones: 1");
            sb.AppendLine("    generateMeshLods: 0");
            sb.AppendLine("    meshLodGenerationFlags: 0");
            sb.AppendLine("    maximumMeshLod: -1");
            sb.AppendLine("    importUVs: -1");
            sb.AppendLine("    importVertexColors: 1");
            sb.AppendLine("    meshOptimizationFlags: -1");
            sb.AppendLine("    indexFormat: 0");
            sb.AppendLine("    secondaryUVAngleDistortion: 8");
            sb.AppendLine("    secondaryUVAreaDistortion: 15.000001");
            sb.AppendLine("    secondaryUVHardAngle: 88");
            sb.AppendLine("    secondaryUVMarginMethod: 1");
            sb.AppendLine("    secondaryUVMinLightmapResolution: 40");
            sb.AppendLine("    secondaryUVMinObjectScale: 1");
            sb.AppendLine("    secondaryUVPackMargin: 4");
            sb.AppendLine("    useFileScale: 1");
            sb.AppendLine("    strictVertexDataChecks: 0");
            sb.AppendLine("  tangentSpace:");
            sb.AppendLine("    normalSmoothAngle: 60");
            sb.AppendLine("    normalImportMode: 0");
            sb.AppendLine("    tangentImportMode: 3");
            sb.AppendLine("    normalCalculationMode: 4");
            sb.AppendLine("    legacyComputeAllNormalsFromSmoothingGroupsWhenMeshHasBlendShapes: 0");
            sb.AppendLine("    blendShapeNormalImportMode: 1");
            sb.AppendLine("    normalSmoothingSource: 0");
            sb.AppendLine("    calculateBlendshapeNormalsDeltaFromImportedNormals: 0");
            sb.AppendLine("  referencedClips: []");
            sb.AppendLine($"  importAnimation: {(importAnimation ? 1 : 0)}");
            sb.AppendLine("  humanDescription:");
            sb.AppendLine("    serializedVersion: 3");
            AppendHumanDescriptionYaml(sb, animationType == 3 ? avatar : null);
            sb.AppendLine("  lastHumanDescriptionAvatarSource: {instanceID: 0}");
            sb.AppendLine("  autoGenerateAvatarMappingIfUnspecified: 1");
            sb.AppendLine($"  animationType: {animationType}");
            sb.AppendLine("  humanoidOversampling: 1");
            sb.AppendLine($"  avatarSetup: {(animationType == 0 ? 0 : 1)}");
            sb.AppendLine("  addHumanoidExtraRootOnlyWhenUsingAvatar: 1");
            sb.AppendLine("  importBlendShapeDeformPercent: 1");
            sb.AppendLine("  remapMaterialsIfMaterialImportModeIsNone: 0");
            sb.AppendLine("  additionalBone: 0");
            sb.AppendLine("  userData: ");
            sb.AppendLine("  assetBundleName: ");
            sb.AppendLine("  assetBundleVariant: ");
            return sb.ToString();
        }

        private static void AppendHumanDescriptionYaml(StringBuilder sb, Avatar? avatar)
        {
            var desc = avatar?.m_HumanDescription;
            if (desc?.m_Human != null && desc.m_Human.Length > 0)
            {
                sb.AppendLine("    human:");
                foreach (var hb in desc.m_Human)
                {
                    sb.AppendLine($"    - boneName: {YamlString(hb.m_BoneName)}");
                    sb.AppendLine($"      humanName: {YamlString(hb.m_HumanName)}");
                    var l = hb.m_Limit;
                    if (l != null)
                    {
                        sb.AppendLine($"      limit: {{min: {{x: {F(l.m_Min.X)}, y: {F(l.m_Min.Y)}, z: {F(l.m_Min.Z)}}}, max: {{x: {F(l.m_Max.X)}, y: {F(l.m_Max.Y)}, z: {F(l.m_Max.Z)}}}, value: {{x: {F(l.m_Value.X)}, y: {F(l.m_Value.Y)}, z: {F(l.m_Value.Z)}}}, length: {F(l.m_Length)}, modified: {(l.m_Modified ? 1 : 0)}}}");
                    }
                    else
                    {
                        sb.AppendLine("      limit: {min: {x: 0, y: 0, z: 0}, max: {x: 0, y: 0, z: 0}, value: {x: 0, y: 0, z: 0}, length: 0, modified: 0}");
                    }
                }
                sb.AppendLine("    skeleton: []");
                sb.AppendLine($"    armTwist: {F(desc.m_ArmTwist)}");
                sb.AppendLine($"    foreArmTwist: {F(desc.m_ForeArmTwist)}");
                sb.AppendLine($"    upperLegTwist: {F(desc.m_UpperLegTwist)}");
                sb.AppendLine($"    legTwist: {F(desc.m_LegTwist)}");
                sb.AppendLine($"    armStretch: {F(desc.m_ArmStretch)}");
                sb.AppendLine($"    legStretch: {F(desc.m_LegStretch)}");
                sb.AppendLine($"    feetSpacing: {F(desc.m_FeetSpacing)}");
                sb.AppendLine("    globalScale: 1");
                sb.AppendLine($"    rootMotionBoneName: {YamlString(desc.m_RootMotionBoneName)}");
                sb.AppendLine($"    hasTranslationDoF: {(desc.m_HasTranslationDoF ? 1 : 0)}");
                sb.AppendLine($"    hasExtraRoot: {(desc.m_HasExtraRoot ? 1 : 0)}");
                sb.AppendLine($"    skeletonHasParents: {(desc.m_SkeletonHasParents ? 1 : 0)}");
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

                // Hips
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
                sb.AppendLine("    human: []");
            }
            else
            {
                sb.AppendLine("    human:");
                foreach (var (boneName, humanName) in mappedBones)
                {
                    sb.AppendLine($"    - boneName: {YamlString(boneName)}");
                    sb.AppendLine($"      humanName: {YamlString(humanName)}");
                    sb.AppendLine("      limit: {min: {x: 0, y: 0, z: 0}, max: {x: 0, y: 0, z: 0}, value: {x: 0, y: 0, z: 0}, length: 0, modified: 0}");
                }
            }

            sb.AppendLine("    skeleton: []");
            sb.AppendLine($"    armTwist: {F(human?.m_ArmTwist ?? 0.5f)}");
            sb.AppendLine($"    foreArmTwist: {F(human?.m_ForeArmTwist ?? 0.5f)}");
            sb.AppendLine($"    upperLegTwist: {F(human?.m_UpperLegTwist ?? 0.5f)}");
            sb.AppendLine($"    legTwist: {F(human?.m_LegTwist ?? 0.5f)}");
            sb.AppendLine($"    armStretch: {F(human?.m_ArmStretch ?? 0.05f)}");
            sb.AppendLine($"    legStretch: {F(human?.m_LegStretch ?? 0.05f)}");
            sb.AppendLine($"    feetSpacing: {F(human?.m_FeetSpacing ?? 0f)}");
            sb.AppendLine("    globalScale: 1");
            sb.AppendLine("    rootMotionBoneName: ");
            sb.AppendLine($"    hasTranslationDoF: {(human?.m_HasTDoF == true ? 1 : 0)}");
            sb.AppendLine("    hasExtraRoot: 0");
            sb.AppendLine("    skeletonHasParents: 1");
        }

        public static void ExportUnityAnimationClip(ImportedKeyframedAnimation anim, string outputPath)
        {
            ExportUnityAnimationClip(anim, outputPath, rootFrameName: null);
        }

        public static void ExportUnityAnimationClip(ImportedKeyframedAnimation anim, string outputPath, string? rootFrameName)
        {
            EnsureParentDirectory(outputPath);
            WriteStreamedTextFileAtomic(outputPath, Encoding.UTF8, writer =>
            {
                string? effectiveRootPrefix = !string.IsNullOrWhiteSpace(rootFrameName)
                    ? rootFrameName.Replace('\\', '/').Trim('/')
                    : InferCommonRootPrefix(anim.TrackList);

                string ToUnityRelativePath(string? rawPath)
                {
                    var p = (rawPath ?? string.Empty).Replace('\\', '/').Trim('/');
                    if (string.IsNullOrEmpty(p) || string.IsNullOrEmpty(effectiveRootPrefix))
                    {
                        return p;
                    }
                    if (string.Equals(p, effectiveRootPrefix, StringComparison.Ordinal))
                    {
                        return string.Empty;
                    }
                    if (p.StartsWith(effectiveRootPrefix + "/", StringComparison.Ordinal))
                    {
                        return p.Substring(effectiveRootPrefix.Length + 1);
                    }
                    return p;
                }

                var genericBindings = new List<(uint PathHash, uint Attribute, int TypeId, int CustomType)>();
                bool hasGenericRootTransform = false;
                float maxStopTime = 0f;

                writer.WriteLine("%YAML 1.1");
                writer.WriteLine("%TAG !u! tag:unity3d.com,2011:");
                writer.WriteLine("--- !u!74 &7400000");
                writer.WriteLine("AnimationClip:");
                writer.WriteLine("  m_ObjectHideFlags: 0");
                writer.WriteLine("  m_CorrespondingSourceObject: {fileID: 0}");
                writer.WriteLine("  m_PrefabInstance: {fileID: 0}");
                writer.WriteLine("  m_PrefabAsset: {fileID: 0}");
                writer.Write("  m_Name: ");
                writer.WriteLine(YamlString(anim.Name));
                writer.WriteLine("  serializedVersion: 7");
                writer.WriteLine("  m_Legacy: 0");
                writer.WriteLine("  m_Compressed: 0");
                writer.WriteLine("  m_UseHighQualityCurve: 1");

                // Convert FBX right-handed eEulerXYZ rotations back into Unity left-handed quaternion m_RotationCurves
                // (eliminates Euler-order and gimbal ambiguity completely in Unity!)
                var rotTracks = anim.TrackList?.Where(t => t?.Rotations != null && t.Rotations.Count > 0).ToList();
                if (rotTracks == null || rotTracks.Count == 0)
                {
                    writer.WriteLine("  m_RotationCurves: []");
                }
                else
                {
                    writer.WriteLine("  m_RotationCurves:");
                    foreach (var track in rotTracks)
                    {
                        var relPath = ToUnityRelativePath(track.Path);
                        if (string.IsNullOrEmpty(relPath)) hasGenericRootTransform = true;
                        genericBindings.Add((ComputeUnityCrc32(relPath), 2u, 4, 0));

                        writer.WriteLine("  - curve:");
                        writer.WriteLine("      serializedVersion: 2");
                        writer.WriteLine("      m_Curve:");
                        Quaternion? prevQ = null;
                        foreach (var k in track.Rotations)
                        {
                            if (k.time > maxStopTime) maxStopTime = k.time;
                            var qU = HumanoidMuscleDecoder.FbxEulerXYZDegreesToUnityQuaternion(k.value);
                            // Keep quaternion hemisphere continuous for smooth Unity SLERP/cubic interpolation
                            if (prevQ.HasValue)
                            {
                                float dot = prevQ.Value.X * qU.X + prevQ.Value.Y * qU.Y + prevQ.Value.Z * qU.Z + prevQ.Value.W * qU.W;
                                if (dot < 0f)
                                {
                                    qU = new Quaternion(-qU.X, -qU.Y, -qU.Z, -qU.W);
                                }
                            }
                            prevQ = qU;
                            writer.WriteLine("      - serializedVersion: 3");
                            writer.Write("        time: ");
                            WriteFloat6(writer, k.time);
                            writer.WriteLine();
                            writer.Write("        value: {x: ");
                            WriteFloat6(writer, qU.X);
                            writer.Write(", y: ");
                            WriteFloat6(writer, qU.Y);
                            writer.Write(", z: ");
                            WriteFloat6(writer, qU.Z);
                            writer.Write(", w: ");
                            WriteFloat6(writer, qU.W);
                            writer.WriteLine("}");
                            writer.WriteLine("        inSlope: {x: 0, y: 0, z: 0, w: 0}");
                            writer.WriteLine("        outSlope: {x: 0, y: 0, z: 0, w: 0}");
                            writer.WriteLine("        tangentMode: 0");
                            writer.WriteLine("        weightedMode: 0");
                            writer.WriteLine("        inWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334, w: 0.33333334}");
                            writer.WriteLine("        outWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334, w: 0.33333334}");
                        }
                        writer.WriteLine("      m_PreInfinity: 2");
                        writer.WriteLine("      m_PostInfinity: 2");
                        writer.WriteLine("      m_RotationOrder: 4");
                        writer.Write("    path: ");
                        writer.WriteLine(YamlString(relPath));
                    }
                }

                writer.WriteLine("  m_CompressedRotationCurves: []");
                writer.WriteLine("  m_EulerCurves: []");

                // Convert FBX RH positions back to Unity LH by negating X
                var posTracks = anim.TrackList?.Where(t => t?.Translations != null && t.Translations.Count > 0).ToList();
                if (posTracks == null || posTracks.Count == 0)
                {
                    writer.WriteLine("  m_PositionCurves: []");
                }
                else
                {
                    writer.WriteLine("  m_PositionCurves:");
                    foreach (var track in posTracks)
                    {
                        var relPath = ToUnityRelativePath(track.Path);
                        if (string.IsNullOrEmpty(relPath)) hasGenericRootTransform = true;
                        genericBindings.Add((ComputeUnityCrc32(relPath), 1u, 4, 0));

                        writer.WriteLine("  - curve:");
                        writer.WriteLine("      serializedVersion: 2");
                        writer.WriteLine("      m_Curve:");
                        foreach (var k in track.Translations)
                        {
                            if (k.time > maxStopTime) maxStopTime = k.time;
                            float ux = -k.value.X;
                            if (MathF.Abs(ux) < 1e-12f) ux = 0f;
                            writer.WriteLine("      - serializedVersion: 3");
                            writer.Write("        time: ");
                            WriteFloat6(writer, k.time);
                            writer.WriteLine();
                            writer.Write("        value: {x: ");
                            WriteFloat6(writer, ux);
                            writer.Write(", y: ");
                            WriteFloat6(writer, k.value.Y);
                            writer.Write(", z: ");
                            WriteFloat6(writer, k.value.Z);
                            writer.WriteLine("}");
                            writer.WriteLine("        inSlope: {x: 0, y: 0, z: 0}");
                            writer.WriteLine("        outSlope: {x: 0, y: 0, z: 0}");
                            writer.WriteLine("        tangentMode: 0");
                            writer.WriteLine("        weightedMode: 0");
                            writer.WriteLine("        inWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334}");
                            writer.WriteLine("        outWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334}");
                        }
                        writer.WriteLine("      m_PreInfinity: 2");
                        writer.WriteLine("      m_PostInfinity: 2");
                        writer.WriteLine("      m_RotationOrder: 4");
                        writer.Write("    path: ");
                        writer.WriteLine(YamlString(relPath));
                    }
                }

                var scaleTracks = anim.TrackList?.Where(t => t?.Scalings != null && t.Scalings.Count > 0).ToList();
                if (scaleTracks == null || scaleTracks.Count == 0)
                {
                    writer.WriteLine("  m_ScaleCurves: []");
                }
                else
                {
                    writer.WriteLine("  m_ScaleCurves:");
                    foreach (var track in scaleTracks)
                    {
                        var relPath = ToUnityRelativePath(track.Path);
                        if (string.IsNullOrEmpty(relPath)) hasGenericRootTransform = true;
                        genericBindings.Add((ComputeUnityCrc32(relPath), 3u, 4, 0));

                        writer.WriteLine("  - curve:");
                        writer.WriteLine("      serializedVersion: 2");
                        writer.WriteLine("      m_Curve:");
                        foreach (var k in track.Scalings)
                        {
                            if (k.time > maxStopTime) maxStopTime = k.time;
                            writer.WriteLine("      - serializedVersion: 3");
                            writer.Write("        time: ");
                            WriteFloat6(writer, k.time);
                            writer.WriteLine();
                            writer.Write("        value: {x: ");
                            WriteFloat6(writer, k.value.X);
                            writer.Write(", y: ");
                            WriteFloat6(writer, k.value.Y);
                            writer.Write(", z: ");
                            WriteFloat6(writer, k.value.Z);
                            writer.WriteLine("}");
                            writer.WriteLine("        inSlope: {x: 0, y: 0, z: 0}");
                            writer.WriteLine("        outSlope: {x: 0, y: 0, z: 0}");
                            writer.WriteLine("        tangentMode: 0");
                            writer.WriteLine("        weightedMode: 0");
                            writer.WriteLine("        inWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334}");
                            writer.WriteLine("        outWeight: {x: 0.33333334, y: 0.33333334, z: 0.33333334}");
                        }
                        writer.WriteLine("      m_PreInfinity: 2");
                        writer.WriteLine("      m_PostInfinity: 2");
                        writer.WriteLine("      m_RotationOrder: 4");
                        writer.Write("    path: ");
                        writer.WriteLine(YamlString(relPath));
                    }
                }

                // Export BlendShape & Visibility m_FloatCurves
                var floatEntries = new List<(string RelPath, string Attribute, int ClassId, uint AttrHash, int CustomType, List<ImportedKeyframe<float>> Keys)>();
                if (anim.TrackList != null)
                {
                    foreach (var track in anim.TrackList)
                    {
                        if (track == null) continue;
                        var relPath = ToUnityRelativePath(track.Path);
                        if (track.BlendShapes != null)
                        {
                            foreach (var bs in track.BlendShapes)
                            {
                                if (bs == null || bs.Keyframes == null || bs.Keyframes.Count == 0 || string.IsNullOrEmpty(bs.ChannelName))
                                {
                                    continue;
                                }
                                const string bsPrefix = "blendShape.";
                                string cleanChannel = bs.ChannelName.StartsWith(bsPrefix, StringComparison.OrdinalIgnoreCase)
                                    ? bs.ChannelName.Substring(bsPrefix.Length)
                                    : bs.ChannelName;
                                floatEntries.Add((relPath, bsPrefix + cleanChannel, (int)ClassIDType.SkinnedMeshRenderer, ComputeUnityCrc32(cleanChannel), 20, bs.Keyframes));
                            }
                        }
                        if (track.Visibilities != null && track.Visibilities.Count > 0)
                        {
                            floatEntries.Add((relPath, "m_IsActive", (int)ClassIDType.GameObject, 2086281974u, 0, track.Visibilities));
                        }
                    }
                }

                if (floatEntries.Count == 0)
                {
                    writer.WriteLine("  m_FloatCurves: []");
                }
                else
                {
                    writer.WriteLine("  m_FloatCurves:");
                    foreach (var fe in floatEntries)
                    {
                        genericBindings.Add((ComputeUnityCrc32(fe.RelPath), fe.AttrHash, fe.ClassId, fe.CustomType));
                        writer.WriteLine("  - serializedVersion: 2");
                        writer.WriteLine("    curve:");
                        writer.WriteLine("      serializedVersion: 2");
                        writer.WriteLine("      m_Curve:");
                        foreach (var k in fe.Keys)
                        {
                            if (k.time > maxStopTime) maxStopTime = k.time;
                            string slopeStr = k.isStepped ? "Infinity" : "0";
                            writer.WriteLine("      - serializedVersion: 3");
                            writer.Write("        time: ");
                            WriteFloat6(writer, k.time);
                            writer.WriteLine();
                            writer.Write("        value: ");
                            WriteFloat6(writer, k.value);
                            writer.WriteLine();
                            writer.Write("        inSlope: ");
                            writer.WriteLine(slopeStr);
                            writer.Write("        outSlope: ");
                            writer.WriteLine(slopeStr);
                            writer.WriteLine("        tangentMode: 0");
                            writer.WriteLine("        weightedMode: 0");
                            writer.WriteLine("        inWeight: 0.33333334");
                            writer.WriteLine("        outWeight: 0.33333334");
                        }
                        writer.WriteLine("      m_PreInfinity: 2");
                        writer.WriteLine("      m_PostInfinity: 2");
                        writer.WriteLine("      m_RotationOrder: 4");
                        writer.Write("    attribute: ");
                        writer.WriteLine(YamlString(fe.Attribute));
                        writer.Write("    path: ");
                        writer.WriteLine(YamlString(fe.RelPath));
                        writer.Write("    classID: ");
                        writer.WriteLine(fe.ClassId);
                        writer.WriteLine("    script: {fileID: 0}");
                        writer.WriteLine("    flags: 0");
                    }
                }

                writer.WriteLine("  m_PPtrCurves: []");
                writer.Write("  m_SampleRate: ");
                if (anim.SampleRate > 0)
                {
                    WriteFloat6(writer, anim.SampleRate);
                    writer.WriteLine();
                }
                else
                {
                    writer.WriteLine("30");
                }
                writer.WriteLine("  m_WrapMode: 0");
                writer.WriteLine("  m_Bounds:");
                writer.WriteLine("    m_Center: {x: 0, y: 0, z: 0}");
                writer.WriteLine("    m_Extent: {x: 0, y: 0, z: 0}");
                writer.WriteLine("  m_ClipBindingConstant:");
                if (genericBindings.Count == 0)
                {
                    writer.WriteLine("    genericBindings: []");
                }
                else
                {
                    writer.WriteLine("    genericBindings:");
                    foreach (var gb in genericBindings)
                    {
                        writer.WriteLine("    - serializedVersion: 2");
                        writer.Write("      path: ");
                        writer.WriteLine(gb.PathHash);
                        writer.Write("      attribute: ");
                        writer.WriteLine(gb.Attribute);
                        writer.WriteLine("      script: {fileID: 0}");
                        writer.Write("      typeID: ");
                        writer.WriteLine(gb.TypeId);
                        writer.Write("      customType: ");
                        writer.WriteLine(gb.CustomType);
                        writer.WriteLine("      isPPtrCurve: 0");
                        writer.WriteLine("      isIntCurve: 0");
                        writer.WriteLine("      isSerializeReferenceCurve: 0");
                    }
                }
                writer.WriteLine("    pptrCurveMapping: []");

                writer.WriteLine("  m_AnimationClipSettings:");
                writer.WriteLine("    serializedVersion: 2");
                writer.WriteLine("    m_AdditiveReferencePoseClip: {fileID: 0}");
                writer.WriteLine("    m_AdditiveReferencePoseTime: 0");
                writer.WriteLine("    m_StartTime: 0");
                writer.Write("    m_StopTime: ");
                WriteFloat6(writer, maxStopTime);
                writer.WriteLine();
                writer.WriteLine("    m_OrientationOffsetY: 0");
                writer.WriteLine("    m_Level: 0");
                writer.WriteLine("    m_CycleOffset: 0");
                writer.WriteLine("    m_HasAdditiveReferencePose: 0");
                writer.WriteLine("    m_LoopTime: 1");
                writer.WriteLine("    m_LoopBlend: 0");
                writer.WriteLine("    m_LoopBlendOrientation: 0");
                writer.WriteLine("    m_LoopBlendPositionY: 0");
                writer.WriteLine("    m_LoopBlendPositionXZ: 0");
                writer.WriteLine("    m_KeepOriginalOrientation: 0");
                writer.WriteLine("    m_KeepOriginalPositionY: 1");
                writer.WriteLine("    m_KeepOriginalPositionXZ: 0");
                writer.WriteLine("    m_HeightFromFeet: 0");
                writer.WriteLine("    m_Mirror: 0");
                writer.WriteLine("  m_EditorCurves: []");
                writer.WriteLine("  m_EulerEditorCurves: []");
                writer.WriteLine(hasGenericRootTransform ? "  m_HasGenericRootTransform: 1" : "  m_HasGenericRootTransform: 0");
                writer.WriteLine("  m_HasMotionFloatCurves: 0");
                writer.WriteLine("  m_Events: []");
            });
        }

        private static string? InferCommonRootPrefix(List<ImportedAnimationKeyframedTrack>? tracks)
        {
            if (tracks == null || tracks.Count < 2)
            {
                return null;
            }
            string? candidate = null;
            foreach (var t in tracks)
            {
                var p = (t?.Path ?? string.Empty).Replace('\\', '/').Trim('/');
                if (string.IsNullOrEmpty(p))
                {
                    return null; // Already has root-relative empty path
                }
                int slash = p.IndexOf('/');
                string seg0 = slash >= 0 ? p.Substring(0, slash) : p;
                if (candidate == null)
                {
                    candidate = seg0;
                }
                else if (!string.Equals(candidate, seg0, StringComparison.Ordinal))
                {
                    return null;
                }
            }
            return candidate;
        }
        #endregion
    }
}
