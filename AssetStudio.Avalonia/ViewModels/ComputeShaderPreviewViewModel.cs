#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using AssetStudio;

namespace AssetStudio.Avalonia.ViewModels
{
    public enum ComputeShaderViewTab
    {
        Bindings = 0,
        ReconstructedHlsl = 1,
        Disassembly = 2
    }

    public sealed class ComputeVariantOptionViewModel
    {
        public ComputeVariantOptionViewModel(int index, ComputeShaderVariantReport variant)
        {
            ArgumentNullException.ThrowIfNull(variant);
            Index = index;
            Variant = variant;
            PlatformDisplayName = ComputeShaderPreviewViewModel.FormatPlatformDisplayName(variant.TargetRenderer);
            TargetLevel = variant.TargetLevel;
            KernelParentCount = variant.KernelParents.Count;
            UniqueVariantCount = variant.KernelParents.Sum(static p => p.UniqueVariants.Count);
            ResourcesResolved = variant.ResourcesResolved;

            string kernelText = KernelParentCount == 1 ? "1 kernel" : $"{KernelParentCount.ToString(CultureInfo.InvariantCulture)} kernels";
            DisplayLabel = TargetLevel > 0
                ? $"{PlatformDisplayName} (Level {TargetLevel.ToString(CultureInfo.InvariantCulture)} • {kernelText})"
                : $"{PlatformDisplayName} ({kernelText})";
        }

        public int Index { get; }
        public ComputeShaderVariantReport Variant { get; }
        public string PlatformDisplayName { get; }
        public int TargetLevel { get; }
        public int KernelParentCount { get; }
        public int UniqueVariantCount { get; }
        public bool ResourcesResolved { get; }
        public string DisplayLabel { get; }

        public override string ToString() => DisplayLabel;
    }

    public sealed class ComputeKernelParentOptionViewModel
    {
        public ComputeKernelParentOptionViewModel(int index, ComputeShaderKernelParentReport kernelParent)
        {
            ArgumentNullException.ThrowIfNull(kernelParent);
            Index = index;
            KernelParent = kernelParent;
            Name = string.IsNullOrEmpty(kernelParent.Name) ? $"Kernel_{index.ToString(CultureInfo.InvariantCulture)}" : kernelParent.Name;
            GlobalKeywords = kernelParent.GlobalKeywords;
            LocalKeywords = kernelParent.LocalKeywords;
            DynamicKeywords = kernelParent.DynamicKeywords;
            ValidKeywords = kernelParent.ValidKeywords;
            InvalidKeywords = kernelParent.InvalidKeywords;
            UniqueVariantCount = kernelParent.UniqueVariants.Count;
            VariantAliasCount = kernelParent.VariantAliases.Count;

            string variantLabel = UniqueVariantCount == 1
                ? "1 variant"
                : $"{UniqueVariantCount.ToString(CultureInfo.InvariantCulture)} variants";
            DisplayLabel = VariantAliasCount > UniqueVariantCount
                ? $"{Name} ({variantLabel} • {VariantAliasCount.ToString(CultureInfo.InvariantCulture)} aliases)"
                : $"{Name} ({variantLabel})";
        }

        public int Index { get; }
        public ComputeShaderKernelParentReport KernelParent { get; }
        public string Name { get; }
        public IReadOnlyList<string> GlobalKeywords { get; }
        public IReadOnlyList<string> LocalKeywords { get; }
        public IReadOnlyList<string> DynamicKeywords { get; }
        public IReadOnlyList<string> ValidKeywords { get; }
        public IReadOnlyList<string> InvalidKeywords { get; }
        public int UniqueVariantCount { get; }
        public int VariantAliasCount { get; }
        public string DisplayLabel { get; }

        public override string ToString() => DisplayLabel;
    }

    public sealed class ComputeKernelVariantOptionViewModel
    {
        public ComputeKernelVariantOptionViewModel(int index, ComputeShaderKernelVariantReport kernelVariant)
        {
            ArgumentNullException.ThrowIfNull(kernelVariant);
            Index = index;
            KernelVariant = kernelVariant;
            UniqueVariantIndex = kernelVariant.UniqueVariantIndex;
            CacheKey = kernelVariant.CacheKey ?? string.Empty;
            Keywords = kernelVariant.Keywords;
            KeywordAliases = kernelVariant.KeywordAliases;

            string baseCombo = kernelVariant.Keywords.Count > 0
                ? string.Join(" ", kernelVariant.Keywords)
                : (!string.IsNullOrEmpty(kernelVariant.CacheKey) ? kernelVariant.CacheKey : "<default>");
            KeywordDisplay = kernelVariant.KeywordAliases.Count > 1
                ? $"{baseCombo} (+{(kernelVariant.KeywordAliases.Count - 1).ToString(CultureInfo.InvariantCulture)} alias)"
                : baseCombo;

            ThreadGroupSizeText = string.Create(
                CultureInfo.InvariantCulture,
                $"[numthreads({kernelVariant.ThreadGroupSizeX}, {kernelVariant.ThreadGroupSizeY}, {kernelVariant.ThreadGroupSizeZ})]");
            Requirements = kernelVariant.Requirements;
            RequirementsText = ComputeShaderPreviewViewModel.FormatRequirementsSummary(kernelVariant.Requirements);
            BytecodeFormat = kernelVariant.BytecodeFormat;
            BytecodeFormatLabel = ComputeShaderPreviewViewModel.FormatBytecodeFormatLabel(kernelVariant.BytecodeFormat);
            BytecodeSize = kernelVariant.BytecodeSize;
            BytecodeSizeFormatted = ComputeShaderPreviewViewModel.FormatByteSize(kernelVariant.BytecodeSize);
            DisplayLabel = string.Create(
                CultureInfo.InvariantCulture,
                $"#{UniqueVariantIndex} {KeywordDisplay} • [{kernelVariant.ThreadGroupSizeX}, {kernelVariant.ThreadGroupSizeY}, {kernelVariant.ThreadGroupSizeZ}] • {BytecodeFormatLabel} ({BytecodeSizeFormatted})");
        }

        public int Index { get; }
        public ComputeShaderKernelVariantReport KernelVariant { get; }
        public int UniqueVariantIndex { get; }
        public string CacheKey { get; }
        public IReadOnlyList<string> Keywords { get; }
        public IReadOnlyList<string> KeywordAliases { get; }
        public string KeywordDisplay { get; }
        public string ThreadGroupSizeText { get; }
        public long Requirements { get; }
        public string RequirementsText { get; }
        public ComputeShaderBytecodeFormat BytecodeFormat { get; }
        public string BytecodeFormatLabel { get; }
        public int BytecodeSize { get; }
        public string BytecodeSizeFormatted { get; }
        public string DisplayLabel { get; }

        public override string ToString() => DisplayLabel;
    }

    public sealed class ComputeParamRowViewModel
    {
        public ComputeParamRowViewModel(ComputeShaderParamReport param)
        {
            ArgumentNullException.ThrowIfNull(param);
            Name = param.Name;
            HlslType = ComputeShaderPreviewViewModel.FormatParamHlslType(param);
            Offset = param.Offset;
            OffsetText = string.Create(CultureInfo.InvariantCulture, $"{param.Offset} (0x{param.Offset:X})");
            ArraySize = param.ArraySize;
            ArraySizeText = param.ArraySize > 1 ? param.ArraySize.ToString(CultureInfo.InvariantCulture) : "-";
            RowCount = param.RowCount == 0 ? 1u : param.RowCount;
            ColCount = param.ColCount == 0 ? 1u : param.ColCount;
            DimensionsText = string.Create(CultureInfo.InvariantCulture, $"{RowCount}×{ColCount}");
        }

        public string Name { get; }
        public string HlslType { get; }
        public uint Offset { get; }
        public string OffsetText { get; }
        public uint ArraySize { get; }
        public string ArraySizeText { get; }
        public uint RowCount { get; }
        public uint ColCount { get; }
        public string DimensionsText { get; }
    }

