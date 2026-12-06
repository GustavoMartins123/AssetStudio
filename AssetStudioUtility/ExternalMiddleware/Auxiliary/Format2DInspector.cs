#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AssetStudio.ExternalMiddleware.Auxiliary
{
    /// <summary>
    /// Pure-C# non-destructive inspector for optional external 2D middleware files:
    /// Spine 2D (JSON &amp; binary .skel), Live2D Cubism (.model3.json &amp; .moc3),
    /// and DragonBones (_ske.json &amp; _tex.json). Binary containers always preserve
    /// their exact raw bytes, SHA-256 digest, and header hex preview.
    /// </summary>
    public static class Format2DInspector
    {
        public static bool IsMoc3Header(ReadOnlySpan<byte> header)
        {
            return header.Length >= 4
                && header[0] == (byte)'M'
                && header[1] == (byte)'O'
                && header[2] == (byte)'C'
                && header[3] == (byte)'3';
        }

        public static bool TryProbeSpineBinaryHeader(
            ReadOnlySpan<byte> data,
            out string? runtimeVersion,
            out string? headerLayout,
            out float x,
            out float y,
            out float width,
            out float height,
            out bool hasBounds)
        {
            runtimeVersion = null;
            headerLayout = null;
            x = 0f;
            y = 0f;
            width = 0f;
            height = 0f;
            hasBounds = false;

            if (data.Length < 10)
            {
                return false;
            }

            // Layout A: Spine 4.x (8-byte hash followed by varint-prefixed version string)
            if (data.Length >= 12)
            {
                int pos = 8;
                if (TryReadSpineVarintString(data, ref pos, maxLength: 32, out string? v4)
                    && IsValidSpineVersionString(v4))
                {
                    runtimeVersion = v4;
                    headerLayout = "spine-4.x";
                    hasBounds = TryReadBigEndianBounds(data, pos, out x, out y, out width, out height);
                    return true;
                }
            }

            // Layout B: Spine 3.x (varint-prefixed hash string followed by varint-prefixed version string)
            {
                int pos = 0;
                if (TryReadSpineVarintString(data, ref pos, maxLength: 64, out string? hash3)
                    && IsPrintableAscii(hash3)
                    && TryReadSpineVarintString(data, ref pos, maxLength: 32, out string? v3)
                    && IsValidSpineVersionString(v3))
                {
                    runtimeVersion = v3;
                    headerLayout = "spine-3.x";
                    hasBounds = TryReadBigEndianBounds(data, pos, out x, out y, out width, out height);
                    return true;
                }
            }

            return false;
        }

        public static bool TryInspectSpineBinary(
            byte[] rawBytes,
            string fileName,
            ExternalResourceLimits? limits,
            out Format2DAssetSummary? summary,
            out string? error)
        {
            summary = null;
            error = null;
            ArgumentNullException.ThrowIfNull(rawBytes);

            limits ??= ExternalResourceLimits.Default;
            limits.EnsureWithinSizeLimit(rawBytes.Length, fileName);

            bool headerMatched = TryProbeSpineBinaryHeader(
                rawBytes,
                out string? version,
                out string? layout,
                out float x,
                out float y,
                out float width,
                out float height,
                out bool hasBounds);

            if (!headerMatched)
            {
                error = "Binary data did not match a recognized Spine .skel header.";
                return false;
            }

            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["headerLayout"] = layout ?? "unknown"
            };

            if (hasBounds)
            {
                metadata["boundsX"] = x.ToString("G", CultureInfo.InvariantCulture);
                metadata["boundsY"] = y.ToString("G", CultureInfo.InvariantCulture);
                metadata["boundsWidth"] = width.ToString("G", CultureInfo.InvariantCulture);
                metadata["boundsHeight"] = height.ToString("G", CultureInfo.InvariantCulture);
            }

            var diagnostics = new List<ExternalDiagnostic>
            {
                new(
                    "AUX_SPINE_BINARY_PRESERVED",
                    ExternalDiagnosticSeverity.Info,
                    $"Inspected Spine binary header (version '{version}', layout '{layout}') and preserved raw binary payload intact.",
                    fileName)
            };

            var preservation = BinarySafetyClassifier.CreatePreservationResult(
                rawBytes,
                fileName,
                "Spine binary (.skel) header inspected non-destructively; raw binary payload preserved intact.",
                detectedMagic: "SPINE_SKEL",
                diagnostics: diagnostics);

            summary = new Format2DAssetSummary
            {
                FormatKind = AuxiliaryFormatKind.Spine2D,
                FormatName = "Spine 2D Binary",
                RuntimeVersion = version,
                Metadata = metadata,
                IsBinaryContainer = true,
                BinaryPreservation = preservation,
                Diagnostics = diagnostics
            };
            return true;
        }

        public static bool TryInspectLive2DMoc3(
            byte[] rawBytes,
            string fileName,
            ExternalResourceLimits? limits,
            out Format2DAssetSummary? summary,
            out string? error)
        {
            summary = null;
            error = null;
            ArgumentNullException.ThrowIfNull(rawBytes);

            limits ??= ExternalResourceLimits.Default;
            limits.EnsureWithinSizeLimit(rawBytes.Length, fileName);

            if (rawBytes.Length < 6 || !IsMoc3Header(rawBytes))
            {
                error = "Binary data does not start with Live2D MOC3 signature.";
                return false;
            }

            byte formatVersion = rawBytes[4];
            byte bigEndianFlag = rawBytes[5];
            string versionLabel = formatVersion switch
            {
                1 => "Cubism 3.0 (moc3 v1)",
                2 => "Cubism 3.3 (moc3 v2)",
                3 => "Cubism 4.0 (moc3 v3)",
                4 => "Cubism 4.2 (moc3 v4)",
                5 => "Cubism 5.0 (moc3 v5)",
                _ => $"moc3 v{formatVersion}"
            };

            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["moc3VersionByte"] = formatVersion.ToString(CultureInfo.InvariantCulture),
                ["endianness"] = bigEndianFlag == 0 ? "little-endian" : "big-endian"
            };

            var diagnostics = new List<ExternalDiagnostic>
            {
                new(
                    "AUX_MOC3_BINARY_PRESERVED",
                    ExternalDiagnosticSeverity.Info,
                    $"Inspected Live2D MOC3 header ({versionLabel}) and preserved raw binary payload intact.",
                    fileName)
            };

            var preservation = BinarySafetyClassifier.CreatePreservationResult(
                rawBytes,
                fileName,
                "Live2D Cubism (.moc3) header inspected non-destructively; raw binary payload preserved intact.",
                detectedMagic: "MOC3",
                diagnostics: diagnostics);

            summary = new Format2DAssetSummary
            {
                FormatKind = AuxiliaryFormatKind.Live2DModel3,
                FormatName = "Live2D Cubism MOC3",
                RuntimeVersion = versionLabel,
                Metadata = metadata,
                IsBinaryContainer = true,
                BinaryPreservation = preservation,
                Diagnostics = diagnostics
            };
            return true;
        }

        public static bool TryInspectJson2D(
            ReadOnlySpan<byte> data,
            string fileName,
            ExternalResourceLimits? limits,
            out Format2DAssetSummary? summary,
            out string? error)
        {
            summary = null;
            error = null;
            limits ??= ExternalResourceLimits.Default;
            limits.EnsureWithinSizeLimit(data.Length, fileName);

            if (data.IsEmpty)
            {
                error = "2D JSON input is empty.";
                return false;
            }

            if (!BinarySafetyClassifier.IsSafeUtf8Text(data, out string? safetyError))
            {
                error = $"Refused to parse binary data as 2D JSON: {safetyError}";
                return false;
            }

            string text = BinarySafetyClassifier.DecodeStrictUtf8(data);
            int maxDepth = limits.MaxNestingDepth > 0 ? Math.Min(limits.MaxNestingDepth, 64) : 16;

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(text, new JsonDocumentOptions
                {
                    MaxDepth = maxDepth,
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });
            }
            catch (JsonException ex)
            {
                error = $"Invalid JSON syntax: {ex.Message}";
                return false;
            }

            using (doc)
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    error = "2D JSON root must be a JSON object.";
                    return false;
                }

                var root = doc.RootElement;

                if (TryParseSpineJson(root, limits, fileName, out summary))
                {
                    return true;
                }

                if (TryParseLive2DModel3Json(root, limits, fileName, out summary))
                {
                    return true;
                }

                if (TryParseDragonBonesSkeletonJson(root, limits, fileName, out summary))
                {
                    return true;
                }

                if (TryParseDragonBonesAtlasJson(root, limits, fileName, out summary))
                {
                    return true;
                }

                error = "JSON document does not match Spine 2D, Live2D Cubism Model3, or DragonBones schemas.";
                return false;
            }
        }

        private static bool TryParseSpineJson(
            JsonElement root,
            ExternalResourceLimits limits,
            string fileName,
            out Format2DAssetSummary? summary)
        {
            summary = null;
            if (!root.TryGetProperty("skeleton", out var skeleton) || skeleton.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            bool hasSpineVersion = skeleton.TryGetProperty("spine", out var spineProp) && spineProp.ValueKind == JsonValueKind.String;
            bool hasBones = root.TryGetProperty("bones", out var bonesProp) && bonesProp.ValueKind == JsonValueKind.Array;
            bool hasSlots = root.TryGetProperty("slots", out var slotsProp) && slotsProp.ValueKind == JsonValueKind.Array;
            bool hasSkins = root.TryGetProperty("skins", out var skinsProp)
                && (skinsProp.ValueKind == JsonValueKind.Array || skinsProp.ValueKind == JsonValueKind.Object);
            bool hasAnimations = root.TryGetProperty("animations", out var animsProp) && animsProp.ValueKind == JsonValueKind.Object;

            if (!hasSpineVersion && !(hasBones || hasSlots || hasSkins || hasAnimations))
            {
                return false;
            }

            int boneCount = hasBones ? bonesProp.GetArrayLength() : 0;
            int slotCount = hasSlots ? slotsProp.GetArrayLength() : 0;
            int animCount = hasAnimations ? CountObjectProperties(animsProp) : 0;
            int skinCount = 0;
            if (hasSkins)
            {
                skinCount = skinsProp.ValueKind == JsonValueKind.Array
                    ? skinsProp.GetArrayLength()
                    : CountObjectProperties(skinsProp);
            }

            limits.EnsureWithinEntryLimit((long)boneCount + slotCount + animCount + skinCount, fileName);

            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var textures = new List<string>();
            var companions = new List<string>();

            CopyScalarProperty(skeleton, "hash", metadata);
            CopyScalarProperty(skeleton, "x", metadata);
            CopyScalarProperty(skeleton, "y", metadata);
            CopyScalarProperty(skeleton, "width", metadata);
            CopyScalarProperty(skeleton, "height", metadata);
            CopyScalarProperty(skeleton, "fps", metadata);

            if (skeleton.TryGetProperty("images", out var imagesProp) && imagesProp.ValueKind == JsonValueKind.String)
            {
                string? imagesPath = imagesProp.GetString();
                if (!string.IsNullOrWhiteSpace(imagesPath))
                {
                    metadata["imagesPath"] = imagesPath;
                    textures.Add(imagesPath);
                }
            }

            if (skeleton.TryGetProperty("audio", out var audioProp) && audioProp.ValueKind == JsonValueKind.String)
            {
                string? audioPath = audioProp.GetString();
                if (!string.IsNullOrWhiteSpace(audioPath))
                {
                    metadata["audioPath"] = audioPath;
                    companions.Add(audioPath);
                }
            }

            summary = new Format2DAssetSummary
            {
                FormatKind = AuxiliaryFormatKind.Spine2D,
                FormatName = "Spine 2D JSON",
                RuntimeVersion = hasSpineVersion ? spineProp.GetString() : null,
                BoneCount = boneCount,
                SlotCount = slotCount,
                AnimationCount = animCount,
                SkinCount = skinCount,
                TextureReferences = textures,
                CompanionReferences = companions,
                Metadata = metadata,
                IsBinaryContainer = false
            };
            return true;
        }

        private static bool TryParseLive2DModel3Json(
            JsonElement root,
            ExternalResourceLimits limits,
            string fileName,
            out Format2DAssetSummary? summary)
        {
            summary = null;
            if (!root.TryGetProperty("FileReferences", out var fileRefs) || fileRefs.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            bool hasVersion = root.TryGetProperty("Version", out var versionProp) && versionProp.ValueKind == JsonValueKind.Number;
            bool hasMoc = fileRefs.TryGetProperty("Moc", out var mocProp) && mocProp.ValueKind == JsonValueKind.String;
            bool hasTextures = fileRefs.TryGetProperty("Textures", out var texProp) && texProp.ValueKind == JsonValueKind.Array;

            if (!hasVersion && !hasMoc && !hasTextures)
            {
                return false;
            }

            var textures = new List<string>();
            var companions = new List<string>();
            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            string? runtimeVersion = null;
            if (hasVersion && versionProp.TryGetInt32(out int verNum))
            {
                runtimeVersion = $"Cubism {verNum}";
                metadata["cubismVersion"] = verNum.ToString(CultureInfo.InvariantCulture);
            }

            if (hasMoc)
            {
                string? mocFile = mocProp.GetString();
                if (!string.IsNullOrWhiteSpace(mocFile))
                {
                    companions.Add(mocFile);
                    metadata["moc"] = mocFile;
                }
            }

            if (hasTextures)
            {
                foreach (var tex in texProp.EnumerateArray())
                {
                    if (tex.ValueKind == JsonValueKind.String)
                    {
                        string? t = tex.GetString();
                        if (!string.IsNullOrWhiteSpace(t))
                        {
                            textures.Add(t);
                        }
                    }
                }
            }

            AddStringCompanion(fileRefs, "Physics", companions, metadata, "physics");
            AddStringCompanion(fileRefs, "Pose", companions, metadata, "pose");
            AddStringCompanion(fileRefs, "DisplayInfo", companions, metadata, "displayInfo");
            AddStringCompanion(fileRefs, "UserData", companions, metadata, "userData");

            int expressionCount = 0;
            if (fileRefs.TryGetProperty("Expressions", out var exprProp) && exprProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var expr in exprProp.EnumerateArray())
                {
                    expressionCount++;
                    if (expr.ValueKind == JsonValueKind.Object
                        && expr.TryGetProperty("File", out var f)
                        && f.ValueKind == JsonValueKind.String)
                    {
                        string? path = f.GetString();
                        if (!string.IsNullOrWhiteSpace(path))
                        {
                            companions.Add(path);
                        }
                    }
                }
                metadata["expressionCount"] = expressionCount.ToString(CultureInfo.InvariantCulture);
            }

            int motionCount = 0;
            int motionGroupCount = 0;
            if (fileRefs.TryGetProperty("Motions", out var motionsProp) && motionsProp.ValueKind == JsonValueKind.Object)
            {
                foreach (var group in motionsProp.EnumerateObject())
                {
                    motionGroupCount++;
                    if (group.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var motion in group.Value.EnumerateArray())
                        {
                            motionCount++;
                            if (motion.ValueKind == JsonValueKind.Object
                                && motion.TryGetProperty("File", out var f)
                                && f.ValueKind == JsonValueKind.String)
                            {
                                string? path = f.GetString();
                                if (!string.IsNullOrWhiteSpace(path))
                                {
                                    companions.Add(path);
                                }
                            }
                        }
                    }
                }
                metadata["motionGroupCount"] = motionGroupCount.ToString(CultureInfo.InvariantCulture);
            }

            if (root.TryGetProperty("HitAreas", out var hitAreas) && hitAreas.ValueKind == JsonValueKind.Array)
            {
                metadata["hitAreaCount"] = hitAreas.GetArrayLength().ToString(CultureInfo.InvariantCulture);
            }

            if (root.TryGetProperty("Groups", out var groups) && groups.ValueKind == JsonValueKind.Array)
            {
                metadata["groupCount"] = groups.GetArrayLength().ToString(CultureInfo.InvariantCulture);
            }

            limits.EnsureWithinEntryLimit((long)textures.Count + companions.Count + motionCount, fileName);

            summary = new Format2DAssetSummary
            {
                FormatKind = AuxiliaryFormatKind.Live2DModel3,
                FormatName = "Live2D Cubism Model3",
                RuntimeVersion = runtimeVersion,
                AnimationCount = motionCount,
                TextureReferences = textures,
                CompanionReferences = companions,
                Metadata = metadata,
                IsBinaryContainer = false
            };
            return true;
        }

        private static bool TryParseDragonBonesSkeletonJson(
            JsonElement root,
            ExternalResourceLimits limits,
            string fileName,
            out Format2DAssetSummary? summary)
        {
            summary = null;
            if (!root.TryGetProperty("armature", out var armatures) || armatures.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            int armatureCount = armatures.GetArrayLength();
            int boneCount = 0;
            int slotCount = 0;
            int animCount = 0;
            int skinCount = 0;

            foreach (var arm in armatures.EnumerateArray())
            {
                if (arm.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (arm.TryGetProperty("bone", out var b) && b.ValueKind == JsonValueKind.Array)
                {
                    boneCount += b.GetArrayLength();
                }

                if (arm.TryGetProperty("slot", out var s) && s.ValueKind == JsonValueKind.Array)
                {
                    slotCount += s.GetArrayLength();
                }

                if (arm.TryGetProperty("animation", out var a) && a.ValueKind == JsonValueKind.Array)
                {
                    animCount += a.GetArrayLength();
                }

                if (arm.TryGetProperty("skin", out var sk) && sk.ValueKind == JsonValueKind.Array)
                {
                    skinCount += sk.GetArrayLength();
                }
            }

            limits.EnsureWithinEntryLimit((long)armatureCount + boneCount + slotCount + animCount + skinCount, fileName);

            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["armatureCount"] = armatureCount.ToString(CultureInfo.InvariantCulture)
            };

            string? version = null;
            if (root.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String)
            {
                version = v.GetString();
            }

            CopyScalarProperty(root, "name", metadata);
            CopyScalarProperty(root, "frameRate", metadata);
            CopyScalarProperty(root, "compatibleVersion", metadata);
            CopyScalarProperty(root, "isGlobal", metadata);

            summary = new Format2DAssetSummary
            {
                FormatKind = AuxiliaryFormatKind.DragonBones,
                FormatName = "DragonBones Skeleton",
                RuntimeVersion = version,
                BoneCount = boneCount,
                SlotCount = slotCount,
                AnimationCount = animCount,
                SkinCount = skinCount,
                Metadata = metadata,
                IsBinaryContainer = false
            };
            return true;
        }

        private static bool TryParseDragonBonesAtlasJson(
            JsonElement root,
            ExternalResourceLimits limits,
            string fileName,
            out Format2DAssetSummary? summary)
        {
            summary = null;
            if (!root.TryGetProperty("SubTexture", out var subTextures) || subTextures.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            int subCount = subTextures.GetArrayLength();
            limits.EnsureWithinEntryLimit(subCount, fileName);

            var textures = new List<string>();
            if (root.TryGetProperty("imagePath", out var imgProp) && imgProp.ValueKind == JsonValueKind.String)
            {
                string? img = imgProp.GetString();
                if (!string.IsNullOrWhiteSpace(img))
                {
                    textures.Add(img);
                }
            }

            var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["subTextureCount"] = subCount.ToString(CultureInfo.InvariantCulture)
            };
            CopyScalarProperty(root, "name", metadata);
            CopyScalarProperty(root, "width", metadata);
            CopyScalarProperty(root, "height", metadata);

            summary = new Format2DAssetSummary
            {
                FormatKind = AuxiliaryFormatKind.DragonBones,
                FormatName = "DragonBones Texture Atlas",
                SlotCount = subCount,
                TextureReferences = textures,
                Metadata = metadata,
                IsBinaryContainer = false
            };
            return true;
        }

        private static int CountObjectProperties(JsonElement obj)
        {
            int count = 0;
            foreach (var _ in obj.EnumerateObject())
            {
                count++;
            }
            return count;
        }

        private static void CopyScalarProperty(JsonElement obj, string propName, Dictionary<string, string> target)
        {
            if (!obj.TryGetProperty(propName, out var prop))
            {
                return;
            }

            string? value = prop.ValueKind switch
            {
                JsonValueKind.String => prop.GetString(),
                JsonValueKind.Number => prop.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => null
            };

            if (!string.IsNullOrWhiteSpace(value))
            {
                target[propName] = value;
            }
        }

        private static void AddStringCompanion(
            JsonElement obj,
            string propName,
            List<string> companions,
            Dictionary<string, string> metadata,
            string metadataKey)
        {
            if (obj.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                string? value = prop.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    companions.Add(value);
                    metadata[metadataKey] = value;
                }
            }
        }

        private static bool TryReadSpineVarintString(ReadOnlySpan<byte> data, ref int pos, int maxLength, out string? result)
        {
            result = null;
            if (!TryReadVarint32(data, ref pos, out int byteLenPlusOne))
            {
                return false;
            }

            if (byteLenPlusOne == 0)
            {
                result = null;
                return true;
            }

            int byteLen = byteLenPlusOne - 1;
            if (byteLen < 0 || byteLen > maxLength || pos + byteLen > data.Length)
            {
                return false;
            }

            result = Encoding.UTF8.GetString(data.Slice(pos, byteLen));
            pos += byteLen;
            return true;
        }

        private static bool TryReadVarint32(ReadOnlySpan<byte> data, ref int pos, out int value)
        {
            value = 0;
            int shift = 0;
            for (int i = 0; i < 5; i++)
            {
                if (pos >= data.Length)
                {
                    return false;
                }

                byte b = data[pos++];
                value |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    return true;
                }
                shift += 7;
            }

            return false;
        }

        private static bool IsValidSpineVersionString(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate) || candidate.Length < 3 || candidate.Length > 24)
            {
                return false;
            }

            int dots = 0;
            bool lastWasDot = true;
            for (int i = 0; i < candidate.Length; i++)
            {
                char ch = candidate[i];
                if (ch == '.')
                {
                    if (lastWasDot)
                    {
                        return false;
                    }
                    dots++;
                    lastWasDot = true;
                }
                else if (ch >= '0' && ch <= '9')
                {
                    lastWasDot = false;
                }
                else if (ch == '-' && dots >= 1 && !lastWasDot)
                {
                    // Allow pre-release suffix like 4.2.0-beta
                    for (int j = i + 1; j < candidate.Length; j++)
                    {
                        char suffix = candidate[j];
                        if (!char.IsLetterOrDigit(suffix) && suffix != '.' && suffix != '-')
                        {
                            return false;
                        }
                    }
                    return true;
                }
                else
                {
                    return false;
                }
            }

            return dots >= 1 && !lastWasDot;
        }

        private static bool IsPrintableAscii(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return true;
            }

            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                if (ch < 0x20 || ch > 0x7E)
                {
                    return false;
                }
            }
            return true;
        }

        private static bool TryReadBigEndianBounds(
            ReadOnlySpan<byte> data,
            int pos,
            out float x,
            out float y,
            out float width,
            out float height)
        {
            x = 0f;
            y = 0f;
            width = 0f;
            height = 0f;

            if (pos + 16 > data.Length)
            {
                return false;
            }

            float bx = BinaryPrimitives.ReadSingleBigEndian(data.Slice(pos, 4));
            float by = BinaryPrimitives.ReadSingleBigEndian(data.Slice(pos + 4, 4));
            float bw = BinaryPrimitives.ReadSingleBigEndian(data.Slice(pos + 8, 4));
            float bh = BinaryPrimitives.ReadSingleBigEndian(data.Slice(pos + 12, 4));

            if (!float.IsFinite(bx) || !float.IsFinite(by) || !float.IsFinite(bw) || !float.IsFinite(bh))
            {
                return false;
            }

            if (bw < 0f || bh < 0f || Math.Abs(bx) > 1e7f || Math.Abs(by) > 1e7f || bw > 1e7f || bh > 1e7f)
            {
                return false;
            }

            x = bx;
            y = by;
            width = bw;
            height = bh;
            return true;
        }
    }
}
