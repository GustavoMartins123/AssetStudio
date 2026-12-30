#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.ViewModels;
using UnityObject = AssetStudio.Object;

namespace AssetStudio.Avalonia.Services.Preview.Providers
{
    public enum MaterialPreviewRenderTier
    {
        NativeShader = 0,
        HdrpLit = 1,
        InteractivePbr = 2,
        TextSummary = 3
    }

    public enum ShaderPreviewRenderTier
    {
        NativeShader = 0,
        PbrDefaults = 1,
        ShaderLabDisassembly = 2
    }

    public sealed record MaterialPreviewPresentationPayload(
        string MaterialName,
        string ShaderName,
        MaterialPreviewRenderTier RenderTier,
        PreviewSurfaceKind SurfaceKind,
        string? PooledDeviceBackendName,
        long? PooledDeviceInstanceId,
        int CustomRenderQueue,
        int TextureSlotCount,
        int FloatPropertyCount,
        int ColorPropertyCount,
        int KeywordCount,
        IReadOnlyList<string> FallbackChain,
        string SummaryText);

    public sealed record ShaderPreviewPresentationPayload(
        string ShaderName,
        ShaderPreviewRenderTier RenderTier,
        PreviewSurfaceKind SurfaceKind,
        string? PooledDeviceBackendName,
        long? PooledDeviceInstanceId,
        int CompiledPlatformCount,
        int PropertyCount,
        IReadOnlyList<string> FallbackChain,
        string SummaryOrDisassemblyText);

    public sealed record ComputeShaderPreviewPresentationPayload(
        string Name,
        bool InspectionSucceeded,
        bool IsIncludeOnly,
        int PlatformCount,
        int UniqueVariantCount,
        IReadOnlyList<string> Diagnostics,
        ComputeShaderInspectionReport? Report,
        string SummaryText);

    public sealed class PooledShaderSurfaceActiveHandle : IPreviewActiveHandle
    {
        private readonly object _sync = new();
        private readonly SharedPreviewDeviceLease? _deviceLease;
        private readonly PreviewMemorySnapshot _memory;
        private readonly Dictionary<string, object?> _liveOverrides = new(StringComparer.Ordinal);
        private bool _isSuspended;
        private int _disposed;

        public PooledShaderSurfaceActiveHandle(
            string providerId,
            PreviewSurfaceKind surfaceKind,
            SharedPreviewDeviceLease? deviceLease,
            PreviewMemorySnapshot memory)
        {
            ProviderId = providerId;
            SurfaceKind = surfaceKind;
            _deviceLease = deviceLease;
            _memory = memory;
        }

        public string ProviderId { get; }
        public PreviewSurfaceKind SurfaceKind { get; }
        public SharedPreviewDeviceLease? DeviceLease => _deviceLease;
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
        public bool IsSuspended { get { lock (_sync) { return _isSuspended; } } }

        internal void ApplyLiveOverride(string key, object? value)
        {
            lock (_sync)
            {
                if (!IsDisposed && !string.IsNullOrWhiteSpace(key))
                {
                    _liveOverrides[key] = value;
                }
            }
        }

        public void Suspend()
        {
            lock (_sync)
            {
                if (!IsDisposed)
                {
                    _isSuspended = true;
                }
            }
        }

        public void Resume()
        {
            lock (_sync)
            {
                if (!IsDisposed)
                {
                    _isSuspended = false;
                }
            }
        }

        public PreviewMemorySnapshot CaptureMemorySnapshot() =>
            IsDisposed ? PreviewMemorySnapshot.Zero : _memory;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                _deviceLease?.Dispose();
            }
            catch
            {
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    public sealed class MaterialPreviewProvider : IIncrementalPreviewProvider
    {
        public const string DefaultProviderId = "builtin.material";
        public const string ForceInteractivePbrOptionKey = "ForceInteractivePbr";
        public const string ForceTextSummaryOptionKey = "ForceTextSummary";

        private static readonly IReadOnlyList<string> StandardFallbackChain = new[]
        {
            "NativeShader",
            "HdrpLit",
            "InteractivePbr",
            "TextSummary"
        };

        private static readonly IReadOnlySet<ClassIDType> SupportedIds = new HashSet<ClassIDType>
        {
            ClassIDType.Material
        };

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "Material Preview",
            Priority: 100,
            SupportedClassIds: SupportedIds,
            PrimarySurface: PreviewSurfaceKind.Shader,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: true,
            SupportsSuspension: true,
            FallbackAllowed: true);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (context.EffectiveClassId != ClassIDType.Material)
            {
                return PreviewCapabilityVerdict.Unsupported("Asset is not a Material.");
            }

            return PreviewCapabilityVerdict.Supported(specificity: 100, reason: "Built-in Material preview with native/HDRP/PBR/text fallback chain.");
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var deps = new List<UnityObject>();
            var pinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (context.Request.AssetObject is Material material)
            {
                if (material.assetsFile?.fileName is { Length: > 0 } matFile)
                {
                    pinned.Add(matFile);
                }

                if (material.m_Shader != null && material.m_Shader.TryGet(out var shader) && shader != null)
                {
                    deps.Add(shader);
                    if (shader.assetsFile?.fileName is { Length: > 0 } shaderFile)
                    {
                        pinned.Add(shaderFile);
                    }
                }

                bool skipEagerTextures = context.PreferInteractiveHostDecode
                    || ReadBoolOption(context, ForceTextSummaryOptionKey);
                if (!skipEagerTextures && material.m_SavedProperties?.m_TexEnvs != null)
                {
                    var seen = new HashSet<UnityObject>(ReferenceEqualityComparer.Instance);
                    for (int i = 0; i < material.m_SavedProperties.m_TexEnvs.Length; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var texPtr = material.m_SavedProperties.m_TexEnvs[i].Value?.m_Texture;
                        if (texPtr != null && texPtr.TryGet(out var tex) && tex != null && seen.Add(tex))
                        {
                            deps.Add(tex);
                            if (tex.assetsFile?.fileName is { Length: > 0 } texFile)
                            {
                                pinned.Add(texFile);
                            }
                        }
                    }
                }
            }

            return ValueTask.FromResult(deps.Count == 0 && pinned.Count == 0
                ? PreviewDependencyBundle.Empty
                : new PreviewDependencyBundle(deps, pinned.ToArray()));
        }