    public sealed class ComputeConstantBufferRowViewModel
    {
        public ComputeConstantBufferRowViewModel(ComputeShaderResourceReport resource)
        {
            ArgumentNullException.ThrowIfNull(resource);
            VariantBufferIndex = resource.ConstantBufferVariantIndex;
            Name = !string.IsNullOrEmpty(resource.Name)
                ? resource.Name
                : (resource.ConstantBufferLayout?.Name ?? $"CB_{resource.Slot.ToString(CultureInfo.InvariantCulture)}");
            ByteSize = resource.ConstantBufferLayout?.ByteSize ?? 0;
            ByteSizeText = ComputeShaderPreviewViewModel.FormatByteSize(ByteSize);
            Slot = resource.Slot;
            RawBindPoint = resource.RawBindPoint;
            IsBitPacked = resource.DecodedBindPoint.IsBitPacked;
            SlotText = ComputeShaderPreviewViewModel.FormatBindSlot("b", resource.DecodedBindPoint);
            RawSlotText = IsBitPacked
                ? string.Create(CultureInfo.InvariantCulture, $"0x{unchecked((uint)resource.RawBindPoint):X8}")
                : resource.RawBindPoint.ToString(CultureInfo.InvariantCulture);

            var layoutParams = resource.ConstantBufferLayout?.Params;
            if (layoutParams != null && layoutParams.Count > 0)
            {
                var rows = new ComputeParamRowViewModel[layoutParams.Count];
                for (int i = 0; i < layoutParams.Count; i++)
                {
                    rows[i] = new ComputeParamRowViewModel(layoutParams[i]);
                }
                Array.Sort(rows, static (a, b) => a.Offset.CompareTo(b.Offset));
                Parameters = rows;
            }
            else
            {
                Parameters = Array.Empty<ComputeParamRowViewModel>();
            }

            ParameterCount = Parameters.Count;
            ParameterCountText = ParameterCount == 1
                ? "1 param"
                : $"{ParameterCount.ToString(CultureInfo.InvariantCulture)} params";
            DisplaySummary = $"{Name} • {SlotText} • {ByteSizeText} • {ParameterCountText}";
        }

        public int VariantBufferIndex { get; }
        public string Name { get; }
        public int ByteSize { get; }
        public string ByteSizeText { get; }
        public int Slot { get; }
        public int RawBindPoint { get; }
        public bool IsBitPacked { get; }
        public string SlotText { get; }
        public string RawSlotText { get; }
        public int ParameterCount { get; }
        public string ParameterCountText { get; }
        public IReadOnlyList<ComputeParamRowViewModel> Parameters { get; }
        public string DisplaySummary { get; }

        public override string ToString() => DisplaySummary;
    }

    public sealed class ComputeResourceRowViewModel
    {
        public ComputeResourceRowViewModel(
            ComputeShaderResourceReport resource,
            string slotPrefix,
            bool isIndirectArgs,
            string? roleSummary = null)
        {
            ArgumentNullException.ThrowIfNull(resource);
            Name = resource.Name;
            GeneratedName = resource.GeneratedName ?? string.Empty;
            HasGeneratedName = !string.IsNullOrEmpty(GeneratedName)
                && !string.Equals(GeneratedName, "<noninit>", StringComparison.Ordinal)
                && !string.Equals(GeneratedName, Name, StringComparison.Ordinal);
            Slot = resource.Slot;
            SlotText = ComputeShaderPreviewViewModel.FormatBindSlot(slotPrefix, resource.DecodedBindPoint);
            RawBindPoint = resource.RawBindPoint;
            IsBitPacked = resource.DecodedBindPoint.IsBitPacked;
            RawBindPointHex = IsBitPacked
                ? string.Create(CultureInfo.InvariantCulture, $"0x{unchecked((uint)resource.RawBindPoint):X8}")
                : string.Empty;
            SamplerSlot = resource.SecondaryBindPoint;
            SamplerSlotText = resource.SecondaryBindPoint >= 0
                ? string.Create(CultureInfo.InvariantCulture, $"s{resource.SecondaryBindPoint}")
                : "-";
            TextureDimension = resource.TextureDimension;
            TextureDimensionText = ComputeShaderPreviewViewModel.FormatTextureDimension(resource.TextureDimension);
            ResourceKind = resource.InferredKind;
            ReflectedKindText = ComputeShaderPreviewViewModel.FormatResourceKind(resource.InferredKind, resource.TextureDimension);
            CounterSlot = resource.CounterSlot;
            HasCounter = resource.CounterSlot >= 0;
            CounterBadgeText = HasCounter
                ? string.Create(CultureInfo.InvariantCulture, $"Counter (slot {resource.CounterSlot})")
                : string.Empty;
            IsIndirectArgs = isIndirectArgs || resource.InferredKind == ComputeShaderResourceKind.IndirectArgumentsBuffer;
            IndirectArgsBadgeText = IsIndirectArgs ? "Indirect Args" : string.Empty;
            StorageFormat = resource.StorageFormat ?? string.Empty;
            HasStorageFormat = !string.IsNullOrEmpty(StorageFormat);
            RoleSummary = roleSummary ?? BuildDefaultRoleSummary(ReflectedKindText, CounterBadgeText, IndirectArgsBadgeText, StorageFormat);
        }

        public string Name { get; }
        public string GeneratedName { get; }
        public bool HasGeneratedName { get; }
        public int Slot { get; }
        public string SlotText { get; }
        public int RawBindPoint { get; }
        public bool IsBitPacked { get; }
        public string RawBindPointHex { get; }
        public int SamplerSlot { get; }
        public string SamplerSlotText { get; }
        public int TextureDimension { get; }
        public string TextureDimensionText { get; }
        public ComputeShaderResourceKind ResourceKind { get; }
        public string ReflectedKindText { get; }
        public int CounterSlot { get; }
        public bool HasCounter { get; }
        public string CounterBadgeText { get; }
        public bool IsIndirectArgs { get; }
        public string IndirectArgsBadgeText { get; }
        public string StorageFormat { get; }
        public bool HasStorageFormat { get; }
        public string RoleSummary { get; }

        private static string BuildDefaultRoleSummary(string kindText, string counterBadge, string indirectBadge, string storageFormat)
        {
            var parts = new List<string>(4) { kindText };
            if (!string.IsNullOrEmpty(storageFormat))
            {
                parts.Add($"format={storageFormat}");
            }
            if (!string.IsNullOrEmpty(counterBadge))
            {
                parts.Add(counterBadge);
            }
            if (!string.IsNullOrEmpty(indirectBadge))
            {
                parts.Add(indirectBadge);
            }
            return string.Join(" • ", parts);
        }
    }

    public sealed class ComputeSamplerRowViewModel
    {
        public ComputeSamplerRowViewModel(ComputeShaderBuiltinSamplerReport sampler)
        {
            ArgumentNullException.ThrowIfNull(sampler);
            Name = sampler.HlslSamplerName;
            RawSamplerState = sampler.RawSamplerState;
            RawStateHex = string.Create(CultureInfo.InvariantCulture, $"0x{sampler.RawSamplerState:X8}");
            Slot = sampler.Slot;
            SlotText = ComputeShaderPreviewViewModel.FormatBindSlot("s", sampler.DecodedBindPoint);
            IsComparison = sampler.IsComparison;
            KindText = sampler.IsComparison ? "SamplerComparisonState" : "SamplerState";
            DetailsText = string.Create(
                CultureInfo.InvariantCulture,
                $"filter={sampler.FilterMode}, wrap=({sampler.WrapU},{sampler.WrapV},{sampler.WrapW}), cmp={sampler.CompareMode}");
        }

        public string Name { get; }
        public uint RawSamplerState { get; }
        public string RawStateHex { get; }
        public int Slot { get; }
        public string SlotText { get; }
        public bool IsComparison { get; }
        public string KindText { get; }
        public string DetailsText { get; }
    }

    public sealed class ComputeDiagnosticRowViewModel
    {
        public ComputeDiagnosticRowViewModel(ComputeShaderDiagnostic diagnostic)
        {
            ArgumentNullException.ThrowIfNull(diagnostic);
            Severity = diagnostic.Severity;
            SeverityText = diagnostic.Severity switch
            {
                ComputeShaderDiagnosticSeverity.Error => "Error",
                ComputeShaderDiagnosticSeverity.Warning => "Warning",
                _ => "Info"
            };
            IsError = diagnostic.Severity == ComputeShaderDiagnosticSeverity.Error;
            IsWarning = diagnostic.Severity == ComputeShaderDiagnosticSeverity.Warning;
            Code = diagnostic.Code;
            Message = diagnostic.Message;
            OffsetText = diagnostic.StreamOffset.HasValue
                ? string.Create(CultureInfo.InvariantCulture, $"offset {diagnostic.StreamOffset.Value}")
                : string.Empty;
            HasOffset = diagnostic.StreamOffset.HasValue;
        }

