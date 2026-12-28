using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace AssetStudio.Modding
{
    internal static class SceneDiscoveryRules
    {
        internal static string PlayerSceneKey(string name, string? originalPath) =>
            UnityPlayerScope.GetDataDirectory(originalPath) is { } player ? $"{player}\u001f{name}" : name;

        internal static string BuildSceneFileStatsKey(string? serializedFileName, string? originalPath)
        {
            var sf = serializedFileName?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(sf))
            {
                return string.Empty;
            }

            if (string.IsNullOrWhiteSpace(originalPath))
            {
                return sf;
            }

            var normalizedOrig = SafeNormalizePath(originalPath);
            return string.IsNullOrEmpty(normalizedOrig) ? sf : $"{sf}\u001f{normalizedOrig}";
        }

        internal static bool TryGetSceneFileStats(
            IReadOnlyDictionary<string, (int GameObjectCount, int RendererCount)>? sceneFileStats,
            string? serializedFileName,
            string? originalPath,
            out (int GameObjectCount, int RendererCount) stats)
        {
            stats = default;
            if (sceneFileStats == null || string.IsNullOrWhiteSpace(serializedFileName))
            {
                return false;
            }

            var sf = serializedFileName.Trim();
            if (!string.IsNullOrWhiteSpace(originalPath))
            {
                var compositeKey = BuildSceneFileStatsKey(sf, originalPath);
                if (sceneFileStats.TryGetValue(compositeKey, out stats))
                    return true;
                if (UnityPlayerScope.GetDataDirectory(originalPath) != null)
                    return false;
            }

            return sceneFileStats.TryGetValue(sf, out stats);
        }

        internal static string NormalizeSceneStatsPath(string? path)
        {
            return string.IsNullOrWhiteSpace(path) ? string.Empty : SafeNormalizePath(path);
        }

        internal static string ExtractSceneStageStem(string? sceneName, string? fallbackGoName = null)
        {
            static string CleanCandidateStem(string? raw)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    return string.Empty;
                }

                var clean = raw.Trim();
                var parenIdx = clean.IndexOf(" (", StringComparison.Ordinal);
                if (parenIdx > 0)
                {
                    clean = clean.Substring(0, parenIdx).Trim();
                }

                if (clean.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                {
                    clean = Path.GetFileNameWithoutExtension(clean);
                }
                else if (clean.IndexOf('/') >= 0 || clean.IndexOf('\\') >= 0)
                {
                    clean = Path.GetFileNameWithoutExtension(clean);
                }

                foreach (var suffix in new[] { "_Model", "_Light", "_Effect", "_Scene", "_Stage" })
                {
                    if (clean.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && clean.Length >= suffix.Length + 6)
                    {
                        clean = clean.Substring(0, clean.Length - suffix.Length);
                        break;
                    }
                }

                return clean.Length >= 6 && clean.IndexOf('_') > 0 && !clean.StartsWith("CAB-", StringComparison.OrdinalIgnoreCase)
                    ? clean
                    : string.Empty;
            }

            var fromScene = CleanCandidateStem(sceneName);
            return fromScene.Length > 0 ? fromScene : CleanCandidateStem(fallbackGoName);
        }

        private static readonly HashSet<string> GenericSceneGameObjectNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "SceneRoot", "Root", "Scene", "SceneOnly", "Main Camera", "MainCamera", "Camera", "Cameras",
            "Directional Light", "DirectionalLight", "Light", "Lights", "Lighting", "Point Light", "Spot Light",
            "Area Light", "Reflection Probe", "ReflectionProbe", "Light Probe Group", "LightProbeGroup",
            "EventSystem", "Canvas", "UI", "HUD", "Effect", "Effects", "VFX", "FX", "PostProcess",
            "PostProcessVolume", "Global Volume", "Volume", "Skydome", "SkyDome", "Sky", "Skybox",
            "Terrain", "Ground", "Floor", "Water", "River", "Sea", "Ocean", "Wind", "Fog", "Cloud", "Clouds",
            "Navigation", "NavMesh", "NAVIMESH", "Variant", "Model", "Models", "StageModel", "Stage",
            "Sound", "Sounds", "Audio", "BGM", "SE", "Shadow", "Shadows", "AirWall", "Airwall", "Wall",
            "Collision", "Collider", "Colliders", "Trigger", "Triggers", "Cube", "Plane", "Sphere", "Quad",
            "Capsule", "Cylinder", "Empty", "GameObject", "Object", "Objects", "Props", "Environment",
            "Static", "Dynamic", "DungeonObject", "Spline", "SPLINE", "Rock", "Tree", "Grass", "Plant",
            "Ruin", "Cliff", "Temple", "Flag", "Goods", "Far", "Near", "Walk", "Dead", "DeadLeaf", "CLT"
        };

        internal static bool IsSharedAssetsCompanionName(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return false;
            }

            return fileName.EndsWith(".sharedAssets", StringComparison.OrdinalIgnoreCase)
                || (fileName.StartsWith("sharedassets", StringComparison.OrdinalIgnoreCase)
                    && fileName.EndsWith(".assets", StringComparison.OrdinalIgnoreCase));
        }

        internal static bool HasRenderSettingsObject(SerializedFile sf)
        {
            if (sf?.m_Objects == null)
            {
                return false;
            }

            for (var i = 0; i < sf.m_Objects.Count; i++)
            {
                var info = sf.m_Objects[i];
                if (info != null && info.classID == (int)ClassIDType.RenderSettings)
                {
                    return true;
                }
            }

            return false;
        }

        internal static (int GameObjectCount, int RendererCount, bool HasRenderSettings) CountSceneObjectsInSerializedFile(SerializedFile sf)
        {
            var goCount = 0;
            var rendererCount = 0;
            var hasRenderSettings = false;

            if (sf.m_Objects != null && sf.m_Objects.Count > 0)
            {
                for (var i = 0; i < sf.m_Objects.Count; i++)
                {
                    var info = sf.m_Objects[i];
                    if (info == null)
                    {
                        continue;
                    }

                    var cid = info.classID;
                    if (cid == (int)ClassIDType.GameObject)
                    {
                        goCount++;
                    }
                    else if (ArenaOriginSceneStats.IsGeometryRenderer((ClassIDType)cid))
                    {
                        rendererCount++;
                    }
                    else if (cid == (int)ClassIDType.RenderSettings)
                    {
                        hasRenderSettings = true;
                    }
                }

                return (goCount, rendererCount, hasRenderSettings);
            }

            var objs = sf.SnapshotObjects();

            for (var i = 0; i < objs.Length; i++)
            {
                var obj = objs[i];
                if (obj == null)
                {
                    continue;
                }

                if (obj.type == ClassIDType.GameObject)
                {
                    goCount++;
                }
                else if (ArenaOriginSceneStats.IsGeometryRenderer(obj.type))
                {
                    rendererCount++;
                }
                else if (obj.type == ClassIDType.RenderSettings)
                {
                    hasRenderSettings = true;
                }
            }

            return (goCount, rendererCount, hasRenderSettings);
        }

        internal static int ScoreSceneGameObjectName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return 0;
            }

            var trimmed = name.Trim();
            if (trimmed.Length < 4 || trimmed.Length > 64)
            {
                return 0;
            }

            if (trimmed.StartsWith("Unnamed_", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("LOD", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("Spot Light", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("Point Light", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("Area Light", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("Reflection Probe", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("Cube", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("Plane", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("Cell (", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("STGCollision", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("AirWall", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("AmbientZone", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("set_", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("PrefabSet_", StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            if (GenericSceneGameObjectNames.Contains(trimmed))
            {
                return 0;
            }

            // Highest preference: explicit stage/scene root naming conventions (e.g. *_Model, *_Light, *_Effect, *_Scene, *_Stage).
            if (trimmed.EndsWith("_Model", StringComparison.OrdinalIgnoreCase)
                || trimmed.EndsWith("_Scene", StringComparison.OrdinalIgnoreCase)
                || trimmed.EndsWith("_Stage", StringComparison.OrdinalIgnoreCase))
            {
                return 100;
            }

            if (trimmed.EndsWith("_Light", StringComparison.OrdinalIgnoreCase)
                || trimmed.EndsWith("_Effect", StringComparison.OrdinalIgnoreCase))
            {
                return 80;
            }

            // Medium preference: multi-token identifiers without instance numbering like " (1)".
            if (!trimmed.Contains('(') && trimmed.Contains('_') && trimmed.Length >= 8)
            {
                return 40;
            }

            if (!trimmed.Contains('('))
            {
                return 20;
            }

            return 5;
        }

        internal static string BuildStreamedSceneDisplayName(string sfName, string? origPath, string? bestGoName)
        {
            var shortId = !string.IsNullOrWhiteSpace(sfName)
                ? (sfName.Length > 12 ? sfName.Substring(0, 12) : sfName)
                : (!string.IsNullOrWhiteSpace(origPath) ? Path.GetFileNameWithoutExtension(origPath) : "Scene");

            if (!string.IsNullOrWhiteSpace(bestGoName))
            {
                var clean = bestGoName.Trim();
                foreach (var suffix in new[] { "_Model", "_Light", "_Effect" })
                {
                    if (clean.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && clean.Length > suffix.Length + 2)
                    {
                        clean = clean.Substring(0, clean.Length - suffix.Length);
                        break;
                    }
                }

                if (!string.IsNullOrWhiteSpace(clean) && !string.Equals(clean, shortId, StringComparison.OrdinalIgnoreCase))
                {
                    return $"{clean} ({shortId})";
                }
            }

            return !string.IsNullOrWhiteSpace(sfName) ? sfName : shortId;
        }

        internal static bool IsFallbackSceneSourceName(string? serializedFileName, string? originalPath)
        {
            if (!string.IsNullOrWhiteSpace(serializedFileName))
            {
                if (string.Equals(serializedFileName, "mainData", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (serializedFileName.StartsWith("level", StringComparison.OrdinalIgnoreCase)
                    && serializedFileName.Length > 5
                    && char.IsDigit(serializedFileName[5]))
                {
                    return true;
                }

                if (serializedFileName.Contains("scene", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            if (!string.IsNullOrWhiteSpace(originalPath))
            {
                var fileName = Path.GetFileName(originalPath);
                if (!string.IsNullOrWhiteSpace(fileName)
                    && (string.Equals(fileName, "mainData", StringComparison.OrdinalIgnoreCase)
                        || (fileName.StartsWith("level", StringComparison.OrdinalIgnoreCase) && fileName.Length > 5 && char.IsDigit(fileName[5]))
                        || fileName.Contains("scene", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }

            return false;
        }

        internal static int TryParseLevelBuildIndex(string? serializedFileName)
        {
            if (string.IsNullOrWhiteSpace(serializedFileName))
            {
                return -1;
            }

            if (serializedFileName.StartsWith("level", StringComparison.OrdinalIgnoreCase) && serializedFileName.Length > 5)
            {
                var suffix = serializedFileName.Substring(5);
                var dot = suffix.IndexOf('.');
                if (dot >= 0)
                {
                    suffix = suffix.Substring(0, dot);
                }

                if (int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var idx))
                {
                    return idx;
                }
            }

            return -1;
        }

        internal static string NormalizeScenePath(string? rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                return string.Empty;
            }

            return rawPath.Trim().Replace('\\', '/');
        }

        internal static string SafeNormalizePath(string path)
        {
            try
            {
                return Path.GetFullPath(path);
            }
            catch
            {
                return path.Trim();
            }
        }
    }
}
