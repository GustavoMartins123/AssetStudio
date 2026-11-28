#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AssetStudio.Live2D
{
    /// <summary>
    /// Converts Unity Cubism expression and physics MonoBehaviours (or raw Cubism JSON TextAssets)
    /// into standard Cubism Version 3 .exp3.json and .physics3.json documents.
    /// </summary>
    public static class CubismPhysicsAndExpressionConverter
    {
        private static readonly JsonSerializerOptions WriteOptions = new()
        {
            WriteIndented = true
        };

        public static bool TryConvertExpression(MonoBehaviour behaviour, out string json, out string? error)
        {
            json = string.Empty;
            error = null;
            var dict = TryReadMonoBehaviourDict(behaviour);
            if (dict == null)
            {
                error = $"Could not read serialized fields for expression MonoBehaviour '{behaviour.m_Name}'.";
                return false;
            }

            return TryConvertExpressionDictionary(dict, out json, out error);
        }

        public static bool TryConvertExpressionDictionary(IDictionary<string, object?> dict, out string json, out string? error)
        {
            json = string.Empty;
            error = null;

            double fadeIn = ReadDouble(dict, "FadeInTime", 0.5);
            double fadeOut = ReadDouble(dict, "FadeOutTime", 0.5);
            var rawParams = ReadList(dict, "Parameters") ?? ReadList(dict, "_parameters");
            if (rawParams == null)
            {
                error = "Expression data does not contain a 'Parameters' array.";
                return false;
            }

            var paramsArray = new JsonArray();
            foreach (var item in rawParams)
            {
                var pDict = AsDictionary(item);
                if (pDict == null) continue;
                string id = ReadString(pDict, "Id");
                if (string.IsNullOrWhiteSpace(id)) continue;
                double value = ReadDouble(pDict, "Value", 0.0);
                string blend = MapBlendMode(pDict.TryGetValue("Blend", out var bObj) ? bObj : null);

                paramsArray.Add(new JsonObject
                {
                    ["Id"] = id,
                    ["Value"] = Math.Round(value, 6),
                    ["Blend"] = blend
                });
            }

            var root = new JsonObject
            {
                ["Type"] = "Live2D Expression",
                ["FadeInTime"] = Math.Round(fadeIn, 4),
                ["FadeOutTime"] = Math.Round(fadeOut, 4),
                ["Parameters"] = paramsArray
            };

            json = root.ToJsonString(WriteOptions);
            return true;
        }

        public static bool TryConvertPhysics(MonoBehaviour behaviour, out string json, out string? error)
        {
            json = string.Empty;
            error = null;
            var dict = TryReadMonoBehaviourDict(behaviour);
            if (dict == null)
            {
                error = $"Could not read serialized fields for physics MonoBehaviour '{behaviour.m_Name}'.";
                return false;
            }

            return TryConvertPhysicsDictionary(dict, out json, out error);
        }

        public static bool TryConvertPhysicsDictionary(IDictionary<string, object?> dict, out string json, out string? error)
        {
            json = string.Empty;
            error = null;

            var rig = AsDictionary(GetIgnoreCase(dict, "_rig") ?? GetIgnoreCase(dict, "Rig")) ?? dict;
            var rawSubRigs = ReadList(rig, "SubRigs") ?? ReadList(rig, "_subRigs");
            if (rawSubRigs == null || rawSubRigs.Count == 0)
            {
                error = "Physics data does not contain any 'SubRigs' entries.";
                return false;
            }

            var gravity = ReadVector2(dict, "Gravity", ReadVector2(rig, "Gravity", (0.0, -1.0)));
            var wind = ReadVector2(dict, "Wind", ReadVector2(rig, "Wind", (0.0, 0.0)));
            double fps = ReadDouble(dict, "Fps", ReadDouble(rig, "Fps", 60.0));

            var settingsArray = new JsonArray();
            int totalInputCount = 0;
            int totalOutputCount = 0;
            int vertexCount = 0;

            for (int i = 0; i < rawSubRigs.Count; i++)
            {
                var sub = AsDictionary(rawSubRigs[i]);
                if (sub == null) continue;

                var inputsArray = new JsonArray();
                foreach (var inputObj in ReadList(sub, "Input") ?? Array.Empty<object?>())
                {
                    var inp = AsDictionary(inputObj);
                    if (inp == null) continue;
                    string id = ReadString(inp, "Id");
                    if (string.IsNullOrWhiteSpace(id)) continue;

                    inputsArray.Add(new JsonObject
                    {
                        ["Source"] = new JsonObject
                        {
                            ["Target"] = "Parameter",
                            ["Id"] = id
                        },
                        ["Weight"] = Math.Round(ReadDouble(inp, "Weight", 100.0), 4),
                        ["Type"] = MapPhysicsSourceType(GetIgnoreCase(inp, "SourceComponent") ?? GetIgnoreCase(inp, "Type")),
                        ["Reflect"] = ReadBool(inp, "IsInverted", ReadBool(inp, "Reflect", false))
                    });
                    totalInputCount++;
                }

                var outputsArray = new JsonArray();
                foreach (var outputObj in ReadList(sub, "Output") ?? Array.Empty<object?>())
                {
                    var outp = AsDictionary(outputObj);
                    if (outp == null) continue;
                    string id = ReadString(outp, "Id");
                    if (string.IsNullOrWhiteSpace(id)) continue;

                    outputsArray.Add(new JsonObject
                    {
                        ["Destination"] = new JsonObject
                        {
                            ["Target"] = "Parameter",
                            ["Id"] = id
                        },
                        ["VertexIndex"] = ReadInt(outp, "ParticleIndex", ReadInt(outp, "VertexIndex", 1)),
                        ["Scale"] = Math.Round(ReadDouble(outp, "AngleScale", ReadDouble(outp, "Scale", 1.0)), 4),
                        ["Weight"] = Math.Round(ReadDouble(outp, "Weight", 100.0), 4),
                        ["Type"] = MapPhysicsSourceType(GetIgnoreCase(outp, "DestinationType") ?? GetIgnoreCase(outp, "Type")),
                        ["Reflect"] = ReadBool(outp, "IsInverted", ReadBool(outp, "Reflect", false))
                    });
                    totalOutputCount++;
                }

                var verticesArray = new JsonArray();
                foreach (var particleObj in ReadList(sub, "Particles") ?? ReadList(sub, "Vertices") ?? Array.Empty<object?>())
                {
                    var p = AsDictionary(particleObj);
                    if (p == null) continue;
                    var pos = ReadVector2(p, "InitialPosition", ReadVector2(p, "Position", (0.0, 0.0)));
                    verticesArray.Add(new JsonObject
                    {
                        ["Position"] = new JsonObject { ["X"] = Math.Round(pos.X, 4), ["Y"] = Math.Round(pos.Y, 4) },
                        ["Mobility"] = Math.Round(ReadDouble(p, "Mobility", 1.0), 4),
                        ["Delay"] = Math.Round(ReadDouble(p, "Delay", 1.0), 4),
                        ["Acceleration"] = Math.Round(ReadDouble(p, "Acceleration", 1.0), 4),
                        ["Radius"] = Math.Round(ReadDouble(p, "Radius", 0.0), 4)
                    });
                    vertexCount++;
                }

                var norm = AsDictionary(GetIgnoreCase(sub, "Normalization"));
                var normPos = AsDictionary(norm != null ? GetIgnoreCase(norm, "Position") : null);
                var normAngle = AsDictionary(norm != null ? GetIgnoreCase(norm, "Angle") : null);

                settingsArray.Add(new JsonObject
                {
                    ["Id"] = ReadString(sub, "Id", $"PhysicsSetting{i + 1}"),
                    ["Input"] = inputsArray,
                    ["Output"] = outputsArray,
                    ["Vertices"] = verticesArray,
                    ["Normalization"] = new JsonObject
                    {
                        ["Position"] = new JsonObject
                        {
                            ["Minimum"] = ReadDouble(normPos, "Minimum", -10.0),
                            ["Default"] = ReadDouble(normPos, "Default", 0.0),
                            ["Maximum"] = ReadDouble(normPos, "Maximum", 10.0)
                        },
                        ["Angle"] = new JsonObject
                        {
                            ["Minimum"] = ReadDouble(normAngle, "Minimum", -10.0),
                            ["Default"] = ReadDouble(normAngle, "Default", 0.0),
                            ["Maximum"] = ReadDouble(normAngle, "Maximum", 10.0)
                        }
                    }
                });
            }

            var root = new JsonObject
            {
                ["Version"] = 3,
                ["Meta"] = new JsonObject
                {
                    ["PhysicsSettingCount"] = settingsArray.Count,
                    ["TotalInputCount"] = totalInputCount,
                    ["TotalOutputCount"] = totalOutputCount,
                    ["VertexCount"] = vertexCount,
                    ["Fps"] = Math.Round(fps, 2),
                    ["EffectiveForces"] = new JsonObject
                    {
                        ["Gravity"] = new JsonObject { ["X"] = Math.Round(gravity.X, 4), ["Y"] = Math.Round(gravity.Y, 4) },
                        ["Wind"] = new JsonObject { ["X"] = Math.Round(wind.X, 4), ["Y"] = Math.Round(wind.Y, 4) }
                    },
                    ["PhysicsDictionary"] = new JsonArray(
                        settingsArray.Select((s, idx) => (JsonNode)new JsonObject
                        {
                            ["Id"] = s?["Id"]?.GetValue<string>() ?? $"PhysicsSetting{idx + 1}",
                            ["Name"] = $"Setting {idx + 1}"
                        }).ToArray())
                },
                ["PhysicsSettings"] = settingsArray
            };

            json = root.ToJsonString(WriteOptions);
            return true;
        }

        public static bool TryValidateRawCubismJson(byte[] bytes, out string utf8Json)
        {
            utf8Json = string.Empty;
            if (bytes == null || bytes.Length < 2)
            {
                return false;
            }

            try
            {
                string text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
                if (!text.StartsWith("{", StringComparison.Ordinal))
                {
                    return false;
                }

                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                utf8Json = text;
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static IDictionary<string, object?>? TryReadMonoBehaviourDict(MonoBehaviour behaviour)
        {
            try
            {
                var raw = behaviour.ToType();
                return raw != null ? AsDictionary(raw) : null;
            }
            catch
            {
                return null;
            }
        }

        internal static IDictionary<string, object?>? AsDictionary(object? obj)
        {
            if (obj == null) return null;
            if (obj is IDictionary<string, object?> typed) return typed;
            if (obj is IDictionary dict)
            {
                var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (DictionaryEntry entry in dict)
                {
                    if (entry.Key != null)
                    {
                        result[entry.Key.ToString()!] = entry.Value;
                    }
                }
                return result;
            }
            return null;
        }

        internal static object? GetIgnoreCase(IDictionary<string, object?>? dict, string key)
        {
            if (dict == null) return null;
            if (dict.TryGetValue(key, out var value)) return value;
            foreach (var kv in dict)
            {
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    return kv.Value;
                }
            }
            return null;
        }

        internal static IReadOnlyList<object?>? ReadList(IDictionary<string, object?>? dict, string key)
        {
            var val = GetIgnoreCase(dict, key);
            if (val is IList list)
            {
                var items = new List<object?>(list.Count);
                foreach (var item in list) items.Add(item);
                return items;
            }
            return null;
        }

        internal static string ReadString(IDictionary<string, object?>? dict, string key, string fallback = "")
        {
            var val = GetIgnoreCase(dict, key);
            return val?.ToString() ?? fallback;
        }

        internal static double ReadDouble(IDictionary<string, object?>? dict, string key, double fallback)
        {
            var val = GetIgnoreCase(dict, key);
            if (val == null) return fallback;
            return val switch
            {
                double d => d,
                float f => f,
                int i => i,
                long l => l,
                decimal m => (double)m,
                string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => fallback
            };
        }

        internal static int ReadInt(IDictionary<string, object?>? dict, string key, int fallback)
        {
            var val = GetIgnoreCase(dict, key);
            if (val == null) return fallback;
            return val switch
            {
                int i => i,
                long l => (int)l,
                short s => s,
                byte b => b,
                float f => (int)f,
                double d => (int)d,
                string str when int.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => fallback
            };
        }

        internal static bool ReadBool(IDictionary<string, object?>? dict, string key, bool fallback)
        {
            var val = GetIgnoreCase(dict, key);
            if (val == null) return fallback;
            return val switch
            {
                bool b => b,
                int i => i != 0,
                byte b => b != 0,
                string s when bool.TryParse(s, out var parsed) => parsed,
                _ => fallback
            };
        }

        private static (double X, double Y) ReadVector2(IDictionary<string, object?>? dict, string key, (double X, double Y) fallback)
        {
            var vec = AsDictionary(GetIgnoreCase(dict, key));
            if (vec == null) return fallback;
            return (ReadDouble(vec, "x", fallback.X), ReadDouble(vec, "y", fallback.Y));
        }

        private static string MapBlendMode(object? raw)
        {
            if (raw is string str)
            {
                return str.Trim().ToLowerInvariant() switch
                {
                    "add" => "Add",
                    "multiply" => "Multiply",
                    "overwrite" => "Overwrite",
                    _ => "Add"
                };
            }

            int numeric = raw switch
            {
                int i => i,
                byte b => b,
                long l => (int)l,
                _ => 0
            };

            return numeric switch
            {
                0 => "Add",
                1 => "Multiply",
                2 => "Overwrite",
                _ => "Add"
            };
        }

        private static string MapPhysicsSourceType(object? raw)
        {
            if (raw is string str)
            {
                return str.Trim().ToLowerInvariant() switch
                {
                    "x" => "X",
                    "y" => "Y",
                    "angle" => "Angle",
                    _ => "X"
                };
            }

            int numeric = raw switch
            {
                int i => i,
                byte b => b,
                long l => (int)l,
                _ => 0
            };

            return numeric switch
            {
                0 => "X",
                1 => "Y",
                2 => "Angle",
                _ => "X"
            };
        }
    }
}