        public ComputeShaderDiagnosticSeverity Severity { get; }
        public string SeverityText { get; }
        public bool IsError { get; }
        public bool IsWarning { get; }
        public string Code { get; }
        public string Message { get; }
        public string OffsetText { get; }
        public bool HasOffset { get; }
    }

    public sealed class ComputeShaderPreviewViewModel : ViewModelBase
    {
        private readonly Action<Action> _dispatchToUi;
        private readonly Dictionary<(int VariantIdx, int KernelParentIdx, int UniqueVariantIdx), ComputeShaderDisassemblyResult> _disassemblyCache = new();

        private ComputeShaderInspectionReport? _report;
        private Action<string>? _copyTextAction;
        private Func<string, string, Task>? _exportFileAction;
        private string? _cachedReconstructedHlsl;

        private bool _hasReport;
        private ComputeShaderViewTab _activeViewTab = ComputeShaderViewTab.Bindings;
        private ComputeVariantOptionViewModel? _selectedVariant;
        private ComputeKernelParentOptionViewModel? _selectedKernelParent;
        private ComputeKernelVariantOptionViewModel? _selectedKernelVariant;
        private ComputeConstantBufferRowViewModel? _selectedConstantBuffer;

        private string _shaderName = string.Empty;
        private string _unityVersionSummary = string.Empty;
        private string _headerSummary = string.Empty;
        private string _threadGroupSizeText = string.Empty;
        private string _dispatchGroups = "", _dispatchWords = "";
        public string DispatchGroups { get => _dispatchGroups; set => SetProperty(ref _dispatchGroups, value); }
        public string DispatchWords { get => _dispatchWords; set => SetProperty(ref _dispatchWords, value); }
        private string _bytecodeSummary = string.Empty;
        private string _keywordsSummary = string.Empty;
        private string _requirementsSummary = string.Empty;
        private string _flagsSummary = string.Empty;
        private string _sourcePathComment = string.Empty;
        private string _statusMessage = string.Empty;
        private string _disassemblyHeaderText = string.Empty;
        private bool _isIncludeOnly;
        private bool _isTypeTreeFallback;
        private bool _hasCounters;
        private bool _hasIndirectArgs;
        private bool _hasWarnings;
        private bool _hasErrors;

        public ComputeShaderPreviewViewModel(Action<Action>? dispatchToUi = null)
        {
            _dispatchToUi = dispatchToUi ?? (static action => action());

            Variants = new BulkObservableCollection<ComputeVariantOptionViewModel>();
            KernelParents = new BulkObservableCollection<ComputeKernelParentOptionViewModel>();
            KernelVariants = new BulkObservableCollection<ComputeKernelVariantOptionViewModel>();
            ConstantBuffers = new BulkObservableCollection<ComputeConstantBufferRowViewModel>();
            ConstantBufferParameters = new BulkObservableCollection<ComputeParamRowViewModel>();
            Textures = new BulkObservableCollection<ComputeResourceRowViewModel>();
            BuiltinSamplers = new BulkObservableCollection<ComputeSamplerRowViewModel>();
            InputBuffers = new BulkObservableCollection<ComputeResourceRowViewModel>();
            OutputBuffers = new BulkObservableCollection<ComputeResourceRowViewModel>();
            CounterAndIndirectSummaryRows = new BulkObservableCollection<ComputeResourceRowViewModel>();
            Diagnostics = new BulkObservableCollection<ComputeDiagnosticRowViewModel>();

            SelectBindingsTabCommand = new RelayCommand(() => ActiveViewTab = ComputeShaderViewTab.Bindings);
            SelectHlslTabCommand = new RelayCommand(() => ActiveViewTab = ComputeShaderViewTab.ReconstructedHlsl);
            SelectDisassemblyTabCommand = new RelayCommand(() => ActiveViewTab = ComputeShaderViewTab.Disassembly);
            CopyReconstructedComputeCommand = new RelayCommand(ExecuteCopyReconstructedCompute, CanCopyReconstructedCompute);
            CopyDisassemblyCommand = new RelayCommand(ExecuteCopyDisassembly, CanCopyDisassembly);
            ExportComputeShaderCommand = new AsyncRelayCommand(ExecuteExportComputeShaderAsync, CanExportComputeShader);
        }

        public ComputeShaderInspectionReport? CurrentReport => _report;

        public BulkObservableCollection<ComputeVariantOptionViewModel> Variants { get; }
        public BulkObservableCollection<ComputeKernelParentOptionViewModel> KernelParents { get; }
        public BulkObservableCollection<ComputeKernelVariantOptionViewModel> KernelVariants { get; }
        public BulkObservableCollection<ComputeConstantBufferRowViewModel> ConstantBuffers { get; }
        public BulkObservableCollection<ComputeParamRowViewModel> ConstantBufferParameters { get; }
        public BulkObservableCollection<ComputeResourceRowViewModel> Textures { get; }
        public BulkObservableCollection<ComputeSamplerRowViewModel> BuiltinSamplers { get; }
        public BulkObservableCollection<ComputeResourceRowViewModel> InputBuffers { get; }
        public BulkObservableCollection<ComputeResourceRowViewModel> OutputBuffers { get; }
        public BulkObservableCollection<ComputeResourceRowViewModel> CounterAndIndirectSummaryRows { get; }
        public BulkObservableCollection<ComputeDiagnosticRowViewModel> Diagnostics { get; }

        public RelayCommand SelectBindingsTabCommand { get; }
        public RelayCommand SelectHlslTabCommand { get; }
        public RelayCommand SelectDisassemblyTabCommand { get; }
        public RelayCommand CopyReconstructedComputeCommand { get; }
        public RelayCommand CopyDisassemblyCommand { get; }
        public AsyncRelayCommand ExportComputeShaderCommand { get; }

        public int CachedDisassemblyCount => _disassemblyCache.Count;

        public bool IsReconstructedHlslCached => _cachedReconstructedHlsl != null;

        public bool HasReport
        {
            get => _hasReport;
            private set
            {
                if (SetProperty(ref _hasReport, value))
                {
                    OnPropertyChanged(nameof(IsLoaded));
                }
            }
        }

        public bool IsLoaded => _hasReport;

        public bool HasVariants => Variants.Count > 0;
        public bool HasNoVariants => _hasReport && Variants.Count == 0;
        public bool HasKernelParents => KernelParents.Count > 0;
        public bool HasKernelVariants => KernelVariants.Count > 0;
        public bool HasConstantBuffers => ConstantBuffers.Count > 0;
        public bool HasConstantBufferParameters => ConstantBufferParameters.Count > 0;
        public bool HasTextures => Textures.Count > 0;
        public bool HasBuiltinSamplers => BuiltinSamplers.Count > 0;
        public bool HasInputBuffers => InputBuffers.Count > 0;
        public bool HasOutputBuffers => OutputBuffers.Count > 0;
        public bool HasCounterOrIndirectSummary => CounterAndIndirectSummaryRows.Count > 0;
        public bool HasDiagnostics => Diagnostics.Count > 0;

        public ComputeShaderViewTab ActiveViewTab
        {
            get => _activeViewTab;
            set
            {
                if (SetProperty(ref _activeViewTab, value))
                {
                    OnPropertyChanged(nameof(IsBindingsTabActive));
                    OnPropertyChanged(nameof(IsHlslTabActive));
                    OnPropertyChanged(nameof(IsDisassemblyTabActive));
                    OnPropertyChanged(nameof(ActiveViewTabLabel));
                    if (value == ComputeShaderViewTab.ReconstructedHlsl)
                    {
                        OnPropertyChanged(nameof(ReconstructedHlslDisplayText));
                    }
                    else if (value == ComputeShaderViewTab.Disassembly)
                    {
                        OnPropertyChanged(nameof(DisassemblyDisplayText));
                        OnPropertyChanged(nameof(DisassemblyHeaderText));
                    }
                }
            }
        }