        public ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var material = context.Request.AssetObject as Material;
            string materialName = !string.IsNullOrWhiteSpace(material?.m_Name)
                ? material.m_Name
                : (!string.IsNullOrWhiteSpace(context.Request.Identity.DisplayName) ? context.Request.Identity.DisplayName : "Material");

            string shaderName = ResolveShaderName(material);
            bool isHdrp = ShaderConversionClassifier.IsHdrpShader(shaderName);
            int renderQueue = material?.m_CustomRenderQueue ?? 0;
            int texCount = material?.m_SavedProperties?.m_TexEnvs?.Length ?? 0;
            int floatCount = material?.m_SavedProperties?.m_Floats?.Length ?? 0;
            int colorCount = material?.m_SavedProperties?.m_Colors?.Length ?? 0;
            int keywordCount = material?.m_ValidKeywords?.Length ?? 0;

            bool avoidEagerTextureMaterialization = context.PreferInteractiveHostDecode
                || ReadBoolOption(context, ForceTextSummaryOptionKey);
            string summary = BuildMaterialSummaryText(materialName, shaderName, material, !avoidEagerTextureMaterialization);

            var decoded = new MaterialDecodedSnapshot(
                MaterialName: materialName,
                ShaderName: shaderName,
                IsHdrp: isHdrp,
                UsesNativeShaderVersion: material == null || ShaderPreviewService.UsesShaderPreview(material.version),
                CustomRenderQueue: renderQueue,
                TextureSlotCount: texCount,
                FloatPropertyCount: floatCount,
                ColorPropertyCount: colorCount,
                KeywordCount: keywordCount,
                SummaryText: summary);

            long managedBytes = Encoding.UTF8.GetByteCount(summary);
            return ValueTask.FromResult(new PreviewDecodedPayload(
                providerId: Descriptor.ProviderId,
                data: decoded,
                formatName: "UnityMaterial",
                sourceKind: shaderName,
                estimatedMemory: new PreviewMemorySnapshot(managedBytes, 0, 0, 0, 0, 0)));
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (decoded.Data is not MaterialDecodedSnapshot snap)
            {
                throw new InvalidOperationException("Decoded Material snapshot was missing.");
            }

            bool forcePbr = ReadBoolOption(context, ForceInteractivePbrOptionKey);
            bool forceText = ReadBoolOption(context, ForceTextSummaryOptionKey);
            bool deferToInteractiveHost = context.PreferInteractiveHostDecode && context.Request.AssetObject is Material;
            var diagnostics = new List<PreviewDiagnostic>();

            SharedPreviewDeviceLease? lease = null;
            MaterialPreviewRenderTier tier;
            PreviewSurfaceKind surfaceKind;

            if (forceText)
            {
                tier = MaterialPreviewRenderTier.TextSummary;
                surfaceKind = PreviewSurfaceKind.Text;
            }
            else if (deferToInteractiveHost)
            {
                tier = forcePbr
                    ? MaterialPreviewRenderTier.InteractivePbr
                    : (snap.IsHdrp ? MaterialPreviewRenderTier.HdrpLit : MaterialPreviewRenderTier.NativeShader);
                surfaceKind = forcePbr ? PreviewSurfaceKind.Mesh3D : PreviewSurfaceKind.Shader;
            }
            else if (!forcePbr && snap.UsesNativeShaderVersion && CanAcquirePooledGpuDevice(context))
            {
                try
                {
                    lease = context.SharedDevicePool!.AcquireLease();
                    tier = snap.IsHdrp ? MaterialPreviewRenderTier.HdrpLit : MaterialPreviewRenderTier.NativeShader;
                    surfaceKind = PreviewSurfaceKind.Shader;
                }
                catch (Exception ex)
                {
                    diagnostics.Add(new PreviewDiagnostic(
                        Code: "MATERIAL_NATIVE_SHADER_FALLBACK",
                        Severity: PreviewDiagnosticSeverity.Warning,
                        Stage: "PreparingData",
                        ProviderId: Descriptor.ProviderId,
                        Message: $"Native shader backend unavailable for '{snap.MaterialName}'; falling back to interactive PBR.",
                        Detail: ex.Message));
                    tier = MaterialPreviewRenderTier.InteractivePbr;
                    surfaceKind = PreviewSurfaceKind.Mesh3D;
                }
            }
            else if (context.CapabilityContext.RetainMeshData)
            {
                tier = MaterialPreviewRenderTier.InteractivePbr;
                surfaceKind = PreviewSurfaceKind.Mesh3D;
            }
            else
            {
                tier = MaterialPreviewRenderTier.TextSummary;
                surfaceKind = PreviewSurfaceKind.Text;
            }

