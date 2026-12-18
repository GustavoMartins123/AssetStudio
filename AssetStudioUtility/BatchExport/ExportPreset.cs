#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AssetStudio.Interchange;

namespace AssetStudio.BatchExport
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ExportDirectoryLayout
    {
        Flat,
        ByType,
        ByContainer,
        BySourceFile,
        Template
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ExportCollisionPolicy
    {
        Suffix,
        PathIdSuffix,
        Skip,
        Overwrite,
        Fail
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ExportOverwritePolicy
    {
        SkipValidResume,
        OverwriteAll,
        SkipExisting,
        FailOnExisting
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum SpriteMetadataFormat
    {
        Json = 0,
        Csv = 1,
        TexturePackerJson = 2
    }

    public sealed class UsdExportPresetOptions
    {
        public bool UpAxisZ { get; set; }
        public float MetersPerUnit { get; set; } = 1.0f;
        public bool EmbedTextures { get; set; } = true;
        public bool IncludeNormals { get; set; } = true;
        public bool IncludeUvs { get; set; } = true;
        public bool IncludeVertexColors { get; set; } = true;
        public bool IncludeMaterials { get; set; } = true;
        public bool ValidateOutput { get; set; } = true;

        public UsdExportPresetOptions Clone() => new()
        {
            UpAxisZ = UpAxisZ,
            MetersPerUnit = MetersPerUnit,
            EmbedTextures = EmbedTextures,
            IncludeNormals = IncludeNormals,
            IncludeUvs = IncludeUvs,
            IncludeVertexColors = IncludeVertexColors,
            IncludeMaterials = IncludeMaterials,
            ValidateOutput = ValidateOutput
        };

        public UsdExportOptions ToUsdExportOptions(float scaleFactor = 1.0f) => new()
        {
            UpAxis = UpAxisZ ? UpAxisKind.ZUp : UpAxisKind.YUp,
            MetersPerUnit = float.IsFinite(MetersPerUnit) && MetersPerUnit > 0f ? MetersPerUnit : 1.0f,
            ScaleFactor = scaleFactor,
            IncludeNormals = IncludeNormals,
            IncludeUvs = IncludeUvs,
            IncludeVertexColors = IncludeVertexColors,
            IncludeMaterials = IncludeMaterials,
            EmbedTexturesInUsdz = EmbedTextures,
            WriteExternalTexturesForUsda = EmbedTextures
        };
    }

    public sealed class ExportFormatOptions
    {
        public ImageFormat ImageFormat { get; set; } = ImageFormat.Png;
        public int WebpQuality { get; set; } = 90;
        public bool WebpLossless { get; set; }
        public ModelExportFormat ModelFormat { get; set; } = ModelExportFormat.Glb;
        public Fsb5ExportMode AudioExportMode { get; set; } = Fsb5ExportMode.Decode;
        public bool RestoreTextAssetExtension { get; set; } = true;
        public bool UnpackNormalMaps { get; set; } = true;
        public string? AssembliesDirectory { get; set; }
        public bool ValidateModels { get; set; } = true;
        public string? ModelProfileName { get; set; }
        public bool ExportSpriteAtlasMetadata { get; set; }
        public List<SpriteMetadataFormat> SpriteMetadataFormats { get; set; } = new() { SpriteMetadataFormat.Json };
        public bool ExportSpriteAtlasImages { get; set; } = true;
        public UsdExportPresetOptions? UsdOptions { get; set; }

        public ExportFormatOptions Clone() => new()
        {
            ImageFormat = ImageFormat,
            WebpQuality = WebpQuality,
            WebpLossless = WebpLossless,
            ModelFormat = ModelFormat,
            AudioExportMode = AudioExportMode,
            RestoreTextAssetExtension = RestoreTextAssetExtension,
            UnpackNormalMaps = UnpackNormalMaps,
            AssembliesDirectory = AssembliesDirectory,
            ValidateModels = ValidateModels,
            ModelProfileName = ModelProfileName,
            ExportSpriteAtlasMetadata = ExportSpriteAtlasMetadata,
            SpriteMetadataFormats = SpriteMetadataFormats != null
                ? new List<SpriteMetadataFormat>(SpriteMetadataFormats)
                : new List<SpriteMetadataFormat> { SpriteMetadataFormat.Json },
            ExportSpriteAtlasImages = ExportSpriteAtlasImages,
            UsdOptions = UsdOptions?.Clone()
        };
    }

    public sealed class ExportPathLayoutOptions
    {
        public ExportDirectoryLayout Layout { get; set; } = ExportDirectoryLayout.ByType;
        public string? Template { get; set; }
        public bool IncludePathIdInName { get; set; }
        public ExportCollisionPolicy CollisionPolicy { get; set; } = ExportCollisionPolicy.Suffix;
        public bool? CaseSensitivePaths { get; set; }
        public int MaxSegmentLength { get; set; } = 120;

        public ExportPathLayoutOptions Clone() => new()
        {
            Layout = Layout,
            Template = Template,
            IncludePathIdInName = IncludePathIdInName,
            CollisionPolicy = CollisionPolicy,
            CaseSensitivePaths = CaseSensitivePaths,
            MaxSegmentLength = MaxSegmentLength
        };
    }

    public sealed class ExportExecutionPolicy
    {
        public ExportOverwritePolicy OverwritePolicy { get; set; } = ExportOverwritePolicy.SkipValidResume;
        public bool ResumeEnabled { get; set; } = true;
        public bool VerifyChecksumsOnResume { get; set; } = true;
        public string ManifestFileName { get; set; } = "batch-export-manifest.json";
        public bool DryRun { get; set; }
        public bool ContinueOnError { get; set; } = true;
        public int ManifestCheckpointInterval { get; set; } = 64;
        public bool ComputeSourceChecksums { get; set; } = true;
        public bool FailOnModelValidationError { get; set; }

        public ExportExecutionPolicy Clone() => new()
        {
            OverwritePolicy = OverwritePolicy,
            ResumeEnabled = ResumeEnabled,
            VerifyChecksumsOnResume = VerifyChecksumsOnResume,
            ManifestFileName = ManifestFileName,
            DryRun = DryRun,
            ContinueOnError = ContinueOnError,
            ManifestCheckpointInterval = ManifestCheckpointInterval,
            ComputeSourceChecksums = ComputeSourceChecksums,
            FailOnModelValidationError = FailOnModelValidationError
        };
    }

    /// <summary>
    /// Versioned, JSON-serializable batch export preset shared across core libraries, UseCases, CLI, and GUI.
    /// Supports deterministic migration from schemaVersion 1 to <see cref="CurrentSchemaVersion"/>.
    /// </summary>
    public sealed class ExportPreset
    {
        public const int CurrentSchemaVersion = 2;

        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        public static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter() }
        };

        public int SchemaVersion { get; set; } = CurrentSchemaVersion;
        public string Name { get; set; } = "default";
        public string Description { get; set; } = string.Empty;
        public ExportFormatOptions Format { get; set; } = new();
        public ExportPathLayoutOptions PathLayout { get; set; } = new();
        public ExportFilterSpec Filter { get; set; } = new();
        public ExportExecutionPolicy Execution { get; set; } = new();

        [JsonIgnore]
        public int? MigratedFromSchemaVersion { get; private set; }

        public static ExportPreset CreateDefault() => new()
        {
            SchemaVersion = CurrentSchemaVersion,
            Name = "default",
            Description = "Deterministic type-grouped batch export with resumable checksum manifest."
        };

        public static ExportPreset CreateByContainer() => new()
        {
            SchemaVersion = CurrentSchemaVersion,
            Name = "by-container",
            Description = "Preserves Unity container directory hierarchy with deterministic collision resolution.",
            PathLayout = new ExportPathLayoutOptions
            {
                Layout = ExportDirectoryLayout.ByContainer,
                CollisionPolicy = ExportCollisionPolicy.Suffix
            }
        };

        public static ExportPreset CreateFlat() => new()
        {
            SchemaVersion = CurrentSchemaVersion,
            Name = "flat",
            Description = "Flat output directory with deterministic PathID collision resolution.",
            PathLayout = new ExportPathLayoutOptions
            {
                Layout = ExportDirectoryLayout.Flat,
                CollisionPolicy = ExportCollisionPolicy.PathIdSuffix
            }
        };

        public static ExportPreset CreateInterchangeGlbValidated() => new()
        {
            SchemaVersion = CurrentSchemaVersion,
            Name = "interchange-glb-validated",
            Description = "Validated glTF 2.0 binary (GLB) interchange export with automatic structural validation.",
            Format = new ExportFormatOptions
            {
                ModelFormat = ModelExportFormat.Glb,
                ModelProfileName = ModelExportProfile.GameEngineGodot.Name,
                ValidateModels = true
            },
            Filter = new ExportFilterSpec
            {
                IncludeTypes = new List<ClassIDType>
                {
                    ClassIDType.Animator,
                    ClassIDType.Mesh,
                    ClassIDType.Material,
                    ClassIDType.Texture2D
                }
            }
        };

        public static ExportPreset CreateInterchangeFbxValidated() => new()
        {
            SchemaVersion = CurrentSchemaVersion,
            Name = "interchange-fbx-validated",
            Description = "Validated binary FBX 7400 interchange export (Blender Z-up meters) with structural validation.",
            Format = new ExportFormatOptions
            {
                ModelFormat = ModelExportFormat.Fbx,
                ModelProfileName = ModelExportProfile.ModelingBlender.Name,
                ValidateModels = true
            },
            Filter = new ExportFilterSpec
            {
                IncludeTypes = new List<ClassIDType>
                {
                    ClassIDType.Animator,
                    ClassIDType.Mesh,
                    ClassIDType.Material,
                    ClassIDType.Texture2D
                }
            }
        };

        public static ExportPreset CreateSpriteAtlasStructured() => new()
        {
            SchemaVersion = CurrentSchemaVersion,
            Name = "sprite-atlas-structured",
            Description = "Structured Sprite and SpriteAtlas export with JSON, CSV, and TexturePacker JSON metadata.",
            Format = new ExportFormatOptions
            {
                ImageFormat = ImageFormat.Png,
                ExportSpriteAtlasMetadata = true,
                ExportSpriteAtlasImages = true,
                SpriteMetadataFormats = new List<SpriteMetadataFormat>
                {
                    SpriteMetadataFormat.Json,
                    SpriteMetadataFormat.Csv,
                    SpriteMetadataFormat.TexturePackerJson
                }
            },
            Filter = new ExportFilterSpec
            {
                IncludeTypes = new List<ClassIDType>
                {
                    ClassIDType.SpriteAtlas,
                    ClassIDType.Sprite
                }
            }
        };

        public static ExportPreset CreateInterchangeUsdzEvaluation() => new()
        {
            SchemaVersion = CurrentSchemaVersion,
            Name = "interchange-usdz-evaluation",
            Description = "Uncompressed 64-byte aligned USDZ export with honest capability assessment and structural validation.",
            Format = new ExportFormatOptions
            {
                ModelFormat = ModelExportFormat.Usdz,
                ModelProfileName = ModelExportProfile.VisualizationUsdz.Name,
                ValidateModels = true,
                UsdOptions = new UsdExportPresetOptions
                {
                    UpAxisZ = false,
                    MetersPerUnit = 1.0f,
                    EmbedTextures = true,
                    IncludeNormals = true,
                    IncludeUvs = true,
                    IncludeVertexColors = true,
                    IncludeMaterials = true,
                    ValidateOutput = true
                }
            },
            Filter = new ExportFilterSpec
            {
                IncludeTypes = new List<ClassIDType>
                {
                    ClassIDType.Animator,
                    ClassIDType.Mesh
                }
            }
        };

        public ExportPreset Clone() => new()
        {
            SchemaVersion = SchemaVersion,
            Name = Name,
            Description = Description,
            Format = Format?.Clone() ?? new ExportFormatOptions(),
            PathLayout = PathLayout?.Clone() ?? new ExportPathLayoutOptions(),
            Filter = Filter?.Clone() ?? new ExportFilterSpec(),
            Execution = Execution?.Clone() ?? new ExportExecutionPolicy(),
            MigratedFromSchemaVersion = MigratedFromSchemaVersion
        };

        public IReadOnlyList<string> Validate()
        {
            var errors = new List<string>();
            if (SchemaVersion < 1 || SchemaVersion > CurrentSchemaVersion)
            {
                errors.Add($"Unsupported preset schemaVersion '{SchemaVersion}'. Supported range: 1..{CurrentSchemaVersion}.");
            }

            if (string.IsNullOrWhiteSpace(Name))
            {
                errors.Add("Preset name must not be empty.");
            }

            if (Format == null)
            {
                errors.Add("Preset format options are required.");
            }
            else
            {
                if (Format.WebpQuality < 1 || Format.WebpQuality > 100)
                {
                    errors.Add($"WebP quality '{Format.WebpQuality}' must be between 1 and 100.");
                }

                if (!string.IsNullOrWhiteSpace(Format.ModelProfileName)
                    && !ModelExportProfile.TryGetByName(Format.ModelProfileName, out _))
                {
                    errors.Add($"Unknown ModelProfileName '{Format.ModelProfileName}'.");
                }

                if (Format.UsdOptions != null
                    && (!float.IsFinite(Format.UsdOptions.MetersPerUnit) || Format.UsdOptions.MetersPerUnit <= 0f))
                {
                    errors.Add($"UsdOptions.MetersPerUnit '{Format.UsdOptions.MetersPerUnit}' must be finite and positive.");
                }
            }

            if (PathLayout == null)
            {
                errors.Add("Preset path layout options are required.");
            }
            else
            {
                if (PathLayout.MaxSegmentLength < 16 || PathLayout.MaxSegmentLength > 240)
                {
                    errors.Add($"MaxSegmentLength '{PathLayout.MaxSegmentLength}' must be between 16 and 240.");
                }

                if (PathLayout.Layout == ExportDirectoryLayout.Template && string.IsNullOrWhiteSpace(PathLayout.Template))
                {
                    errors.Add("Template layout requires a non-empty PathLayout.Template pattern.");
                }
            }

            if (Execution == null)
            {
                errors.Add("Preset execution policy is required.");
            }
            else
            {
                if (string.IsNullOrWhiteSpace(Execution.ManifestFileName))
                {
                    errors.Add("Execution.ManifestFileName must not be empty.");
                }

                if (Execution.ManifestCheckpointInterval < 0)
                {
                    errors.Add($"Execution.ManifestCheckpointInterval '{Execution.ManifestCheckpointInterval}' cannot be negative.");
                }
            }

            if (Filter != null)
            {
                Filter.Validate(errors);
            }

            return errors;
        }

        public void EnsureValid()
        {
            var errors = Validate();
            if (errors.Count > 0)
            {
                throw new InvalidDataException("Invalid export preset: " + string.Join("; ", errors));
            }
        }

        /// <summary>
        /// Deterministically migrates a loaded preset from an older supported schema version to <see cref="CurrentSchemaVersion"/>.
        /// </summary>
        public static ExportPreset MigrateToCurrentSchema(ExportPreset preset, out int originalSchemaVersion)
        {
            ArgumentNullException.ThrowIfNull(preset);
            originalSchemaVersion = preset.SchemaVersion;
            if (originalSchemaVersion < 1 || originalSchemaVersion > CurrentSchemaVersion)
            {
                throw new InvalidDataException($"Unsupported preset schemaVersion '{originalSchemaVersion}'. Supported range: 1..{CurrentSchemaVersion}.");
            }

            preset.Format ??= new ExportFormatOptions();
            preset.PathLayout ??= new ExportPathLayoutOptions();
            preset.Filter ??= new ExportFilterSpec();
            preset.Execution ??= new ExportExecutionPolicy();

            if (originalSchemaVersion == 1)
            {
                preset.MigratedFromSchemaVersion = 1;
                preset.SchemaVersion = CurrentSchemaVersion;
                if (preset.Format.SpriteMetadataFormats == null || preset.Format.SpriteMetadataFormats.Count == 0)
                {
                    preset.Format.SpriteMetadataFormats = new List<SpriteMetadataFormat> { SpriteMetadataFormat.Json };
                }
                if (preset.Execution.ManifestCheckpointInterval < 0)
                {
                    preset.Execution.ManifestCheckpointInterval = 64;
                }
            }
            else
            {
                if (preset.Format.SpriteMetadataFormats == null || preset.Format.SpriteMetadataFormats.Count == 0)
                {
                    preset.Format.SpriteMetadataFormats = new List<SpriteMetadataFormat> { SpriteMetadataFormat.Json };
                }
            }

            return preset;
        }

        /// <summary>
        /// Computes a deterministic SHA-256 fingerprint of the format and layout options that affect exported output bytes or paths.
        /// Used during resumable runs to detect when a previously exported output is no longer valid for the current options.
        /// </summary>
        public string ComputeOptionsFingerprint()
        {
            var fmt = Format ?? new ExportFormatOptions();
            var layout = PathLayout ?? new ExportPathLayoutOptions();

            string spriteFormatsToken = fmt.SpriteMetadataFormats == null || fmt.SpriteMetadataFormats.Count == 0
                ? "Json"
                : string.Join(",", fmt.SpriteMetadataFormats.Distinct().OrderBy(static x => (int)x).Select(static x => x.ToString()));

            var usd = fmt.UsdOptions;
            string usdToken = usd == null
                ? "default"
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"z={usd.UpAxisZ},mpu={usd.MetersPerUnit:0.######},emb={usd.EmbedTextures},n={usd.IncludeNormals},uv={usd.IncludeUvs},vc={usd.IncludeVertexColors},m={usd.IncludeMaterials},val={usd.ValidateOutput}");

            var canonical = string.Join(
                "|",
                $"schema={SchemaVersion.ToString(CultureInfo.InvariantCulture)}",
                "typeTreeJson=2",
                $"img={fmt.ImageFormat}",
                $"webpQ={fmt.WebpQuality.ToString(CultureInfo.InvariantCulture)}",
                $"webpLossless={fmt.WebpLossless}",
                $"model={fmt.ModelFormat}",
                $"modelProfile={fmt.ModelProfileName ?? string.Empty}",
                $"validateModels={fmt.ValidateModels}",
                $"audio={fmt.AudioExportMode}",
                $"restoreExt={fmt.RestoreTextAssetExtension}",
                $"unpackNormal={fmt.UnpackNormalMaps}",
                $"spriteMeta={fmt.ExportSpriteAtlasMetadata}",
                $"spriteMetaFormats={spriteFormatsToken}",
                $"spriteAtlasImages={fmt.ExportSpriteAtlasImages}",
                $"usd={usdToken}",
                $"layout={layout.Layout}",
                $"template={layout.Template ?? string.Empty}",
                $"includePathId={layout.IncludePathIdInName}",
                $"collision={layout.CollisionPolicy}",
                $"caseSensitive={(layout.CaseSensitivePaths.HasValue ? layout.CaseSensitivePaths.Value.ToString() : "host")}",
                $"maxSeg={layout.MaxSegmentLength.ToString(CultureInfo.InvariantCulture)}");

            return Convert.ToHexStringLower(SHA256.HashData(Utf8NoBom.GetBytes(canonical)));
        }

        public string ToJson()
        {
            EnsureValid();
            return JsonSerializer.Serialize(this, JsonOptions);
        }

        public static ExportPreset FromJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                throw new InvalidDataException("Preset JSON content is empty.");
            }

            ExportPreset? preset;
            try
            {
                preset = JsonSerializer.Deserialize<ExportPreset>(json, JsonOptions);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"Failed to parse export preset JSON: {ex.Message}", ex);
            }

            if (preset == null)
            {
                throw new InvalidDataException("Preset JSON deserialized to null.");
            }

            MigrateToCurrentSchema(preset, out _);
            preset.EnsureValid();
            return preset;
        }

        public static ExportPreset LoadFromFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("Preset file path must not be empty.", nameof(filePath));
            }

            string fullPath = Path.GetFullPath(filePath);
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException($"Preset file not found: {fullPath}", fullPath);
            }

            return FromJson(File.ReadAllText(fullPath, Encoding.UTF8));
        }

        public void SaveToFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("Preset file path must not be empty.", nameof(filePath));
            }

            string json = ToJson();
            string fullPath = Path.GetFullPath(filePath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tmpPath = fullPath + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(tmpPath, json, Utf8NoBom);
                File.Move(tmpPath, fullPath, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tmpPath))
                    {
                        File.Delete(tmpPath);
                    }
                }
                catch
                {
                }
                throw;
            }
        }
    }
}