        public bool IsBindingsTabActive => _activeViewTab == ComputeShaderViewTab.Bindings;
        public bool IsHlslTabActive => _activeViewTab == ComputeShaderViewTab.ReconstructedHlsl;
        public bool IsDisassemblyTabActive => _activeViewTab == ComputeShaderViewTab.Disassembly;

        public string ActiveViewTabLabel => _activeViewTab switch
        {
            ComputeShaderViewTab.ReconstructedHlsl => "Reconstructed .compute HLSL",
            ComputeShaderViewTab.Disassembly => "Bytecode Disassembly",
            _ => "Bindings & Metadata"
        };

        public ComputeVariantOptionViewModel? SelectedVariant
        {
            get => _selectedVariant;
            set
            {
                if (SetProperty(ref _selectedVariant, value))
                {
                    PopulateKernelParentsForSelectedVariant();
                }
            }
        }

        public ComputeKernelParentOptionViewModel? SelectedKernelParent
        {
            get => _selectedKernelParent;
            set
            {
                if (SetProperty(ref _selectedKernelParent, value))
                {
                    PopulateKernelVariantsForSelectedParent();
                }
            }
        }

        public ComputeKernelVariantOptionViewModel? SelectedKernelVariant
        {
            get => _selectedKernelVariant;
            set
            {
                if (SetProperty(ref _selectedKernelVariant, value))
                {
                    DispatchGroups = DispatchWords = "";
                    PopulateDetailsForSelectedKernelVariant();
                    NotifyCommandsCanExecuteChanged();
                }
            }
        }

        public ComputeConstantBufferRowViewModel? SelectedConstantBuffer
        {
            get => _selectedConstantBuffer;
            set
            {
                if (SetProperty(ref _selectedConstantBuffer, value))
                {
                    PopulateConstantBufferParameters();
                }
            }
        }

        public string ShaderName
        {
            get => _shaderName;
            private set => SetProperty(ref _shaderName, value);
        }

        public string UnityVersionSummary
        {
            get => _unityVersionSummary;
            private set => SetProperty(ref _unityVersionSummary, value);
        }

        public string HeaderSummary
        {
            get => _headerSummary;
            private set => SetProperty(ref _headerSummary, value);
        }

        public string ThreadGroupSizeText
        {
            get => _threadGroupSizeText;
            private set => SetProperty(ref _threadGroupSizeText, value);
        }

        public string BytecodeSummary
        {
            get => _bytecodeSummary;
            private set => SetProperty(ref _bytecodeSummary, value);
        }

        public string KeywordsSummary
        {
            get => _keywordsSummary;
            private set => SetProperty(ref _keywordsSummary, value);
        }

        public string RequirementsSummary
        {
            get => _requirementsSummary;
            private set => SetProperty(ref _requirementsSummary, value);
        }

        public string FlagsSummary
        {
            get => _flagsSummary;
            private set => SetProperty(ref _flagsSummary, value);
        }

        public string SourcePathComment
        {
            get => _sourcePathComment;
            private set
            {
                if (SetProperty(ref _sourcePathComment, value))
                {
                    OnPropertyChanged(nameof(HasSourcePathComment));
                }
            }
        }

        public bool HasSourcePathComment => !string.IsNullOrEmpty(_sourcePathComment);

        public string StatusMessage
        {
            get => _statusMessage;
            private set
            {
                if (SetProperty(ref _statusMessage, value))
                {
                    OnPropertyChanged(nameof(HasStatusMessage));
                }
            }
        }

        public bool HasStatusMessage => !string.IsNullOrEmpty(_statusMessage);

        public string DisassemblyHeaderText
        {
            get => _disassemblyHeaderText;
            private set => SetProperty(ref _disassemblyHeaderText, value);
        }

        public bool IsIncludeOnly
        {
            get => _isIncludeOnly;
            private set => SetProperty(ref _isIncludeOnly, value);
        }

        public bool IsTypeTreeFallback
        {
            get => _isTypeTreeFallback;
            private set => SetProperty(ref _isTypeTreeFallback, value);
        }

        public bool HasCounters
        {
            get => _hasCounters;
            private set => SetProperty(ref _hasCounters, value);
        }

        public bool HasIndirectArgs
        {
            get => _hasIndirectArgs;
            private set => SetProperty(ref _hasIndirectArgs, value);
        }

        public bool HasWarnings
        {
            get => _hasWarnings;
            private set => SetProperty(ref _hasWarnings, value);
        }

        public bool HasErrors
        {
            get => _hasErrors;
            private set => SetProperty(ref _hasErrors, value);
        }

        public string ReconstructedHlslText => GetOrBuildReconstructedHlsl();

        public string ReconstructedHlslDisplayText => IsHlslTabActive ? GetOrBuildReconstructedHlsl() : string.Empty;

        public string DisassemblyText => GetOrBuildDisassembly();

        public string DisassemblyDisplayText => IsDisassemblyTabActive ? GetOrBuildDisassembly() : string.Empty;

        public void LoadFromAsset(
            AssetStudio.Object asset,
            Action<string>? copyTextAction = null,
            Func<string, string, Task>? exportFileAction = null)
        {
            ArgumentNullException.ThrowIfNull(asset);
            var report = ComputeShaderInspector.TryInspect(asset);
            Load(report, copyTextAction, exportFileAction);
        }

        public void Load(
            ComputeShaderInspectionReport report,
            Action<string>? copyTextAction = null,
            Func<string, string, Task>? exportFileAction = null)
        {
            ArgumentNullException.ThrowIfNull(report);
            _dispatchToUi(() => LoadCore(report, copyTextAction, exportFileAction));
        }

        public void Clear()
        {
            _dispatchToUi(ClearCore);
        }

        private void LoadCore(
            ComputeShaderInspectionReport report,
            Action<string>? copyTextAction,
            Func<string, string, Task>? exportFileAction)
        {
            _disassemblyCache.Clear();
            _cachedReconstructedHlsl = null;
            _report = report;
            _copyTextAction = copyTextAction;
            _exportFileAction = exportFileAction;

            StatusMessage = string.Empty;
            ShaderName = string.IsNullOrWhiteSpace(report.Name) ? "<Unnamed ComputeShader>" : report.Name;
            UnityVersionSummary = FormatUnityVersionSummary(report.UnityVersion, report.EffectiveUnityVersion);
            HeaderSummary = BuildHeaderSummary(report);
            IsIncludeOnly = report.IsIncludeOnly;
            IsTypeTreeFallback = report.ParsedWithTypeTreeFallback;

            if (_activeViewTab != ComputeShaderViewTab.Bindings)
            {
                _activeViewTab = ComputeShaderViewTab.Bindings;
                OnPropertyChanged(nameof(ActiveViewTab));
                OnPropertyChanged(nameof(IsBindingsTabActive));
                OnPropertyChanged(nameof(IsHlslTabActive));
                OnPropertyChanged(nameof(IsDisassemblyTabActive));
                OnPropertyChanged(nameof(ActiveViewTabLabel));
            }

            HasReport = true;

            var variantOptions = new ComputeVariantOptionViewModel[report.Variants.Count];
            for (int i = 0; i < report.Variants.Count; i++)
            {
                variantOptions[i] = new ComputeVariantOptionViewModel(i, report.Variants[i]);
            }

            _selectedVariant = null;
            _selectedKernelParent = null;
            _selectedKernelVariant = null;
            _selectedConstantBuffer = null;

            Variants.ReplaceAll(variantOptions);
            OnPropertyChanged(nameof(HasVariants));
            OnPropertyChanged(nameof(HasNoVariants));

            if (variantOptions.Length > 0)
            {
                SelectedVariant = variantOptions[0];
            }
            else
            {
                PopulateKernelParentsForSelectedVariant();
            }

            OnPropertyChanged(nameof(CurrentReport));
            OnPropertyChanged(nameof(ReconstructedHlslDisplayText));
            OnPropertyChanged(nameof(DisassemblyDisplayText));
            NotifyCommandsCanExecuteChanged();
        }