            if (GraphicsRouting.Current.Policy == ShaderTranslationPolicy.Require && !forceText &&
                tier is MaterialPreviewRenderTier.InteractivePbr or MaterialPreviewRenderTier.HdrpLit)
            {
                lease?.Dispose();
                throw new NotSupportedException("This material has no eligible shader for required translation.");
            }
            var payload = new MaterialPreviewPresentationPayload(
                MaterialName: snap.MaterialName,
                ShaderName: snap.ShaderName,
                RenderTier: tier,
                SurfaceKind: surfaceKind,
                PooledDeviceBackendName: lease?.BackendName,
                PooledDeviceInstanceId: lease?.DeviceInstanceId,
                CustomRenderQueue: snap.CustomRenderQueue,
                TextureSlotCount: snap.TextureSlotCount,
                FloatPropertyCount: snap.FloatPropertyCount,
                ColorPropertyCount: snap.ColorPropertyCount,
                KeywordCount: snap.KeywordCount,
                FallbackChain: StandardFallbackChain,
                SummaryText: snap.SummaryText);

            var preparedBundle = new MaterialPreparedBundle(payload, lease);
            var memory = new PreviewMemorySnapshot(
                ManagedBytes: decoded.EstimatedMemory.ManagedBytes,
                UnmanagedBitmapBytes: 0,
                GpuBufferBytes: lease != null ? 16 * 1024 : 0,
                GpuTextureBytes: 0,
                StagingBytes: 0,
                TempFileBytes: 0);

            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: Descriptor.ProviderId,
                surfaceKind: surfaceKind,
                data: preparedBundle,
                sourceKind: tier.ToString(),
                estimatedMemory: memory,
                diagnostics: diagnostics,
                ownsData: true));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            if (prepared.Data is not MaterialPreparedBundle bundle)
            {
                throw new InvalidOperationException("Prepared Material bundle was missing.");
            }

            var payload = bundle.Payload;
            var badges = new List<string> { "Material", payload.RenderTier.ToString() };
            if (!string.IsNullOrWhiteSpace(payload.PooledDeviceBackendName))
            {
                badges.Add(payload.PooledDeviceBackendName);
            }

            string subtitle = string.Create(
                CultureInfo.InvariantCulture,
                $"Shader: {payload.ShaderName} | {payload.TextureSlotCount} tex | {payload.FloatPropertyCount} float | {payload.ColorPropertyCount} color");

            return new PreviewPresentationModel
            {
                SurfaceKind = payload.SurfaceKind,
                ProviderId = Descriptor.ProviderId,
                Title = payload.MaterialName,
                Subtitle = subtitle,
                MetadataSummary = payload.SummaryText,
                TextContent = payload.SurfaceKind == PreviewSurfaceKind.Text ? payload.SummaryText : null,
                Badges = badges,
                EstimatedMemory = prepared.EstimatedMemory,
                SourceKind = prepared.SourceKind,
                Payload = payload,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["RenderTier"] = payload.RenderTier.ToString(),
                    ["ShaderName"] = payload.ShaderName,
                    ["PooledDeviceBackendName"] = payload.PooledDeviceBackendName,
                    ["PooledDeviceInstanceId"] = payload.PooledDeviceInstanceId,
                    ["FallbackChain"] = payload.FallbackChain,
                    ["PreparedBundle"] = bundle
                }
            };
        }

        public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
            PreviewPipelineContext context,
            PreviewPresentationModel presentation,
            IPreviewSurfaceHost surfaceHost,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            SharedPreviewDeviceLease? lease = null;
            if (presentation.Properties.TryGetValue("PreparedBundle", out var rawBundle)
                && rawBundle is MaterialPreparedBundle bundle)
            {
                lease = bundle.DetachLease();
            }

            try
            {
                await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
                return new PooledShaderSurfaceActiveHandle(
                    Descriptor.ProviderId,
                    presentation.SurfaceKind,
                    lease,
                    presentation.EstimatedMemory);
            }
            catch (Exception ex)
            {
                if (lease != null && SharedPreviewDeviceLease.IsDeviceLostException(ex))
                {
                    lease.MarkDeviceLost(ex.Message);
                }

                lease?.Dispose();
                throw;
            }
        }

        public ValueTask<PreviewPresentationModel?> TryRecoverAsync(
            PreviewPipelineContext context,
            string failedStage,
            Exception exception,
            CancellationToken cancellationToken)
        {
            var material = context.Request.AssetObject as Material;
            string materialName = !string.IsNullOrWhiteSpace(material?.m_Name)
                ? material.m_Name
                : (!string.IsNullOrWhiteSpace(context.Request.Identity.DisplayName) ? context.Request.Identity.DisplayName : "Material");
            string shaderName = ResolveShaderName(material);
            string summary = BuildMaterialSummaryText(materialName, shaderName, material, materializeTextureNames: false);

            var payload = new MaterialPreviewPresentationPayload(
                MaterialName: materialName,
                ShaderName: shaderName,
                RenderTier: MaterialPreviewRenderTier.TextSummary,
                SurfaceKind: PreviewSurfaceKind.Text,
                PooledDeviceBackendName: null,
                PooledDeviceInstanceId: null,
                CustomRenderQueue: material?.m_CustomRenderQueue ?? 0,
                TextureSlotCount: material?.m_SavedProperties?.m_TexEnvs?.Length ?? 0,
                FloatPropertyCount: material?.m_SavedProperties?.m_Floats?.Length ?? 0,
                ColorPropertyCount: material?.m_SavedProperties?.m_Colors?.Length ?? 0,
                KeywordCount: material?.m_ValidKeywords?.Length ?? 0,
                FallbackChain: StandardFallbackChain,
                SummaryText: summary);

            var diag = new PreviewDiagnostic(
                Code: "MATERIAL_FALLBACK_TEXT_SUMMARY",
                Severity: PreviewDiagnosticSeverity.Warning,
                Stage: failedStage,
                ProviderId: Descriptor.ProviderId,
                Message: $"Degraded Material '{materialName}' to text summary after failure in {failedStage}: {exception.Message}",
                Detail: exception.GetType().Name);

            var model = new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.Text,
                ProviderId = Descriptor.ProviderId,
                Title = materialName,
                Subtitle = $"Shader: {shaderName} (Text Summary Fallback)",
                MetadataSummary = summary,
                TextContent = summary,
                Badges = new[] { "Material", "TextSummary", "Fallback" },
                Diagnostics = new[] { diag },
                SourceKind = nameof(MaterialPreviewRenderTier.TextSummary),
                Payload = payload
            };

            return ValueTask.FromResult<PreviewPresentationModel?>(model);
        }

        public Task RunIncrementalUpdatesAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public ValueTask<bool> TryApplyInteractiveUpdateAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            PreviewInteractiveUpdate update,
            CancellationToken cancellationToken)
        {
            if (activeHandle is not PooledShaderSurfaceActiveHandle shaderHandle || shaderHandle.IsDisposed)
            {
                return ValueTask.FromResult(false);
            }

            if (string.Equals(update.Kind, PreviewInteractiveUpdate.LiveMaterialOverride, StringComparison.Ordinal)
                && update.Parameters != null)
            {
                foreach (var kv in update.Parameters)
                {
                    shaderHandle.ApplyLiveOverride(kv.Key, kv.Value);
                }

                return ValueTask.FromResult(true);
            }

            return ValueTask.FromResult(
                string.Equals(update.Kind, PreviewInteractiveUpdate.Camera, StringComparison.Ordinal)
                || string.Equals(update.Kind, PreviewInteractiveUpdate.Time, StringComparison.Ordinal)
                || string.Equals(update.Kind, PreviewInteractiveUpdate.DisplayMode, StringComparison.Ordinal));
        }

        internal static bool CanAcquirePooledGpuDevice(PreviewPipelineContext context)
        {
            if (context.SharedDevicePool == null || context.SharedDevicePool.IsDisposed)
            {
                return false;
            }

            return context.SharedDevicePool.IsAvailable;
        }

        internal static bool ReadBoolOption(PreviewPipelineContext context, string key)
        {
            if (context.Request.Options != null
                && context.Request.Options.TryGetValue(key, out var rawOpt)
                && rawOpt is bool optFlag)
            {
                return optFlag;
            }

            if (context.CapabilityContext.Properties.TryGetValue(key, out var rawProp)
                && rawProp is bool propFlag)
            {
                return propFlag;
            }

            return false;
        }

        private static string ResolveShaderName(Material? material)
        {
            if (material?.m_Shader != null && material.m_Shader.TryGet(out var shader) && shader != null)
            {
                if (!string.IsNullOrWhiteSpace(shader.DisplayName))
                {
                    return shader.DisplayName;
                }

                if (!string.IsNullOrWhiteSpace(shader.m_Name))
                {
                    return shader.m_Name;
                }
            }

            return "Unknown Shader";
        }

        private static string BuildMaterialSummaryText(
            string materialName,
            string shaderName,
            Material? material,
            bool materializeTextureNames = true)
        {
            var sb = new StringBuilder(512);
            sb.AppendLine($"Material: {materialName}");
            sb.AppendLine($"Shader: {shaderName}");

            if (material == null)
            {
                return sb.ToString().TrimEnd();
            }

            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Render Queue: {material.m_CustomRenderQueue}"));
            if (material.m_ValidKeywords is { Length: > 0 })
            {
                sb.AppendLine("Keywords: " + string.Join(", ", material.m_ValidKeywords));
            }

            var props = material.m_SavedProperties;
            if (props != null)
            {
                if (props.m_TexEnvs is { Length: > 0 })
                {
                    sb.AppendLine();
                    sb.AppendLine($"Texture Slots ({props.m_TexEnvs.Length}):");
                    for (int i = 0; i < props.m_TexEnvs.Length; i++)
                    {
                        var kv = props.m_TexEnvs[i];
                        var texPtr = kv.Value?.m_Texture;
                        string texLabel;
                        if (texPtr == null || texPtr.IsNull)
                        {
                            texLabel = "(none)";
                        }
                        else if (materializeTextureNames && texPtr.TryGet(out var tex) && tex != null)
                        {
                            texLabel = tex.m_Name;
                        }
                        else if (!materializeTextureNames
                            && texPtr.m_FileID == 0
                            && material.assetsFile != null
                            && material.assetsFile.TryGetObject(texPtr.m_PathID, out var cachedObj)
                            && cachedObj is Texture cachedTex)
                        {
                            texLabel = cachedTex.m_Name;
                        }
                        else
                        {
                            texLabel = string.Create(CultureInfo.InvariantCulture, $"PathID {texPtr.m_PathID}");
                        }
                        sb.AppendLine($"  {kv.Key}: {texLabel}");
                    }
                }

                if (props.m_Colors is { Length: > 0 })
                {
                    sb.AppendLine();
                    sb.AppendLine($"Colors ({props.m_Colors.Length}):");
                    for (int i = 0; i < props.m_Colors.Length; i++)
                    {
                        var kv = props.m_Colors[i];
                        sb.AppendLine(string.Create(
                            CultureInfo.InvariantCulture,
                            $"  {kv.Key}: ({kv.Value.R:F3}, {kv.Value.G:F3}, {kv.Value.B:F3}, {kv.Value.A:F3})"));
                    }
                }

                if (props.m_Floats is { Length: > 0 })
                {
                    sb.AppendLine();
                    sb.AppendLine($"Floats ({props.m_Floats.Length}):");
                    for (int i = 0; i < props.m_Floats.Length; i++)
                    {
                        var kv = props.m_Floats[i];
                        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  {kv.Key}: {kv.Value:G}"));
                    }
                }

                if (props.m_Ints is { Length: > 0 })
                {
                    sb.AppendLine();
                    sb.AppendLine($"Ints ({props.m_Ints.Length}):");
                    for (int i = 0; i < props.m_Ints.Length; i++)
                    {
                        var kv = props.m_Ints[i];
                        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  {kv.Key}: {kv.Value}"));
                    }
                }
            }

            return sb.ToString().TrimEnd();
        }

        private sealed record MaterialDecodedSnapshot(
            string MaterialName,
            string ShaderName,
            bool IsHdrp,
            bool UsesNativeShaderVersion,
            int CustomRenderQueue,
            int TextureSlotCount,
            int FloatPropertyCount,
            int ColorPropertyCount,
            int KeywordCount,
            string SummaryText);

        private sealed class MaterialPreparedBundle : IDisposable
        {
            private SharedPreviewDeviceLease? _lease;

            public MaterialPreparedBundle(MaterialPreviewPresentationPayload payload, SharedPreviewDeviceLease? lease)
            {
                Payload = payload;
                _lease = lease;
            }

            public MaterialPreviewPresentationPayload Payload { get; }

            public SharedPreviewDeviceLease? DetachLease()
            {
                return Interlocked.Exchange(ref _lease, null);
            }

            public void Dispose()
            {
                var remaining = Interlocked.Exchange(ref _lease, null);
                remaining?.Dispose();
            }
        }
    }

    public sealed class ShaderPreviewProvider : IIncrementalPreviewProvider
    {
        public const string DefaultProviderId = "builtin.shader";
        public const string ForceShaderLabTextOptionKey = "ForceShaderLabDisassembly";

        private static readonly IReadOnlyList<string> StandardFallbackChain = new[]
        {
            "NativeShader",
            "PbrDefaults",
            "ShaderLabDisassembly"
        };

        private static readonly IReadOnlySet<ClassIDType> SupportedIds = new HashSet<ClassIDType>
        {
            ClassIDType.Shader
        };

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "Shader Preview",
            Priority: 100,
            SupportedClassIds: SupportedIds,
            PrimarySurface: PreviewSurfaceKind.Shader,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: true,
            SupportsSuspension: true,
            FallbackAllowed: true);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (context.EffectiveClassId != ClassIDType.Shader)
            {
                return PreviewCapabilityVerdict.Unsupported("Asset is not a Shader.");
            }

            return PreviewCapabilityVerdict.Supported(specificity: 100, reason: "Built-in Shader preview with native/PBR-defaults/ShaderLab fallback chain.");
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var deps = new List<UnityObject>();
            var pinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (context.Request.AssetObject is Shader shader)
            {
                if (shader.assetsFile?.fileName is { Length: > 0 } shaderFile)
                {
                    pinned.Add(shaderFile);
                }

                bool skipEagerDependencies = context.PreferInteractiveHostDecode
                    || MaterialPreviewProvider.ReadBoolOption(context, ForceShaderLabTextOptionKey);
                if (!skipEagerDependencies && shader.m_Dependencies != null)
                {
                    for (int i = 0; i < shader.m_Dependencies.Length; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (shader.m_Dependencies[i] != null && shader.m_Dependencies[i].TryGet(out var dep) && dep != null)
                        {
                            deps.Add(dep);
                        }
                    }
                }
            }

            return ValueTask.FromResult(deps.Count == 0 && pinned.Count == 0
                ? PreviewDependencyBundle.Empty
                : new PreviewDependencyBundle(deps, pinned.ToArray()));
        }

        public ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var shader = context.Request.AssetObject as Shader;
            string shaderName = !string.IsNullOrWhiteSpace(shader?.DisplayName)
                ? shader.DisplayName
                : (!string.IsNullOrWhiteSpace(shader?.m_Name)
                    ? shader.m_Name
                    : (!string.IsNullOrWhiteSpace(context.Request.Identity.DisplayName)
                        ? context.Request.Identity.DisplayName
                        : "Shader"));

            int platformCount = shader?.platforms?.Length ?? 0;
            int propertyCount = shader?.m_ParsedForm?.m_PropInfo?.m_Props?.Length ?? 0;
            bool usesNative = shader == null || ShaderPreviewService.UsesShaderPreview(shader.version);
            bool deferToInteractiveHost = context.PreferInteractiveHostDecode && shader != null;

            string summaryOrDisassembly = deferToInteractiveHost
                ? BuildShaderMetadataSummary(shaderName, shader)
                : BuildShaderSummaryOrDisassembly(shaderName, shader, cancellationToken);
            var decoded = new ShaderDecodedSnapshot(
                ShaderName: shaderName,
                UsesNativeShaderVersion: usesNative,
                PlatformCount: platformCount,
                PropertyCount: propertyCount,
                SummaryOrDisassemblyText: summaryOrDisassembly);

            return ValueTask.FromResult(new PreviewDecodedPayload(
                providerId: Descriptor.ProviderId,
                data: decoded,
                formatName: "UnityShader",
                sourceKind: shaderName,
                estimatedMemory: new PreviewMemorySnapshot(Encoding.UTF8.GetByteCount(summaryOrDisassembly), 0, 0, 0, 0, 0)));
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (decoded.Data is not ShaderDecodedSnapshot snap)
            {
                throw new InvalidOperationException("Decoded Shader snapshot was missing.");
            }

            bool forceDisassembly = MaterialPreviewProvider.ReadBoolOption(context, ForceShaderLabTextOptionKey);
            bool deferToInteractiveHost = context.PreferInteractiveHostDecode && context.Request.AssetObject is Shader;
            var diagnostics = new List<PreviewDiagnostic>();

            SharedPreviewDeviceLease? lease = null;
            ShaderPreviewRenderTier tier;
            PreviewSurfaceKind surfaceKind;

            if (deferToInteractiveHost)
            {
                tier = forceDisassembly
                    ? ShaderPreviewRenderTier.ShaderLabDisassembly
                    : ShaderPreviewRenderTier.NativeShader;
                surfaceKind = PreviewSurfaceKind.Shader;
            }
            else if (forceDisassembly)
            {
                tier = ShaderPreviewRenderTier.ShaderLabDisassembly;
                surfaceKind = PreviewSurfaceKind.Text;
            }
            else if (snap.UsesNativeShaderVersion && MaterialPreviewProvider.CanAcquirePooledGpuDevice(context))
            {
                try
                {
                    lease = context.SharedDevicePool!.AcquireLease();
                    tier = ShaderPreviewRenderTier.NativeShader;
                    surfaceKind = PreviewSurfaceKind.Shader;
                }
                catch (Exception ex)
                {
                    diagnostics.Add(new PreviewDiagnostic(
                        Code: "SHADER_NATIVE_BACKEND_FALLBACK",
                        Severity: PreviewDiagnosticSeverity.Warning,
                        Stage: "PreparingData",
                        ProviderId: Descriptor.ProviderId,
                        Message: $"Native shader backend unavailable for '{snap.ShaderName}'; falling back to PBR defaults.",
                        Detail: ex.Message));
                    tier = ShaderPreviewRenderTier.PbrDefaults;
                    surfaceKind = PreviewSurfaceKind.Shader;
                }
            }
            else if (context.Request.AssetObject is Shader shaderObj
                && MaterialPbrApproximationResolver.ResolveFromShaderDefaults(shaderObj, snap.ShaderName).CanRenderVisualPreview)
            {
                tier = ShaderPreviewRenderTier.PbrDefaults;
                surfaceKind = PreviewSurfaceKind.Shader;
            }
            else
            {
                tier = ShaderPreviewRenderTier.ShaderLabDisassembly;
                surfaceKind = PreviewSurfaceKind.Text;
            }

            if (GraphicsRouting.Current.Policy == ShaderTranslationPolicy.Require && !forceDisassembly &&
                tier == ShaderPreviewRenderTier.PbrDefaults)
                throw new NotSupportedException("The required translation cannot be replaced by a default material.");
            var payload = new ShaderPreviewPresentationPayload(
                ShaderName: snap.ShaderName,
                RenderTier: tier,
                SurfaceKind: surfaceKind,
                PooledDeviceBackendName: lease?.BackendName,
                PooledDeviceInstanceId: lease?.DeviceInstanceId,
                CompiledPlatformCount: snap.PlatformCount,
                PropertyCount: snap.PropertyCount,
                FallbackChain: StandardFallbackChain,
                SummaryOrDisassemblyText: snap.SummaryOrDisassemblyText);

            var bundle = new ShaderPreparedBundle(payload, lease);
            var memory = new PreviewMemorySnapshot(
                ManagedBytes: decoded.EstimatedMemory.ManagedBytes,
                UnmanagedBitmapBytes: 0,
                GpuBufferBytes: lease != null ? 16 * 1024 : 0,
                GpuTextureBytes: 0,
                StagingBytes: 0,
                TempFileBytes: 0);

            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: Descriptor.ProviderId,
                surfaceKind: surfaceKind,
                data: bundle,
                sourceKind: tier.ToString(),
                estimatedMemory: memory,
                diagnostics: diagnostics,
                ownsData: true));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            if (prepared.Data is not ShaderPreparedBundle bundle)
            {
                throw new InvalidOperationException("Prepared Shader bundle was missing.");
            }

            var payload = bundle.Payload;
            var badges = new List<string> { "Shader", payload.RenderTier.ToString() };
            if (!string.IsNullOrWhiteSpace(payload.PooledDeviceBackendName))
            {
                badges.Add(payload.PooledDeviceBackendName);
            }

            string subtitle = string.Create(
                CultureInfo.InvariantCulture,
                $"{payload.RenderTier} | {payload.CompiledPlatformCount} platform(s) | {payload.PropertyCount} property(ies)");

            return new PreviewPresentationModel
            {
                SurfaceKind = payload.SurfaceKind,
                ProviderId = Descriptor.ProviderId,
                Title = payload.ShaderName,
                Subtitle = subtitle,
                MetadataSummary = subtitle,
                TextContent = payload.SurfaceKind == PreviewSurfaceKind.Text ? payload.SummaryOrDisassemblyText : null,
                Badges = badges,
                EstimatedMemory = prepared.EstimatedMemory,
                SourceKind = prepared.SourceKind,
                Payload = payload,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["RenderTier"] = payload.RenderTier.ToString(),
                    ["PooledDeviceBackendName"] = payload.PooledDeviceBackendName,
                    ["PooledDeviceInstanceId"] = payload.PooledDeviceInstanceId,
                    ["FallbackChain"] = payload.FallbackChain,
                    ["PreparedBundle"] = bundle
                }
            };
        }

        public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
            PreviewPipelineContext context,
            PreviewPresentationModel presentation,
            IPreviewSurfaceHost surfaceHost,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            SharedPreviewDeviceLease? lease = null;
            if (presentation.Properties.TryGetValue("PreparedBundle", out var rawBundle)
                && rawBundle is ShaderPreparedBundle bundle)
            {
                lease = bundle.DetachLease();
            }

            try
            {
                await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
                return new PooledShaderSurfaceActiveHandle(
                    Descriptor.ProviderId,
                    presentation.SurfaceKind,
                    lease,
                    presentation.EstimatedMemory);
            }
            catch (Exception ex)
            {
                if (lease != null && SharedPreviewDeviceLease.IsDeviceLostException(ex))
                {
                    lease.MarkDeviceLost(ex.Message);
                }

                lease?.Dispose();
                throw;
            }
        }

        public ValueTask<PreviewPresentationModel?> TryRecoverAsync(
            PreviewPipelineContext context,
            string failedStage,
            Exception exception,
            CancellationToken cancellationToken)
        {
            var shader = context.Request.AssetObject as Shader;
            string shaderName = !string.IsNullOrWhiteSpace(shader?.DisplayName)
                ? shader.DisplayName
                : (!string.IsNullOrWhiteSpace(context.Request.Identity.DisplayName) ? context.Request.Identity.DisplayName : "Shader");
            string disassembly = BuildShaderSummaryOrDisassembly(shaderName, shader, cancellationToken);

            var payload = new ShaderPreviewPresentationPayload(
                ShaderName: shaderName,
                RenderTier: ShaderPreviewRenderTier.ShaderLabDisassembly,
                SurfaceKind: PreviewSurfaceKind.Text,
                PooledDeviceBackendName: null,
                PooledDeviceInstanceId: null,
                CompiledPlatformCount: shader?.platforms?.Length ?? 0,
                PropertyCount: shader?.m_ParsedForm?.m_PropInfo?.m_Props?.Length ?? 0,
                FallbackChain: StandardFallbackChain,
                SummaryOrDisassemblyText: disassembly);

            var diag = new PreviewDiagnostic(
                Code: "SHADER_FALLBACK_DISASSEMBLY",
                Severity: PreviewDiagnosticSeverity.Warning,
                Stage: failedStage,
                ProviderId: Descriptor.ProviderId,
                Message: $"Degraded Shader '{shaderName}' to ShaderLab disassembly after failure in {failedStage}: {exception.Message}",
                Detail: exception.GetType().Name);

            return ValueTask.FromResult<PreviewPresentationModel?>(new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.Text,
                ProviderId = Descriptor.ProviderId,
                Title = shaderName,
                Subtitle = "ShaderLab Disassembly Fallback",
                MetadataSummary = "ShaderLab Disassembly Fallback",
                TextContent = disassembly,
                Badges = new[] { "Shader", "ShaderLab", "Fallback" },
                Diagnostics = new[] { diag },
                SourceKind = nameof(ShaderPreviewRenderTier.ShaderLabDisassembly),
                Payload = payload
            });
        }

        public Task RunIncrementalUpdatesAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public ValueTask<bool> TryApplyInteractiveUpdateAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            PreviewInteractiveUpdate update,
            CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(
                activeHandle is PooledShaderSurfaceActiveHandle { IsDisposed: false }
                && (string.Equals(update.Kind, PreviewInteractiveUpdate.Camera, StringComparison.Ordinal)
                    || string.Equals(update.Kind, PreviewInteractiveUpdate.Time, StringComparison.Ordinal)
                    || string.Equals(update.Kind, PreviewInteractiveUpdate.DisplayMode, StringComparison.Ordinal)));
        }

        private static string BuildShaderSummaryOrDisassembly(
            string shaderName,
            Shader? shader,
            CancellationToken cancellationToken)
        {
            if (shader == null)
            {
                return $"Shader: {shaderName}";
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                string converted = shader.Convert();
                if (!string.IsNullOrWhiteSpace(converted))
                {
                    return converted;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Warning($"ShaderLab conversion failed for '{shaderName}', falling back to metadata summary: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }

            return BuildShaderMetadataSummary(shaderName, shader);
        }

        private static string BuildShaderMetadataSummary(string shaderName, Shader? shader)
        {
            if (shader == null)
            {
                return $"Shader: {shaderName}";
            }

            var sb = new StringBuilder(256);
            sb.AppendLine($"Shader \"{shaderName}\"");
            if (shader.platforms is { Length: > 0 })
            {
                sb.AppendLine("Platforms: " + string.Join(", ", shader.platforms));
            }

            var props = shader.m_ParsedForm?.m_PropInfo?.m_Props;
            if (props is { Length: > 0 })
            {
                sb.AppendLine($"Properties ({props.Length}):");
                for (int i = 0; i < props.Length; i++)
                {
                    sb.AppendLine($"  {props[i].m_Name} ({props[i].m_Type})");
                }
            }

            return sb.ToString().TrimEnd();
        }

        private sealed record ShaderDecodedSnapshot(
            string ShaderName,
            bool UsesNativeShaderVersion,
            int PlatformCount,
            int PropertyCount,
            string SummaryOrDisassemblyText);

        private sealed class ShaderPreparedBundle : IDisposable
        {
            private SharedPreviewDeviceLease? _lease;

            public ShaderPreparedBundle(ShaderPreviewPresentationPayload payload, SharedPreviewDeviceLease? lease)
            {
                Payload = payload;
                _lease = lease;
            }

            public ShaderPreviewPresentationPayload Payload { get; }

            public SharedPreviewDeviceLease? DetachLease()
            {
                return Interlocked.Exchange(ref _lease, null);
            }

            public void Dispose()
            {
                var remaining = Interlocked.Exchange(ref _lease, null);
                remaining?.Dispose();
            }
        }
    }

    public sealed class ComputeShaderPreviewProvider : IPreviewProvider
    {
        public const string DefaultProviderId = "builtin.compute-shader";

        private static readonly IReadOnlySet<ClassIDType> SupportedIds = new HashSet<ClassIDType>
        {
            ClassIDType.ComputeShader
        };

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "ComputeShader Inspector",
            Priority: 100,
            SupportedClassIds: SupportedIds,
            PrimarySurface: PreviewSurfaceKind.ComputeShader,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: false,
            SupportsSuspension: true,
            FallbackAllowed: true);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (context.EffectiveClassId != ClassIDType.ComputeShader)
            {
                return PreviewCapabilityVerdict.Unsupported("Asset is not a ComputeShader.");
            }

            return PreviewCapabilityVerdict.Supported(specificity: 100, reason: "Built-in ComputeShader inspection pipeline.");
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (context.Request.AssetObject?.assetsFile?.fileName is { Length: > 0 } fileName)
            {
                return ValueTask.FromResult(new PreviewDependencyBundle(pinnedSourceFiles: new[] { fileName }));
            }

            return ValueTask.FromResult(PreviewDependencyBundle.Empty);
        }

        public ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var asset = context.Request.AssetObject;
            string name = !string.IsNullOrWhiteSpace(context.Request.Identity.DisplayName)
                ? context.Request.Identity.DisplayName
                : (asset is NamedObject named && !string.IsNullOrWhiteSpace(named.m_Name) ? named.m_Name : "ComputeShader");

            ComputeShaderInspectionReport? report = null;
            var diagnostics = new List<string>();
            bool succeeded = true;
            bool isIncludeOnly = false;
            int platformCount = 0;
            int uniqueVariantCount = 0;

            if (asset != null)
            {
                try
                {
                    report = ComputeShaderInspector.TryInspect(asset);
                    succeeded = report.Success;
                    isIncludeOnly = report.IsIncludeOnly;
                    platformCount = report.Variants.Count;
                    uniqueVariantCount = report.TotalUniqueVariantCount;
                    if (!string.IsNullOrWhiteSpace(report.Name))
                    {
                        name = report.Name;
                    }

                    for (int i = 0; i < report.Diagnostics.Count; i++)
                    {
                        diagnostics.Add($"[{report.Diagnostics[i].Severity}] {report.Diagnostics[i].Code}: {report.Diagnostics[i].Message}");
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    succeeded = false;
                    diagnostics.Add($"[Error] ComputeShaderInspectionException: {ex.Message}");
                }
            }

            var sb = new StringBuilder(256);
            sb.AppendLine($"ComputeShader: {name}");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Platforms: {platformCount} | Unique Variants: {uniqueVariantCount}"));
            if (isIncludeOnly)
            {
                sb.AppendLine("Mode: Include-only shader artifact");
            }

            if (diagnostics.Count > 0)
            {
                sb.AppendLine("Diagnostics:");
                for (int i = 0; i < diagnostics.Count; i++)
                {
                    sb.AppendLine("  " + diagnostics[i]);
                }
            }

            var payload = new ComputeShaderPreviewPresentationPayload(
                Name: name,
                InspectionSucceeded: succeeded,
                IsIncludeOnly: isIncludeOnly,
                PlatformCount: platformCount,
                UniqueVariantCount: uniqueVariantCount,
                Diagnostics: diagnostics,
                Report: report,
                SummaryText: sb.ToString().TrimEnd());

            return ValueTask.FromResult(new PreviewDecodedPayload(
                providerId: Descriptor.ProviderId,
                data: payload,
                formatName: "UnityComputeShader",
                sourceKind: isIncludeOnly ? "IncludeOnly" : "CompiledCompute",
                estimatedMemory: new PreviewMemorySnapshot(Encoding.UTF8.GetByteCount(payload.SummaryText), 0, 0, 0, 0, 0)));
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var previewDiags = new List<PreviewDiagnostic>();
            if (decoded.Data is ComputeShaderPreviewPresentationPayload payload && payload.Report != null)
            {
                for (int i = 0; i < payload.Report.Diagnostics.Count; i++)
                {
                    var d = payload.Report.Diagnostics[i];
                    var severity = d.Severity switch
                    {
                        ComputeShaderDiagnosticSeverity.Error => PreviewDiagnosticSeverity.Error,
                        ComputeShaderDiagnosticSeverity.Warning => PreviewDiagnosticSeverity.Warning,
                        _ => PreviewDiagnosticSeverity.Info
                    };
                    previewDiags.Add(new PreviewDiagnostic(d.Code, severity, "Decoding", Descriptor.ProviderId, d.Message));
                }
            }

            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: Descriptor.ProviderId,
                surfaceKind: PreviewSurfaceKind.ComputeShader,
                data: decoded.Data,
                sourceKind: decoded.SourceKind,
                estimatedMemory: decoded.EstimatedMemory,
                diagnostics: previewDiags));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            if (prepared.Data is not ComputeShaderPreviewPresentationPayload payload)
            {
                throw new InvalidOperationException("Prepared ComputeShader payload was missing.");
            }

            string subtitle = payload.IsIncludeOnly
                ? "Include-only ComputeShader"
                : string.Create(CultureInfo.InvariantCulture, $"{payload.PlatformCount} platform(s) | {payload.UniqueVariantCount} unique variant(s)");

            return new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.ComputeShader,
                ProviderId = Descriptor.ProviderId,
                Title = payload.Name,
                Subtitle = subtitle,
                MetadataSummary = payload.SummaryText,
                TextContent = payload.SummaryText,
                Badges = new[] { "ComputeShader", payload.InspectionSucceeded ? "Inspected" : "Diagnostics" },
                EstimatedMemory = prepared.EstimatedMemory,
                SourceKind = prepared.SourceKind,
                Payload = payload,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["PlatformCount"] = payload.PlatformCount,
                    ["UniqueVariantCount"] = payload.UniqueVariantCount,
                    ["IsIncludeOnly"] = payload.IsIncludeOnly
                }
            };
        }

        public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
            PreviewPipelineContext context,
            PreviewPresentationModel presentation,
            IPreviewSurfaceHost surfaceHost,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            return new DelegatePreviewActiveHandle(
                Descriptor.ProviderId,
                presentation.SurfaceKind,
                captureMemory: () => presentation.EstimatedMemory);
        }
    }
}