        private void ClearCore()
        {
            _disassemblyCache.Clear();
            _cachedReconstructedHlsl = null;
            _report = null;
            _copyTextAction = null;
            _exportFileAction = null;

            _selectedVariant = null;
            _selectedKernelParent = null;
            _selectedKernelVariant = null;
            _selectedConstantBuffer = null;
            OnPropertyChanged(nameof(SelectedVariant));
            OnPropertyChanged(nameof(SelectedKernelParent));
            OnPropertyChanged(nameof(SelectedKernelVariant));
            OnPropertyChanged(nameof(SelectedConstantBuffer));

            ClearCollectionIfNonEmpty(Variants);
            ClearCollectionIfNonEmpty(KernelParents);
            ClearCollectionIfNonEmpty(KernelVariants);
            ClearCollectionIfNonEmpty(ConstantBuffers);
            ClearCollectionIfNonEmpty(ConstantBufferParameters);
            ClearCollectionIfNonEmpty(Textures);
            ClearCollectionIfNonEmpty(BuiltinSamplers);
            ClearCollectionIfNonEmpty(InputBuffers);
            ClearCollectionIfNonEmpty(OutputBuffers);
            ClearCollectionIfNonEmpty(CounterAndIndirectSummaryRows);
            ClearCollectionIfNonEmpty(Diagnostics);

            HasReport = false;
            ShaderName = string.Empty;
            UnityVersionSummary = string.Empty;
            HeaderSummary = string.Empty;
            ThreadGroupSizeText = string.Empty;
            BytecodeSummary = string.Empty;
            KeywordsSummary = string.Empty;
            RequirementsSummary = string.Empty;
            FlagsSummary = string.Empty;
            SourcePathComment = string.Empty;
            StatusMessage = string.Empty;
            DisassemblyHeaderText = string.Empty;
            IsIncludeOnly = false;
            IsTypeTreeFallback = false;
            HasCounters = false;
            HasIndirectArgs = false;
            HasWarnings = false;
            HasErrors = false;

            if (_activeViewTab != ComputeShaderViewTab.Bindings)
            {
                _activeViewTab = ComputeShaderViewTab.Bindings;
                OnPropertyChanged(nameof(ActiveViewTab));
                OnPropertyChanged(nameof(IsBindingsTabActive));
                OnPropertyChanged(nameof(IsHlslTabActive));
                OnPropertyChanged(nameof(IsDisassemblyTabActive));
                OnPropertyChanged(nameof(ActiveViewTabLabel));
            }

            NotifyCollectionFlagsChanged();
            OnPropertyChanged(nameof(CurrentReport));
            OnPropertyChanged(nameof(ReconstructedHlslDisplayText));
            OnPropertyChanged(nameof(DisassemblyDisplayText));
            NotifyCommandsCanExecuteChanged();
        }

        private void PopulateKernelParentsForSelectedVariant()
        {
            var variant = _selectedVariant?.Variant;
            if (variant == null || variant.KernelParents.Count == 0)
            {
                _selectedKernelParent = null;
                OnPropertyChanged(nameof(SelectedKernelParent));
                ClearCollectionIfNonEmpty(KernelParents);
                OnPropertyChanged(nameof(HasKernelParents));
                PopulateKernelVariantsForSelectedParent();
                return;
            }

            var parents = new ComputeKernelParentOptionViewModel[variant.KernelParents.Count];
            for (int i = 0; i < variant.KernelParents.Count; i++)
            {
                parents[i] = new ComputeKernelParentOptionViewModel(i, variant.KernelParents[i]);
            }

            _selectedKernelParent = null;
            KernelParents.ReplaceAll(parents);
            OnPropertyChanged(nameof(HasKernelParents));
            SelectedKernelParent = parents[0];
        }

        private void PopulateKernelVariantsForSelectedParent()
        {
            var parent = _selectedKernelParent?.KernelParent;
            if (parent == null || parent.UniqueVariants.Count == 0)
            {
                _selectedKernelVariant = null;
                OnPropertyChanged(nameof(SelectedKernelVariant));
                ClearCollectionIfNonEmpty(KernelVariants);
                OnPropertyChanged(nameof(HasKernelVariants));
                PopulateDetailsForSelectedKernelVariant();
                return;
            }

            var variants = new ComputeKernelVariantOptionViewModel[parent.UniqueVariants.Count];
            for (int i = 0; i < parent.UniqueVariants.Count; i++)
            {
                variants[i] = new ComputeKernelVariantOptionViewModel(i, parent.UniqueVariants[i]);
            }

            _selectedKernelVariant = null;
            KernelVariants.ReplaceAll(variants);
            OnPropertyChanged(nameof(HasKernelVariants));
            SelectedKernelVariant = variants[0];
        }

        private void PopulateDetailsForSelectedKernelVariant()
        {
            var report = _report;
            var variantOption = _selectedVariant;
            var parentOption = _selectedKernelParent;
            var kernelOption = _selectedKernelVariant;
            var kernel = kernelOption?.KernelVariant;

            if (report == null || kernel == null)
            {
                _selectedConstantBuffer = null;
                OnPropertyChanged(nameof(SelectedConstantBuffer));
                ClearCollectionIfNonEmpty(ConstantBuffers);
                ClearCollectionIfNonEmpty(ConstantBufferParameters);
                ClearCollectionIfNonEmpty(Textures);
                ClearCollectionIfNonEmpty(BuiltinSamplers);
                ClearCollectionIfNonEmpty(InputBuffers);
                ClearCollectionIfNonEmpty(OutputBuffers);
                ClearCollectionIfNonEmpty(CounterAndIndirectSummaryRows);

                ThreadGroupSizeText = string.Empty;
                BytecodeSummary = string.Empty;
                KeywordsSummary = string.Empty;
                RequirementsSummary = string.Empty;
                SourcePathComment = string.Empty;
                DisassemblyHeaderText = report == null
                    ? string.Empty
                    : (report.IsIncludeOnly ? "No compiled variants (include-only asset)." : "No kernel variant selected.");

                PopulateDiagnostics(report, null);
                UpdateFlags(report, variantOption?.Variant, null);
                NotifyCollectionFlagsChanged();

                if (IsDisassemblyTabActive)
                {
                    OnPropertyChanged(nameof(DisassemblyText));
                    OnPropertyChanged(nameof(DisassemblyDisplayText));
                }
                return;
            }

            ThreadGroupSizeText = kernelOption!.ThreadGroupSizeText;
            BytecodeSummary = BuildBytecodeSummary(kernel);
            KeywordsSummary = BuildKeywordsSummary(parentOption?.KernelParent, kernel);
            RequirementsSummary = kernelOption.RequirementsText;
            SourcePathComment = kernel.BytecodeReflection.SourcePathComment ?? string.Empty;

            // Constant buffers
            var cbRows = new ComputeConstantBufferRowViewModel[kernel.ConstantBuffers.Count];
            for (int i = 0; i < kernel.ConstantBuffers.Count; i++)
            {
                cbRows[i] = new ComputeConstantBufferRowViewModel(kernel.ConstantBuffers[i]);
            }
            _selectedConstantBuffer = null;
            ConstantBuffers.ReplaceAll(cbRows);
            if (cbRows.Length > 0)
            {
                SelectedConstantBuffer = cbRows[0];
            }
            else
            {
                OnPropertyChanged(nameof(SelectedConstantBuffer));
                PopulateConstantBufferParameters();
            }

            // Textures
            var texRows = new ComputeResourceRowViewModel[kernel.Textures.Count];
            for (int i = 0; i < kernel.Textures.Count; i++)
            {
                texRows[i] = new ComputeResourceRowViewModel(kernel.Textures[i], "t", isIndirectArgs: false);
            }
            Textures.ReplaceAll(texRows);

            // Built-in samplers
            var samplerRows = new ComputeSamplerRowViewModel[kernel.BuiltinSamplers.Count];
            for (int i = 0; i < kernel.BuiltinSamplers.Count; i++)
            {
                samplerRows[i] = new ComputeSamplerRowViewModel(kernel.BuiltinSamplers[i]);
            }
            BuiltinSamplers.ReplaceAll(samplerRows);

            var indirectSet = new HashSet<ComputeShaderResourceReport>(kernel.IndirectArgumentBuffers, ReferenceEqualityComparer.Instance);
            var counterSet = new HashSet<ComputeShaderResourceReport>(kernel.CounterResources, ReferenceEqualityComparer.Instance);

            // Input buffers
            var inRows = new ComputeResourceRowViewModel[kernel.InBuffers.Count];
            for (int i = 0; i < kernel.InBuffers.Count; i++)
            {
                var r = kernel.InBuffers[i];
                bool isIndirect = indirectSet.Contains(r) || r.InferredKind == ComputeShaderResourceKind.IndirectArgumentsBuffer;
                inRows[i] = new ComputeResourceRowViewModel(r, "t", isIndirectArgs: isIndirect);
            }
            InputBuffers.ReplaceAll(inRows);

            // Output buffers
            var outRows = new ComputeResourceRowViewModel[kernel.OutBuffers.Count];
            for (int i = 0; i < kernel.OutBuffers.Count; i++)
            {
                var r = kernel.OutBuffers[i];
                bool isIndirect = indirectSet.Contains(r) || r.InferredKind == ComputeShaderResourceKind.IndirectArgumentsBuffer;
                outRows[i] = new ComputeResourceRowViewModel(r, "u", isIndirectArgs: isIndirect);
            }
            OutputBuffers.ReplaceAll(outRows);

            // Dedicated counters & indirect args summary
            var summaryRows = new List<ComputeResourceRowViewModel>(kernel.CounterResources.Count + kernel.IndirectArgumentBuffers.Count);
            var emittedSummary = new HashSet<ComputeShaderResourceReport>(ReferenceEqualityComparer.Instance);

            for (int i = 0; i < kernel.CounterResources.Count; i++)
            {
                var r = kernel.CounterResources[i];
                if (!emittedSummary.Add(r))
                {
                    continue;
                }
                bool alsoIndirect = indirectSet.Contains(r) || r.InferredKind == ComputeShaderResourceKind.IndirectArgumentsBuffer;
                string role = alsoIndirect
                    ? string.Create(CultureInfo.InvariantCulture, $"Counter (slot {r.CounterSlot}) + Indirect Args • {FormatResourceKind(r.InferredKind, r.TextureDimension)}")
                    : string.Create(CultureInfo.InvariantCulture, $"Counter (slot {r.CounterSlot}) • {FormatResourceKind(r.InferredKind, r.TextureDimension)}");
                summaryRows.Add(new ComputeResourceRowViewModel(r, "u", isIndirectArgs: alsoIndirect, roleSummary: role));
            }

            for (int i = 0; i < kernel.IndirectArgumentBuffers.Count; i++)
            {
                var r = kernel.IndirectArgumentBuffers[i];
                if (!emittedSummary.Add(r))
                {
                    continue;
                }
                bool isOutput = kernel.OutBuffers.Contains(r, ReferenceEqualityComparer.Instance);
                string prefix = isOutput ? "u" : "t";
                string direction = isOutput ? "Output Buffer" : "Input Buffer";
                bool hasCounter = counterSet.Contains(r) || r.CounterSlot >= 0;
                string role = hasCounter
                    ? string.Create(CultureInfo.InvariantCulture, $"Indirect Arguments + Counter (slot {r.CounterSlot}) • {direction}")
                    : $"Indirect Arguments • {direction} ({FormatResourceKind(r.InferredKind, r.TextureDimension)})";
                summaryRows.Add(new ComputeResourceRowViewModel(r, prefix, isIndirectArgs: true, roleSummary: role));
            }

            CounterAndIndirectSummaryRows.ReplaceAll(summaryRows);

            PopulateDiagnostics(report, kernel);
            UpdateFlags(report, variantOption?.Variant, kernel);
            NotifyCollectionFlagsChanged();

            DisassemblyHeaderText = BuildDisassemblyHeader(kernel, diagnostic: null);

            if (IsDisassemblyTabActive)
            {
                OnPropertyChanged(nameof(DisassemblyText));
                OnPropertyChanged(nameof(DisassemblyDisplayText));
            }
        }

        private void PopulateConstantBufferParameters()
        {
            var cb = _selectedConstantBuffer;
            if (cb == null || cb.Parameters.Count == 0)
            {
                ClearCollectionIfNonEmpty(ConstantBufferParameters);
            }
            else
            {
                ConstantBufferParameters.ReplaceAll(cb.Parameters);
            }
            OnPropertyChanged(nameof(HasConstantBufferParameters));
        }

        private void PopulateDiagnostics(ComputeShaderInspectionReport? report, ComputeShaderKernelVariantReport? kernel)
        {
            var rows = new List<ComputeDiagnosticRowViewModel>();
            if (report != null)
            {
                for (int i = 0; i < report.Diagnostics.Count; i++)
                {
                    rows.Add(new ComputeDiagnosticRowViewModel(report.Diagnostics[i]));
                }
            }
            if (kernel != null)
            {
                for (int i = 0; i < kernel.Diagnostics.Count; i++)
                {
                    rows.Add(new ComputeDiagnosticRowViewModel(kernel.Diagnostics[i]));
                }
            }
            Diagnostics.ReplaceAll(rows);
            OnPropertyChanged(nameof(HasDiagnostics));
        }

        private void UpdateFlags(
            ComputeShaderInspectionReport? report,
            ComputeShaderVariantReport? variant,
            ComputeShaderKernelVariantReport? kernel)
        {
            if (report == null)
            {
                HasCounters = false;
                HasIndirectArgs = false;
                HasWarnings = false;
                HasErrors = false;
                FlagsSummary = string.Empty;
                return;
            }

            bool hasCounters = kernel != null
                ? kernel.CounterResources.Count > 0
                : report.Variants.Any(static v => v.KernelParents.Any(static p => p.UniqueVariants.Any(static u => u.CounterResources.Count > 0)));

            bool hasIndirect = kernel != null
                ? kernel.IndirectArgumentBuffers.Count > 0
                : report.Variants.Any(static v => v.KernelParents.Any(static p => p.UniqueVariants.Any(static u => u.IndirectArgumentBuffers.Count > 0)));

            bool hasErrors = !report.Success || Diagnostics.Any(static d => d.IsError);
            bool hasWarnings = (variant != null && !variant.ResourcesResolved) || Diagnostics.Any(static d => d.IsWarning);

            HasCounters = hasCounters;
            HasIndirectArgs = hasIndirect;
            HasWarnings = hasWarnings;
            HasErrors = hasErrors;

            var flags = new List<string>(7);
            if (report.IsIncludeOnly) flags.Add("Include-Only");
            if (report.ParsedWithTypeTreeFallback) flags.Add("TypeTree Fallback");
            if (!report.Success) flags.Add("Parse Error");
            if (variant != null && !variant.ResourcesResolved) flags.Add("Resources Unresolved");
            if (hasCounters) flags.Add("Has Counters");
            if (hasIndirect) flags.Add("Has Indirect Args");
            if (hasErrors) flags.Add("Has Errors");
            else if (hasWarnings) flags.Add("Has Warnings");

            FlagsSummary = flags.Count > 0 ? string.Join(" • ", flags) : "Clean";
        }

        private string GetOrBuildReconstructedHlsl()
        {
            if (_report == null)
            {
                return string.Empty;
            }

            if (_cachedReconstructedHlsl == null)
            {
                _cachedReconstructedHlsl = ComputeShaderExporter.ReconstructComputeShader(_report);
            }
            return _cachedReconstructedHlsl;
        }

        private string GetOrBuildDisassembly()
        {
            if (_report == null)
            {
                return string.Empty;
            }

            var variantOption = _selectedVariant;
            var parentOption = _selectedKernelParent;
            var kernelOption = _selectedKernelVariant;
            if (variantOption == null || parentOption == null || kernelOption == null)
            {
                if (!_report.Success)
                {
                    return "// Disassembly unavailable because the ComputeShader payload failed to parse.";
                }
                if (_report.IsIncludeOnly)
                {
                    return "// This ComputeShader contains zero compiled variants (include-only or stripped asset).";
                }
                return "// Select a kernel variant to inspect disassembly.";
            }

            var key = (variantOption.Index, parentOption.Index, kernelOption.Index);
            if (!_disassemblyCache.TryGetValue(key, out var result))
            {
                result = ComputeShaderInspector.DisassembleKernel(kernelOption.KernelVariant);
                _disassemblyCache[key] = result;
            }

            string header = BuildDisassemblyHeader(kernelOption.KernelVariant, result.Diagnostic);
            if (!string.Equals(_disassemblyHeaderText, header, StringComparison.Ordinal))
            {
                DisassemblyHeaderText = header;
            }

            return result.Text;
        }

        private bool CanCopyReconstructedCompute() => _hasReport && _copyTextAction != null;

        private void ExecuteCopyReconstructedCompute()
        {
            if (_copyTextAction == null || _report == null)
            {
                return;
            }

            string text = GetOrBuildReconstructedHlsl();
            _copyTextAction(text);
            StatusMessage = "Copied reconstructed .compute HLSL to clipboard.";
        }

        private bool CanCopyDisassembly() => _hasReport && _selectedKernelVariant != null && _copyTextAction != null;

        private void ExecuteCopyDisassembly()
        {
            if (_copyTextAction == null || _selectedKernelVariant == null)
            {
                return;
            }

            string text = GetOrBuildDisassembly();
            _copyTextAction(text);
            StatusMessage = "Copied kernel disassembly to clipboard.";
        }

        private bool CanExportComputeShader() => _hasReport && _exportFileAction != null;

        private async Task ExecuteExportComputeShaderAsync()
        {
            if (_exportFileAction == null || _report == null)
            {
                return;
            }

            try
            {
                string suggestedName = BuildSuggestedExportFileName(ShaderName);
                string content = GetOrBuildReconstructedHlsl();
                await _exportFileAction(suggestedName, content).ConfigureAwait(false);
                _dispatchToUi(() => StatusMessage = $"Exported {suggestedName}");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _dispatchToUi(() => StatusMessage = $"Export failed: {ex.Message}");
            }
        }

        private void NotifyCommandsCanExecuteChanged()
        {
            CopyReconstructedComputeCommand.NotifyCanExecuteChanged();
            CopyDisassemblyCommand.NotifyCanExecuteChanged();
            ExportComputeShaderCommand.NotifyCanExecuteChanged();
        }

        private void NotifyCollectionFlagsChanged()
        {
            OnPropertyChanged(nameof(HasVariants));
            OnPropertyChanged(nameof(HasNoVariants));
            OnPropertyChanged(nameof(HasKernelParents));
            OnPropertyChanged(nameof(HasKernelVariants));
            OnPropertyChanged(nameof(HasConstantBuffers));
            OnPropertyChanged(nameof(HasConstantBufferParameters));
            OnPropertyChanged(nameof(HasTextures));
            OnPropertyChanged(nameof(HasBuiltinSamplers));
            OnPropertyChanged(nameof(HasInputBuffers));
            OnPropertyChanged(nameof(HasOutputBuffers));
            OnPropertyChanged(nameof(HasCounterOrIndirectSummary));
            OnPropertyChanged(nameof(HasDiagnostics));
        }

        private static void ClearCollectionIfNonEmpty<T>(BulkObservableCollection<T> collection)
        {
            if (collection.Count > 0)
            {
                collection.Clear();
            }
        }

        internal static string FormatPlatformDisplayName(ComputeShaderRenderer renderer) => renderer switch
        {
            ComputeShaderRenderer.OpenGL => "OpenGL 2",
            ComputeShaderRenderer.Direct3D9 => "Direct3D 9",
            ComputeShaderRenderer.Direct3D11 => "Direct3D 11",
            ComputeShaderRenderer.Null => "Null",
            ComputeShaderRenderer.OpenGLES20 => "OpenGL ES 2.0",
            ComputeShaderRenderer.OpenGLES30 => "OpenGL ES 3.0",
            ComputeShaderRenderer.PlayStation4 => "PlayStation 4",
            ComputeShaderRenderer.XboxOne => "Xbox One",
            ComputeShaderRenderer.Metal => "Metal",
            ComputeShaderRenderer.OpenGLCore => "OpenGL Core",
            ComputeShaderRenderer.Direct3D12 => "Direct3D 12",
            ComputeShaderRenderer.Vulkan => "Vulkan",
            ComputeShaderRenderer.Switch => "Switch",
            ComputeShaderRenderer.XboxOneD3D12 => "Xbox One D3D12",
            ComputeShaderRenderer.GameCoreXboxOne => "GameCore Xbox One",
            ComputeShaderRenderer.GameCoreScarlett => "GameCore Xbox Series",
            ComputeShaderRenderer.PlayStation5 => "PlayStation 5",
            ComputeShaderRenderer.PlayStation5Nggc => "PlayStation 5 NGGC",
            ComputeShaderRenderer.WebGpu => "WebGPU",
            ComputeShaderRenderer.Switch2 => "Switch 2",
            _ => ComputeShaderInspector.GetRendererDisplayName(renderer)
        };

        internal static string FormatBytecodeFormatLabel(ComputeShaderBytecodeFormat format) => format switch
        {
            ComputeShaderBytecodeFormat.Dxbc => "DXBC",
            ComputeShaderBytecodeFormat.Dxil => "DXIL",
            ComputeShaderBytecodeFormat.SpirV => "SPIR-V",
            ComputeShaderBytecodeFormat.SmolV => "SMOL-V",
            ComputeShaderBytecodeFormat.Glsl => "GLSL",
            ComputeShaderBytecodeFormat.MetalMsl => "Metal MSL",
            ComputeShaderBytecodeFormat.MetalLib => "MetalLib",
            ComputeShaderBytecodeFormat.WgslGwcs => "WGSL (GWCS)",
            ComputeShaderBytecodeFormat.Wgsl => "WGSL",
            ComputeShaderBytecodeFormat.Empty => "Empty",
            _ => "Unknown"
        };

        internal static string FormatByteSize(long bytes)
        {
            if (bytes < 1024L)
            {
                return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
            }
            double kb = bytes / 1024.0;
            if (kb < 1024.0)
            {
                return string.Create(CultureInfo.InvariantCulture, $"{kb:0.##} KB");
            }
            double mb = kb / 1024.0;
            return string.Create(CultureInfo.InvariantCulture, $"{mb:0.##} MB");
        }

        internal static string FormatBindSlot(string prefix, ComputeShaderDecodedBindPoint decoded)
        {
            if (decoded.Slot < 0)
            {
                return "-";
            }

            if (decoded.DescriptorSet > 0)
            {
                return string.Create(CultureInfo.InvariantCulture, $"set {decoded.DescriptorSet} / {prefix}{decoded.Slot}");
            }

            return string.Create(CultureInfo.InvariantCulture, $"{prefix}{decoded.Slot}");
        }

        internal static string FormatTextureDimension(int texDimension) => texDimension switch
        {
            1 => "None",
            2 => "Texture2D",
            3 => "Texture3D",
            4 => "TextureCube",
            5 => "Texture2DArray",
            6 => "TextureCubeArray",
            _ => "-"
        };

        internal static string FormatResourceKind(ComputeShaderResourceKind kind, int texDimension) => kind switch
        {
            ComputeShaderResourceKind.ConstantBuffer => "ConstantBuffer",
            ComputeShaderResourceKind.Texture => FormatTextureDimension(texDimension) is var d && d != "-" ? d : "Texture",
            ComputeShaderResourceKind.Sampler => "SamplerState",
            ComputeShaderResourceKind.StructuredBuffer => "StructuredBuffer",
            ComputeShaderResourceKind.RWStructuredBuffer => "RWStructuredBuffer",
            ComputeShaderResourceKind.AppendStructuredBuffer => "AppendStructuredBuffer",
            ComputeShaderResourceKind.ConsumeStructuredBuffer => "ConsumeStructuredBuffer",
            ComputeShaderResourceKind.CounterStructuredBuffer => "RWStructuredBuffer (Counter)",
            ComputeShaderResourceKind.ByteAddressBuffer => "ByteAddressBuffer",
            ComputeShaderResourceKind.RWByteAddressBuffer => "RWByteAddressBuffer",
            ComputeShaderResourceKind.RWTexture => texDimension switch
            {
                3 => "RWTexture3D",
                5 => "RWTexture2DArray",
                _ => "RWTexture2D"
            },
            ComputeShaderResourceKind.IndirectArgumentsBuffer => "IndirectArgumentsBuffer",
            ComputeShaderResourceKind.Buffer => "Buffer",
            ComputeShaderResourceKind.RWBuffer => "RWBuffer",
            ComputeShaderResourceKind.RayTracingAccelerationStructure => "RaytracingAccelerationStructure",
            _ => "Unknown"
        };

        internal static string FormatParamHlslType(ComputeShaderParamReport param)
        {
            string scalar = param.Type switch
            {
                ComputeShaderParamType.Float => "float",
                ComputeShaderParamType.Int => "int",
                ComputeShaderParamType.Bool => "bool",
                ComputeShaderParamType.Half => "half",
                ComputeShaderParamType.Short => "short",
                ComputeShaderParamType.UInt => "uint",
                _ => "float"
            };

            uint rows = param.RowCount == 0 ? 1u : param.RowCount;
            uint cols = param.ColCount == 0 ? 1u : param.ColCount;

            string baseType;
            if (rows > 1 && cols > 1)
            {
                baseType = string.Create(CultureInfo.InvariantCulture, $"{scalar}{rows}x{cols}");
            }
            else if (cols > 1)
            {
                baseType = string.Create(CultureInfo.InvariantCulture, $"{scalar}{cols}");
            }
            else if (rows > 1)
            {
                baseType = string.Create(CultureInfo.InvariantCulture, $"{scalar}{rows}");
            }
            else
            {
                baseType = scalar;
            }

            return param.ArraySize > 1
                ? string.Create(CultureInfo.InvariantCulture, $"{baseType}[{param.ArraySize}]")
                : baseType;
        }

        internal static string FormatRequirementsSummary(long requirements)
        {
            if (requirements == 0L)
            {
                return "Baseline (0x0)";
            }

            var tokens = new List<string>(8);
            if ((requirements & (1L << 14)) != 0) tokens.Add("compute");
            if ((requirements & (1L << 8)) != 0) tokens.Add("2darray");
            if ((requirements & (1L << 11)) != 0) tokens.Add("cubearray");
            if ((requirements & (1L << 15)) != 0) tokens.Add("randomwrite");
            if ((requirements & (1L << 22)) != 0) tokens.Add("waveops");
            if ((requirements & (1L << 23)) != 0) tokens.Add("int64");
            if ((requirements & (1L << 25)) != 0) tokens.Add("native16bit");

            return tokens.Count > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{string.Join(", ", tokens)} (0x{requirements:X})")
                : string.Create(CultureInfo.InvariantCulture, $"0x{requirements:X}");
        }

        private static string FormatUnityVersionSummary(int[] rawVersion, int[] effectiveVersion)
        {
            string raw = rawVersion.Length > 0 ? string.Join(".", rawVersion) : "Unknown";
            string effective = effectiveVersion.Length > 0 ? string.Join(".", effectiveVersion) : raw;
            return string.Equals(raw, effective, StringComparison.Ordinal)
                ? $"Unity {raw}"
                : $"Unity {raw} (Base {effective})";
        }

        private static string BuildHeaderSummary(ComputeShaderInspectionReport report)
        {
            if (!report.Success)
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"Parse failed • {FormatByteSize(report.TotalPayloadBytes)} payload • {report.Diagnostics.Count} diagnostic(s)");
            }

            if (report.IsIncludeOnly)
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"0 platforms • Include-Only / Stripped • {FormatByteSize(report.TotalPayloadBytes)} payload");
            }

            string platformLabel = report.Variants.Count == 1 ? "1 platform" : $"{report.Variants.Count.ToString(CultureInfo.InvariantCulture)} platforms";
            string kernelLabel = report.TotalKernelParentCount == 1 ? "1 kernel" : $"{report.TotalKernelParentCount.ToString(CultureInfo.InvariantCulture)} kernels";
            string variantLabel = report.TotalUniqueVariantCount == 1 ? "1 variant" : $"{report.TotalUniqueVariantCount.ToString(CultureInfo.InvariantCulture)} variants";
            return $"{platformLabel} • {kernelLabel} • {variantLabel} • {FormatByteSize(report.TotalPayloadBytes)} payload";
        }

        private static string BuildBytecodeSummary(ComputeShaderKernelVariantReport kernel)
        {
            var parts = new List<string>(5)
            {
                FormatBytecodeFormatLabel(kernel.BytecodeFormat),
                FormatByteSize(kernel.BytecodeSize)
            };

            if (!string.IsNullOrEmpty(kernel.BytecodeReflection.ShaderModel))
            {
                parts.Add(kernel.BytecodeReflection.ShaderModel!);
            }

            if (!string.IsNullOrEmpty(kernel.BytecodeReflection.EntryPoint))
            {
                parts.Add($"entry={kernel.BytecodeReflection.EntryPoint}");
            }

            if (kernel.BytecodeReflection.ContainerChunks.Count > 0)
            {
                parts.Add($"chunks=[{string.Join(",", kernel.BytecodeReflection.ContainerChunks)}]");
            }

            if (kernel.BytecodeReflection.WebGpuStorageFormats.Count > 0)
            {
                parts.Add($"gwcsFormats={kernel.BytecodeReflection.WebGpuStorageFormats.Count.ToString(CultureInfo.InvariantCulture)}");
            }

            return string.Join(" • ", parts);
        }

        private static string BuildKeywordsSummary(
            ComputeShaderKernelParentReport? parent,
            ComputeShaderKernelVariantReport kernel)
        {
            var parts = new List<string>(6);
            string active = kernel.Keywords.Count > 0
                ? string.Join(" ", kernel.Keywords)
                : (!string.IsNullOrEmpty(kernel.CacheKey) ? kernel.CacheKey : "<default>");
            parts.Add($"Active: {active}");

            if (kernel.KeywordAliases.Count > 1)
            {
                parts.Add($"Variant Aliases: {kernel.KeywordAliases.Count.ToString(CultureInfo.InvariantCulture)}");
            }

            if (parent != null)
            {
                if (parent.GlobalKeywords.Count > 0)
                {
                    parts.Add($"Global: {string.Join(", ", parent.GlobalKeywords)}");
                }
                if (parent.LocalKeywords.Count > 0)
                {
                    parts.Add($"Local: {string.Join(", ", parent.LocalKeywords)}");
                }
                if (parent.DynamicKeywords.Count > 0)
                {
                    parts.Add($"Dynamic: {string.Join(", ", parent.DynamicKeywords)}");
                }
                if (parent.ValidKeywords.Count > 0)
                {
                    parts.Add($"Valid: {string.Join(", ", parent.ValidKeywords)}");
                }
                if (parent.InvalidKeywords.Count > 0)
                {
                    parts.Add($"Invalid: {string.Join(", ", parent.InvalidKeywords)}");
                }
            }

            return string.Join(" | ", parts);
        }

        private static string BuildDisassemblyHeader(ComputeShaderKernelVariantReport kernel, string? diagnostic)
        {
            var sb = new StringBuilder(128);
            sb.Append(FormatPlatformDisplayName(kernel.TargetRenderer))
              .Append(" • ")
              .Append(kernel.KernelName)
              .Append(" #")
              .Append(kernel.UniqueVariantIndex.ToString(CultureInfo.InvariantCulture))
              .Append(" • ")
              .Append(FormatBytecodeFormatLabel(kernel.BytecodeFormat))
              .Append(" (")
              .Append(FormatByteSize(kernel.BytecodeSize))
              .Append(')');

            if (!string.IsNullOrEmpty(kernel.BytecodeReflection.ShaderModel))
            {
                sb.Append(" • ").Append(kernel.BytecodeReflection.ShaderModel);
            }

            if (!string.IsNullOrEmpty(diagnostic))
            {
                sb.Append(" — ").Append(diagnostic);
            }

            return sb.ToString();
        }

        private static string BuildSuggestedExportFileName(string shaderName)
        {
            string baseName = string.IsNullOrWhiteSpace(shaderName) ? "ComputeShader" : shaderName.Trim();
            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(baseName.Length + 8);
            for (int i = 0; i < baseName.Length; i++)
            {
                char ch = baseName[i];
                sb.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
            }
            string clean = sb.ToString().Trim();
            if (string.IsNullOrEmpty(clean))
            {
                clean = "ComputeShader";
            }
            return clean.EndsWith(".compute", StringComparison.OrdinalIgnoreCase)
                ? clean
                : clean + ".compute";
        }
    }
}
