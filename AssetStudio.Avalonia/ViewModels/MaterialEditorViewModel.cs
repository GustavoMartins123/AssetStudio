#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services.Editing;
using AssetStudio.Editing;
using AssetStudio.Models;
using UnityColor = AssetStudio.Color;

namespace AssetStudio.Avalonia.ViewModels
{
    public enum MaterialEditorDialogOutcome
    {
        Cancelled,
        SaveImmediate,
        AddToBatchQueue
    }

    public readonly record struct PreviewRgbaColor(byte A, byte R, byte G, byte B)
    {
        public string ToArgbHex() =>
            string.Create(CultureInfo.InvariantCulture, $"#{A:X2}{R:X2}{G:X2}{B:X2}");
    }

    public sealed record MaterialTextureChoice(
        string DisplayName,
        int FileId,
        long PathId,
        string? SourceFileLabel = null,
        string? SourceDiskPath = null,
        string? SerializedFileName = null,
        string? DimensionsText = null,
        byte[]? ThumbnailPngBytes = null)
    {
        public string IdSummary => string.Create(CultureInfo.InvariantCulture, $"FileID {FileId}, PathID {PathId}");

        public string FullLabel => string.Create(CultureInfo.InvariantCulture, $"{DisplayName} (FileID {FileId}, PathID {PathId})");

        public bool HasSourceFileLabel => !string.IsNullOrWhiteSpace(SourceFileLabel);

        public bool HasDimensionsText => !string.IsNullOrWhiteSpace(DimensionsText);

        public bool HasThumbnail => ThumbnailPngBytes is { Length: > 0 };

        public string CompactSubtitle =>
            MaterialEditorDomainService.Default.FormatTextureChoiceCompactSubtitle(SourceFileLabel, DimensionsText, IdSummary);

        public override string ToString() => FullLabel;
    }

    public sealed record MaterialPendingLocalTextureEdit(
        string SlotPropertyName,
        int TargetFileId,
        long TargetPathId,
        string TargetTextureName,
        string? TargetSerializedFileName,
        string? TargetSourceDiskPath,
        string LocalImageFilePath,
        int ImageWidth,
        int ImageHeight);

    public sealed record MaterialEditorTextureSnapshot(
        string PropertyName,
        int FileId,
        long PathId,
        Vector2 Scale,
        Vector2 Offset);

    public sealed record MaterialEditorSnapshot(
        string MaterialName,
        long PathId,
        IReadOnlyList<KeyValuePair<string, UnityColor>> Colors,
        IReadOnlyList<KeyValuePair<string, float>> Floats,
        IReadOnlyList<KeyValuePair<string, int>> Ints,
        IReadOnlyList<MaterialEditorTextureSnapshot> Textures,
        IReadOnlyList<string> ValidKeywords,
        int ShaderFileId,
        long ShaderPathId,
        int CustomRenderQueue,
        bool EnableInstancingVariants,
        bool DoubleSidedGI,
        string ShaderName = "",
        ShaderPropertyMetadata? ShaderMetadata = null,
        ShaderCompositeClassification? CompositeClassification = null)
    {
        public static MaterialEditorSnapshot FromMaterial(Material material, string? displayNameOverride = null) =>
            MaterialEditorDomainService.Default.CreateSnapshot(material, displayNameOverride);
    }

    public sealed class MaterialColorRowViewModel : ViewModelBase
    {
        private readonly MaterialEditorDomainService _domainService;
        private readonly UnityColor _originalColor;
        private readonly Action _onChanged;

        private float _r;
        private float _g;
        private float _b;
        private float _a;
        private string _rText;
        private string _gText;
        private string _bText;
        private string _aText;
        private string _hexText;
        private PreviewRgbaColor _previewColor;
        private string _previewArgbHex;
        private bool _isRemoved;
        private string? _validationError;
        private bool _suppressSync;

        public MaterialColorRowViewModel(
            string propertyName,
            UnityColor initialColor,
            bool isAdded,
            Action onChanged,
            string? shaderDescription = null,
            bool isInternalShaderProperty = false,
            bool isStaleProperty = false)
            : this(
                propertyName,
                initialColor,
                isAdded,
                onChanged,
                shaderDescription,
                isInternalShaderProperty,
                isStaleProperty,
                domainService: null)
        {
        }

        internal MaterialColorRowViewModel(
            string propertyName,
            UnityColor initialColor,
            bool isAdded,
            Action onChanged,
            string? shaderDescription,
            bool isInternalShaderProperty,
            bool isStaleProperty,
            MaterialEditorDomainService? domainService)
        {
            _domainService = domainService ?? MaterialEditorDomainService.Default;
            PropertyName = propertyName ?? throw new ArgumentNullException(nameof(propertyName));
            ShaderDescription = (shaderDescription ?? string.Empty).Trim();
            IsInternalShaderProperty = isInternalShaderProperty;
            IsStaleProperty = isStaleProperty;
            _originalColor = _domainService.ClampColor(initialColor);
            IsAdded = isAdded;
            _onChanged = onChanged ?? throw new ArgumentNullException(nameof(onChanged));

            _r = _originalColor.R;
            _g = _originalColor.G;
            _b = _originalColor.B;
            _a = _originalColor.A;
            _rText = _domainService.FormatCompactFloat(_r);
            _gText = _domainService.FormatCompactFloat(_g);
            _bText = _domainService.FormatCompactFloat(_b);
            _aText = _domainService.FormatCompactFloat(_a);
            _hexText = _domainService.FormatColorHex(_r, _g, _b, _a);
            _previewColor = _domainService.ToPreviewColor(_r, _g, _b, _a);
            _previewArgbHex = _previewColor.ToArgbHex();

            ResetCommand = new RelayCommand(ResetToOriginal, () => IsModified || HasValidationError || IsRemoved);
            ToggleRemoveCommand = new RelayCommand(ToggleRemove);
        }

        public string PropertyName { get; }

        public string ShaderDescription { get; }

        public bool IsInternalShaderProperty { get; }

        public bool IsStaleProperty { get; }

        public string DisplayLabel => _domainService.FormatPropertyDisplayLabel(PropertyName, ShaderDescription);

        public bool IsAdded { get; }

        public bool IsRemoved
        {
            get => _isRemoved;
            set
            {
                if (SetProperty(ref _isRemoved, value))
                {
                    if (_isRemoved)
                    {
                        ValidationError = null;
                    }
                    else
                    {
                        RevalidateAllTextFields();
                    }

                    NotifyStateChanged();
                }
            }
        }

        public bool IsEditable => !_isRemoved;

        public string RemoveButtonText => _isRemoved ? "Undo" : "Remove";

        public float R
        {
            get => _r;
            set => UpdateChannel(ref _r, value, nameof(R), nameof(RSlider), nameof(RText), v => _rText = v);
        }

        public float G
        {
            get => _g;
            set => UpdateChannel(ref _g, value, nameof(G), nameof(GSlider), nameof(GText), v => _gText = v);
        }

        public float B
        {
            get => _b;
            set => UpdateChannel(ref _b, value, nameof(B), nameof(BSlider), nameof(BText), v => _bText = v);
        }

        public float A
        {
            get => _a;
            set => UpdateChannel(ref _a, value, nameof(A), nameof(ASlider), nameof(AText), v => _aText = v);
        }

        public double RSlider
        {
            get => Math.Clamp(_r, 0f, 1f);
            set => SetSliderChannel(value, _r, v => R = v);
        }

        public double GSlider
        {
            get => Math.Clamp(_g, 0f, 1f);
            set => SetSliderChannel(value, _g, v => G = v);
        }

        public double BSlider
        {
            get => Math.Clamp(_b, 0f, 1f);
            set => SetSliderChannel(value, _b, v => B = v);
        }

        public double ASlider
        {
            get => Math.Clamp(_a, 0f, 1f);
            set => SetSliderChannel(value, _a, v => A = v);
        }

        public string RText
        {
            get => _rText;
            set => UpdateChannelFromText(ref _rText, value, ref _r, nameof(RText), nameof(R), nameof(RSlider), "R");
        }

        public string GText
        {
            get => _gText;
            set => UpdateChannelFromText(ref _gText, value, ref _g, nameof(GText), nameof(G), nameof(GSlider), "G");
        }

        public string BText
        {
            get => _bText;
            set => UpdateChannelFromText(ref _bText, value, ref _b, nameof(BText), nameof(B), nameof(BSlider), "B");
        }

        public string AText
        {
            get => _aText;
            set => UpdateChannelFromText(ref _aText, value, ref _a, nameof(AText), nameof(A), nameof(ASlider), "A");
        }

        public string HexText
        {
            get => _hexText;
            set
            {
                string next = value ?? string.Empty;
                if (!SetProperty(ref _hexText, next) || _suppressSync)
                {
                    return;
                }

                if (_domainService.TryParseColorHex(next, out float r, out float g, out float b, out float a))
                {
                    _suppressSync = true;
                    try
                    {
                        _r = r;
                        _g = g;
                        _b = b;
                        _a = a;
                        _rText = _domainService.FormatCompactFloat(_r);
                        _gText = _domainService.FormatCompactFloat(_g);
                        _bText = _domainService.FormatCompactFloat(_b);
                        _aText = _domainService.FormatCompactFloat(_a);
                        ValidationError = null;
                        UpdatePreviewFromChannels();
                    }
                    finally
                    {
                        _suppressSync = false;
                    }

                    NotifyAllChannelProperties();
                    NotifyStateChanged();
                }
                else
                {
                    ValidationError = _domainService.FormatInvalidColorHexError(PropertyName, next);
                    NotifyStateChanged();
                }
            }
        }

        public PreviewRgbaColor PreviewColor
        {
            get => _previewColor;
            private set => SetProperty(ref _previewColor, value);
        }

        public string PreviewArgbHex
        {
            get => _previewArgbHex;
            private set => SetProperty(ref _previewArgbHex, value);
        }

        public string? ValidationError
        {
            get => _validationError;
            private set
            {
                if (SetProperty(ref _validationError, value))
                {
                    OnPropertyChanged(nameof(HasValidationError));
                }
            }
        }

        public bool HasValidationError => !string.IsNullOrEmpty(_validationError);

        public bool IsModified
        {
            get
            {
                if (IsAdded)
                {
                    return !_isRemoved;
                }

                if (_isRemoved)
                {
                    return true;
                }

                return !_domainService.FloatBitEqual(_r, _originalColor.R)
                    || !_domainService.FloatBitEqual(_g, _originalColor.G)
                    || !_domainService.FloatBitEqual(_b, _originalColor.B)
                    || !_domainService.FloatBitEqual(_a, _originalColor.A);
            }
        }

        public string StatusBadgeText => _domainService.FormatPropertyStatusBadge(
            _isRemoved,
            IsAdded,
            IsModified,
            IsInternalShaderProperty,
            IsStaleProperty);

        public bool HasStatusBadge => !string.IsNullOrEmpty(StatusBadgeText);

        public RelayCommand ResetCommand { get; }

        public RelayCommand ToggleRemoveCommand { get; }

        public UnityColor ToUnityColor() => new(_r, _g, _b, _a);

        public void SetColor(UnityColor color)
        {
            var clamped = _domainService.ClampColor(color);
            _suppressSync = true;
            try
            {
                _isRemoved = false;
                _r = clamped.R;
                _g = clamped.G;
                _b = clamped.B;
                _a = clamped.A;
                _rText = _domainService.FormatCompactFloat(_r);
                _gText = _domainService.FormatCompactFloat(_g);
                _bText = _domainService.FormatCompactFloat(_b);
                _aText = _domainService.FormatCompactFloat(_a);
                _hexText = _domainService.FormatColorHex(_r, _g, _b, _a);
                ValidationError = null;
                UpdatePreviewFromChannels();
            }
            finally
            {
                _suppressSync = false;
            }

            OnPropertyChanged(nameof(IsRemoved));
            OnPropertyChanged(nameof(IsEditable));
            OnPropertyChanged(nameof(RemoveButtonText));
            NotifyAllChannelProperties();
            OnPropertyChanged(nameof(HexText));
            NotifyStateChanged();
        }

        public void ResetToOriginal() => SetColor(_originalColor);

        private void ToggleRemove() => IsRemoved = !IsRemoved;

        private static void SetSliderChannel(double value, float current, Action<float> setChannel)
        {
            double clamped = Math.Clamp(value, 0.0, 1.0);
            if (Math.Abs(clamped - Math.Clamp(current, 0f, 1f)) > 1e-6)
            {
                setChannel((float)clamped);
            }
        }

        private void UpdateChannel(
            ref float backingField,
            float value,
            string propName,
            string sliderName,
            string textName,
            Action<string> setTextField)
        {
            float clamped = _domainService.ClampColorChannel(value);
            if (_domainService.FloatBitEqual(backingField, clamped) && !HasValidationError)
            {
                return;
            }

            backingField = clamped;
            _suppressSync = true;
            try
            {
                setTextField(_domainService.FormatCompactFloat(clamped));
                _hexText = _domainService.FormatColorHex(_r, _g, _b, _a);
                UpdatePreviewFromChannels();
                RevalidateAllTextFields();
            }
            finally
            {
                _suppressSync = false;
            }

            OnPropertyChanged(propName);
            OnPropertyChanged(sliderName);
            OnPropertyChanged(textName);
            OnPropertyChanged(nameof(HexText));
            NotifyStateChanged();
        }

        private void UpdateChannelFromText(
            ref string textField,
            string? value,
            ref float channelField,
            string textPropName,
            string channelPropName,
            string sliderPropName,
            string channelLabel)
        {
            string next = value ?? string.Empty;
            if (!SetProperty(ref textField, next, textPropName) || _suppressSync)
            {
                return;
            }

            if (_domainService.TryParseColorChannel(next, out float parsed))
            {
                channelField = parsed;
                _suppressSync = true;
                try
                {
                    _hexText = _domainService.FormatColorHex(_r, _g, _b, _a);
                    UpdatePreviewFromChannels();
                    RevalidateAllTextFields();
                }
                finally
                {
                    _suppressSync = false;
                }

                OnPropertyChanged(channelPropName);
                OnPropertyChanged(sliderPropName);
                OnPropertyChanged(nameof(HexText));
            }
            else
            {
                ValidationError = _domainService.FormatInvalidColorChannelError(PropertyName, channelLabel);
            }

            NotifyStateChanged();
        }

        private void RevalidateAllTextFields()
        {
            ValidationError = _isRemoved
                ? null
                : _domainService.ValidateColorTextFields(PropertyName, _rText, _gText, _bText, _aText, _hexText);
        }

        private void UpdatePreviewFromChannels()
        {
            var nextColor = _domainService.ToPreviewColor(_r, _g, _b, _a);
            PreviewColor = nextColor;
            PreviewArgbHex = nextColor.ToArgbHex();
        }

        private void NotifyAllChannelProperties()
        {
            OnPropertyChanged(nameof(R));
            OnPropertyChanged(nameof(G));
            OnPropertyChanged(nameof(B));
            OnPropertyChanged(nameof(A));
            OnPropertyChanged(nameof(RSlider));
            OnPropertyChanged(nameof(GSlider));
            OnPropertyChanged(nameof(BSlider));
            OnPropertyChanged(nameof(ASlider));
            OnPropertyChanged(nameof(RText));
            OnPropertyChanged(nameof(GText));
            OnPropertyChanged(nameof(BText));
            OnPropertyChanged(nameof(AText));
        }

        private void NotifyStateChanged()
        {
            OnPropertyChanged(nameof(IsEditable));
            OnPropertyChanged(nameof(RemoveButtonText));
            OnPropertyChanged(nameof(IsModified));
            OnPropertyChanged(nameof(StatusBadgeText));
            OnPropertyChanged(nameof(HasStatusBadge));
            ResetCommand.NotifyCanExecuteChanged();
            _onChanged();
        }
    }

    public sealed class MaterialScalarRowViewModel : ViewModelBase
    {
        private readonly MaterialEditorDomainService _domainService;
        private readonly float _originalFloat;
        private readonly int _originalInt;
        private readonly Action _onChanged;

        private float _currentFloat;
        private int _currentInt;
        private string _valueText;
        private bool _isRemoved;
        private string? _validationError;
        private bool _suppressSync;

        public MaterialScalarRowViewModel(
            string propertyName,
            float initialValue,
            bool isAdded,
            Action onChanged,
            string? shaderDescription = null,
            bool isInternalShaderProperty = false,
            bool isStaleProperty = false)
            : this(
                propertyName,
                initialValue,
                isAdded,
                onChanged,
                shaderDescription,
                isInternalShaderProperty,
                isStaleProperty,
                domainService: null)
        {
        }

        internal MaterialScalarRowViewModel(
            string propertyName,
            float initialValue,
            bool isAdded,
            Action onChanged,
            string? shaderDescription,
            bool isInternalShaderProperty,
            bool isStaleProperty,
            MaterialEditorDomainService? domainService)
        {
            _domainService = domainService ?? MaterialEditorDomainService.Default;
            PropertyName = propertyName ?? throw new ArgumentNullException(nameof(propertyName));
            ShaderDescription = (shaderDescription ?? string.Empty).Trim();
            IsInternalShaderProperty = isInternalShaderProperty;
            IsStaleProperty = isStaleProperty;
            IsInt = false;
            IsAdded = isAdded;
            _onChanged = onChanged ?? throw new ArgumentNullException(nameof(onChanged));

            _originalFloat = _domainService.SanitizeFiniteFloat(initialValue);
            _currentFloat = _originalFloat;
            _valueText = _currentFloat.ToString(CultureInfo.InvariantCulture);
            ShowSlider = _domainService.ShouldShowNormalizedSlider(propertyName, _originalFloat);

            ResetCommand = new RelayCommand(ResetToOriginal, () => IsModified || HasValidationError || IsRemoved);
            ToggleRemoveCommand = new RelayCommand(ToggleRemove);
        }

        public MaterialScalarRowViewModel(
            string propertyName,
            int initialValue,
            bool isAdded,
            Action onChanged,
            string? shaderDescription = null,
            bool isInternalShaderProperty = false,
            bool isStaleProperty = false)
            : this(
                propertyName,
                initialValue,
                isAdded,
                onChanged,
                shaderDescription,
                isInternalShaderProperty,
                isStaleProperty,
                domainService: null)
        {
        }

        internal MaterialScalarRowViewModel(
            string propertyName,
            int initialValue,
            bool isAdded,
            Action onChanged,
            string? shaderDescription,
            bool isInternalShaderProperty,
            bool isStaleProperty,
            MaterialEditorDomainService? domainService)
        {
            _domainService = domainService ?? MaterialEditorDomainService.Default;
            PropertyName = propertyName ?? throw new ArgumentNullException(nameof(propertyName));
            ShaderDescription = (shaderDescription ?? string.Empty).Trim();
            IsInternalShaderProperty = isInternalShaderProperty;
            IsStaleProperty = isStaleProperty;
            IsInt = true;
            IsAdded = isAdded;
            _onChanged = onChanged ?? throw new ArgumentNullException(nameof(onChanged));

            _originalInt = initialValue;
            _currentInt = initialValue;
            _valueText = initialValue.ToString(CultureInfo.InvariantCulture);
            ShowSlider = false;

            ResetCommand = new RelayCommand(ResetToOriginal, () => IsModified || HasValidationError || IsRemoved);
            ToggleRemoveCommand = new RelayCommand(ToggleRemove);
        }

        public string PropertyName { get; }

        public string ShaderDescription { get; }

        public bool IsInternalShaderProperty { get; }

        public bool IsStaleProperty { get; }

        public string DisplayLabel => _domainService.FormatPropertyDisplayLabel(PropertyName, ShaderDescription);

        public bool IsInt { get; }

        public string TypeLabel => IsInt ? "Int" : "Float";

        public bool IsAdded { get; }

        public bool ShowSlider { get; }

        public bool IsRemoved
        {
            get => _isRemoved;
            set
            {
                if (SetProperty(ref _isRemoved, value))
                {
                    if (_isRemoved)
                    {
                        ValidationError = null;
                    }
                    else
                    {
                        ValidateCurrentText();
                    }

                    NotifyStateChanged();
                }
            }
        }

        public bool IsEditable => !_isRemoved;

        public string RemoveButtonText => _isRemoved ? "Undo" : "Remove";

        public float CurrentFloatValue => _currentFloat;

        public int CurrentIntValue => _currentInt;

        public double NumericValue
        {
            get => IsInt ? _currentInt : _currentFloat;
            set
            {
                if (IsInt)
                {
                    int next = (int)Math.Round(value, MidpointRounding.AwayFromZero);
                    if (next == _currentInt && !HasValidationError)
                    {
                        return;
                    }

                    _currentInt = next;
                    _suppressSync = true;
                    try
                    {
                        _valueText = next.ToString(CultureInfo.InvariantCulture);
                        ValidationError = null;
                    }
                    finally
                    {
                        _suppressSync = false;
                    }
                }
                else
                {
                    float next = _domainService.SanitizeFiniteFloat((float)value);
                    if (_domainService.FloatBitEqual(next, _currentFloat) && !HasValidationError)
                    {
                        return;
                    }

                    _currentFloat = next;
                    _suppressSync = true;
                    try
                    {
                        _valueText = _domainService.FormatCompactFloat(next);
                        ValidationError = null;
                    }
                    finally
                    {
                        _suppressSync = false;
                    }
                }

                OnPropertyChanged(nameof(NumericValue));
                OnPropertyChanged(nameof(SliderValue));
                OnPropertyChanged(nameof(ValueText));
                NotifyStateChanged();
            }
        }

        public double SliderValue
        {
            get => Math.Clamp(_currentFloat, 0f, 1f);
            set
            {
                if (IsInt)
                {
                    return;
                }

                double clamped = Math.Clamp(value, 0.0, 1.0);
                if (Math.Abs(clamped - Math.Clamp(_currentFloat, 0f, 1f)) > 1e-6)
                {
                    NumericValue = clamped;
                }
            }
        }

        public string ValueText
        {
            get => _valueText;
            set
            {
                string next = value ?? string.Empty;
                if (!SetProperty(ref _valueText, next) || _suppressSync)
                {
                    return;
                }

                ValidateCurrentText();
                OnPropertyChanged(nameof(NumericValue));
                OnPropertyChanged(nameof(SliderValue));
                NotifyStateChanged();
            }
        }

        public string? ValidationError
        {
            get => _validationError;
            private set
            {
                if (SetProperty(ref _validationError, value))
                {
                    OnPropertyChanged(nameof(HasValidationError));
                }
            }
        }

        public bool HasValidationError => !string.IsNullOrEmpty(_validationError);

        public bool IsModified
        {
            get
            {
                if (IsAdded)
                {
                    return !_isRemoved;
                }

                if (_isRemoved)
                {
                    return true;
                }

                return IsInt
                    ? _currentInt != _originalInt
                    : !_domainService.FloatBitEqual(_currentFloat, _originalFloat);
            }
        }

        public string StatusBadgeText => _domainService.FormatPropertyStatusBadge(
            _isRemoved,
            IsAdded,
            IsModified,
            IsInternalShaderProperty,
            IsStaleProperty);

        public bool HasStatusBadge => !string.IsNullOrEmpty(StatusBadgeText);

        public RelayCommand ResetCommand { get; }

        public RelayCommand ToggleRemoveCommand { get; }

        public void SetFloatValue(float value)
        {
            _isRemoved = false;
            _currentFloat = _domainService.SanitizeFiniteFloat(value);
            _suppressSync = true;
            try
            {
                _valueText = _currentFloat.ToString(CultureInfo.InvariantCulture);
                ValidationError = null;
            }
            finally
            {
                _suppressSync = false;
            }

            OnPropertyChanged(nameof(IsRemoved));
            OnPropertyChanged(nameof(ValueText));
            OnPropertyChanged(nameof(NumericValue));
            OnPropertyChanged(nameof(SliderValue));
            NotifyStateChanged();
        }

        public void SetIntValue(int value)
        {
            _isRemoved = false;
            _currentInt = value;
            _suppressSync = true;
            try
            {
                _valueText = _currentInt.ToString(CultureInfo.InvariantCulture);
                ValidationError = null;
            }
            finally
            {
                _suppressSync = false;
            }

            OnPropertyChanged(nameof(IsRemoved));
            OnPropertyChanged(nameof(ValueText));
            OnPropertyChanged(nameof(NumericValue));
            NotifyStateChanged();
        }

        public void ResetToOriginal()
        {
            if (IsInt)
            {
                SetIntValue(_originalInt);
            }
            else
            {
                SetFloatValue(_originalFloat);
            }
        }

        private void ToggleRemove() => IsRemoved = !IsRemoved;

        private void ValidateCurrentText()
        {
            if (_isRemoved)
            {
                ValidationError = null;
                return;
            }

            if (_domainService.TryValidateScalarText(
                PropertyName,
                IsInt,
                _valueText,
                out int parsedInt,
                out float parsedFloat,
                out string? error))
            {
                if (IsInt)
                {
                    _currentInt = parsedInt;
                }
                else
                {
                    _currentFloat = parsedFloat;
                }
                ValidationError = null;
            }
            else
            {
                ValidationError = error;
            }
        }

        private void NotifyStateChanged()
        {
            OnPropertyChanged(nameof(IsEditable));
            OnPropertyChanged(nameof(RemoveButtonText));
            OnPropertyChanged(nameof(IsModified));
            OnPropertyChanged(nameof(StatusBadgeText));
            OnPropertyChanged(nameof(HasStatusBadge));
            ResetCommand.NotifyCanExecuteChanged();
            _onChanged();
        }
    }

    public sealed class MaterialTextureRowViewModel : ViewModelBase, IDisposable
    {
        private const int PickerDebounceMilliseconds = 120;
        private const int OffUiPickerFilterThreshold = 256;

        private readonly MaterialEditorDomainService _domainService;
        private readonly SynchronizationContext? _uiContext;
        private CancellationTokenSource? _pickerFilterCts;
        private long _pickerFilterGeneration;
        private bool _disposed;
        private readonly int _originalFileId;
        private readonly long _originalPathId;
        private readonly Vector2 _originalScale;
        private readonly Vector2 _originalOffset;
        private readonly Action _onChanged;

        private int _currentFileId;
        private long _currentPathId;
        private float _currentScaleX;
        private float _currentScaleY;
        private float _currentOffsetX;
        private float _currentOffsetY;

        private string _fileIdText;
        private string _pathIdText;
        private string _scaleXText;
        private string _scaleYText;
        private string _offsetXText;
        private string _offsetYText;
        private MaterialTextureChoice? _selectedTextureChoice;
        private string _resolvedTextureName;
        private byte[]? _hydratedThumbnailPng;
        private string? _hydratedDimensionsText;
        private string? _hydratedSourceFileLabel;

        private string? _pendingLocalImagePath;
        private byte[]? _localReplacementThumbnailPng;
        private int _localReplacementWidth;
        private int _localReplacementHeight;

        private bool _isTexturePickerOpen;
        private string _pickerSearchText = string.Empty;
        private string _pickerSearchInput = string.Empty;
        private bool _isAdvancedPPtrExpanded;
        private bool _filteredPickerDirty = true;
        private readonly BulkObservableCollection<MaterialTextureChoice> _filteredPickerTextures = new();
        private readonly BulkObservableCollection<MaterialTextureChoice> _activePickerTextures = new();

        private bool _isRemoved;
        private string? _validationError;
        private bool _suppressSync;

        private IReadOnlyList<MaterialTextureChoice> _availableTextures;

        public MaterialTextureRowViewModel(
            string propertyName,
            int fileId,
            long pathId,
            Vector2 scale,
            Vector2 offset,
            IReadOnlyList<MaterialTextureChoice> availableTextures,
            bool isAdded,
            Action onChanged,
            string? shaderDescription = null,
            bool isInternalShaderSlot = false,
            bool isStaleProperty = false)
            : this(
                propertyName,
                fileId,
                pathId,
                scale,
                offset,
                availableTextures,
                isAdded,
                onChanged,
                shaderDescription,
                isInternalShaderSlot,
                isStaleProperty,
                domainService: null)
        {
        }

        internal MaterialTextureRowViewModel(
            string propertyName,
            int fileId,
            long pathId,
            Vector2 scale,
            Vector2 offset,
            IReadOnlyList<MaterialTextureChoice> availableTextures,
            bool isAdded,
            Action onChanged,
            string? shaderDescription,
            bool isInternalShaderSlot,
            bool isStaleProperty,
            MaterialEditorDomainService? domainService)
        {
            _domainService = domainService ?? MaterialEditorDomainService.Default;
            _uiContext = SynchronizationContext.Current;
            PropertyName = propertyName ?? throw new ArgumentNullException(nameof(propertyName));
            ShaderDescription = (shaderDescription ?? string.Empty).Trim();
            IsInternalShaderSlot = isInternalShaderSlot;
            IsStaleProperty = isStaleProperty;
            _availableTextures = availableTextures ?? Array.Empty<MaterialTextureChoice>();
            IsAdded = isAdded;
            _onChanged = onChanged ?? throw new ArgumentNullException(nameof(onChanged));

            _originalFileId = fileId;
            _originalPathId = pathId;
            _originalScale = scale;
            _originalOffset = offset;

            _currentFileId = fileId;
            _currentPathId = pathId;
            _currentScaleX = scale.X;
            _currentScaleY = scale.Y;
            _currentOffsetX = offset.X;
            _currentOffsetY = offset.Y;

            _fileIdText = fileId.ToString(CultureInfo.InvariantCulture);
            _pathIdText = pathId.ToString(CultureInfo.InvariantCulture);
            _scaleXText = scale.X.ToString(CultureInfo.InvariantCulture);
            _scaleYText = scale.Y.ToString(CultureInfo.InvariantCulture);
            _offsetXText = offset.X.ToString(CultureInfo.InvariantCulture);
            _offsetYText = offset.Y.ToString(CultureInfo.InvariantCulture);

            _selectedTextureChoice = _domainService.FindMatchingTextureChoice(_availableTextures, fileId, pathId);
            _resolvedTextureName = _domainService.ComputeResolvedTextureName(fileId, pathId, _selectedTextureChoice);
            _hydratedThumbnailPng = _selectedTextureChoice?.ThumbnailPngBytes;
            _hydratedDimensionsText = _selectedTextureChoice?.DimensionsText;
            _hydratedSourceFileLabel = _selectedTextureChoice?.SourceFileLabel;

            _filteredPickerDirty = true;

            ClearTextureCommand = new RelayCommand(ClearTexture, () => !_isRemoved && (_currentFileId != 0 || _currentPathId != 0 || HasLocalReplacementImage));
            ClearLocalReplacementImageCommand = new RelayCommand(ClearLocalReplacementImage, () => !_isRemoved && HasLocalReplacementImage);
            ToggleTexturePickerCommand = new RelayCommand(ToggleTexturePicker, () => !_isRemoved && HasAvailableTextures);
            SelectTextureChoiceCommand = new RelayCommand<MaterialTextureChoice>(SelectTextureChoice, c => !_isRemoved && c != null);
            ToggleAdvancedPPtrCommand = new RelayCommand(() => IsAdvancedPPtrExpanded = !IsAdvancedPPtrExpanded);
            ResetCommand = new RelayCommand(ResetToOriginal, () => IsModified || HasValidationError || IsRemoved);
            ToggleRemoveCommand = new RelayCommand(ToggleRemove);
        }

        public string PropertyName { get; }

        public string ShaderDescription { get; }

        public bool IsInternalShaderSlot { get; }

        public bool IsStaleProperty { get; }

        public string DisplayLabel => _domainService.FormatPropertyDisplayLabel(PropertyName, ShaderDescription);

        public bool IsAdded { get; }

        public IReadOnlyList<MaterialTextureChoice> AvailableTextures => _availableTextures;

        public bool HasAvailableTextures => _availableTextures.Count > 0;

        public void SetAvailableTextures(IReadOnlyList<MaterialTextureChoice> choices)
        {
            _availableTextures = choices ?? Array.Empty<MaterialTextureChoice>();
            OnPropertyChanged(nameof(AvailableTextures));
            OnPropertyChanged(nameof(HasAvailableTextures));
            ToggleTexturePickerCommand.NotifyCanExecuteChanged();

            var matched = _domainService.FindMatchingTextureChoice(_availableTextures, _currentFileId, _currentPathId);
            if (matched != null)
            {
                _suppressSync = true;
                try
                {
                    _selectedTextureChoice = matched;
                    _resolvedTextureName = _domainService.ComputeResolvedTextureName(_currentFileId, _currentPathId, matched);
                    _domainService.CoalesceHydratedMetadata(
                        ref _hydratedThumbnailPng,
                        ref _hydratedDimensionsText,
                        ref _hydratedSourceFileLabel,
                        incomingThumbnailPng: null,
                        incomingDimensionsText: null,
                        incomingSourceFileLabel: null,
                        fallbackChoice: matched);
                }
                finally
                {
                    _suppressSync = false;
                }

                OnPropertyChanged(nameof(SelectedTextureChoice));
                OnPropertyChanged(nameof(ResolvedTextureName));
                NotifyMetadataAndAssignmentChanged();
            }

            if (_isTexturePickerOpen)
            {
                RebuildFilteredPickerTextures();
            }
            else
            {
                _filteredPickerDirty = true;
            }
        }

        public ObservableCollection<MaterialTextureChoice> FilteredPickerTextures
        {
            get
            {
                if (_filteredPickerDirty)
                {
                    RebuildFilteredPickerTextures();
                }
                return _filteredPickerTextures;
            }
        }

        /// <summary>
        /// UI-bound picker items populated strictly while <see cref="IsTexturePickerOpen"/> is true
        /// so collapsed pickers materialize zero UI containers.
        /// </summary>
        public ObservableCollection<MaterialTextureChoice> ActivePickerTextures => _activePickerTextures;

        public bool HasNoFilteredPickerTextures => _isTexturePickerOpen
            ? _activePickerTextures.Count == 0
            : FilteredPickerTextures.Count == 0;

        public int CurrentFileId => _currentFileId;

        public long CurrentPathId => _currentPathId;

        public Vector2 CurrentScale => new(_currentScaleX, _currentScaleY);

        public Vector2 CurrentOffset => new(_currentOffsetX, _currentOffsetY);

        public bool IsAssigned => !_isRemoved && (_currentFileId != 0 || _currentPathId != 0 || HasLocalReplacementImage);

        public byte[]? ThumbnailPngBytes => _localReplacementThumbnailPng ?? _hydratedThumbnailPng ?? _selectedTextureChoice?.ThumbnailPngBytes;

        public bool HasThumbnail => ThumbnailPngBytes is { Length: > 0 };

        public string SourceFileDisplay => !string.IsNullOrWhiteSpace(_hydratedSourceFileLabel)
            ? _hydratedSourceFileLabel
            : (_selectedTextureChoice?.SourceFileLabel ?? string.Empty);

        public bool HasSourceFileDisplay => !string.IsNullOrWhiteSpace(SourceFileDisplay);

        public string DimensionsDisplay
        {
            get
            {
                if (HasLocalReplacementImage && _localReplacementWidth > 0 && _localReplacementHeight > 0)
                {
                    return _domainService.FormatTextureDimensions(_localReplacementWidth, _localReplacementHeight);
                }

                if (!string.IsNullOrWhiteSpace(_hydratedDimensionsText))
                {
                    return _hydratedDimensionsText;
                }

                return _selectedTextureChoice?.DimensionsText ?? string.Empty;
            }
        }

        public bool HasDimensionsDisplay => !string.IsNullOrWhiteSpace(DimensionsDisplay);

        public string MetadataSummary => _domainService.FormatTextureMetadataSummary(
            IsAssigned,
            SourceFileDisplay,
            DimensionsDisplay,
            _currentFileId,
            _currentPathId);

        public string? TargetSerializedFileName => _selectedTextureChoice?.SerializedFileName;

        public string? TargetSourceDiskPath => _selectedTextureChoice?.SourceDiskPath;

        public string? PendingLocalImagePath => _pendingLocalImagePath;

        public bool HasLocalReplacementImage => !string.IsNullOrWhiteSpace(_pendingLocalImagePath);

        public int LocalReplacementWidth => _localReplacementWidth;

        public int LocalReplacementHeight => _localReplacementHeight;

        public string LocalReplacementSummary =>
            _domainService.FormatLocalReplacementSummary(_pendingLocalImagePath, _localReplacementWidth, _localReplacementHeight);

        public bool CanReplaceLocalImage => !_isRemoved && _currentPathId != 0;

        public bool IsTexturePickerOpen
        {
            get => _isTexturePickerOpen;
            set
            {
                if (SetProperty(ref _isTexturePickerOpen, value))
                {
                    if (value)
                    {
                        RebuildFilteredPickerTextures();
                    }
                    else if (_activePickerTextures.Count > 0)
                    {
                        CancelPendingPickerFilter();
                        _activePickerTextures.ReplaceAll(Array.Empty<MaterialTextureChoice>());
                        OnPropertyChanged(nameof(HasNoFilteredPickerTextures));
                    }
                }
            }
        }

        public string PickerSearchText
        {
            get => _pickerSearchText;
            set
            {
                string next = value ?? string.Empty;
                CancelPendingPickerFilter();
                bool inputChanged = SetProperty(ref _pickerSearchInput, next, nameof(PickerSearchInput));
                if (SetProperty(ref _pickerSearchText, next) || inputChanged)
                {
                    if (_isTexturePickerOpen || !_filteredPickerDirty)
                    {
                        RebuildFilteredPickerTextures();
                    }
                }
            }
        }

        public string PickerSearchInput
        {
            get => _pickerSearchInput;
            set
            {
                string next = value ?? string.Empty;
                if (!SetProperty(ref _pickerSearchInput, next))
                {
                    return;
                }

                ScheduleDebouncedPickerFilter(next);
            }
        }

        public void FlushPendingPickerFilter()
        {
            CancelPendingPickerFilter();
            if (!string.Equals(_pickerSearchText, _pickerSearchInput, StringComparison.Ordinal))
            {
                _pickerSearchText = _pickerSearchInput;
                OnPropertyChanged(nameof(PickerSearchText));
            }

            if (_isTexturePickerOpen || !_filteredPickerDirty)
            {
                RebuildFilteredPickerTextures();
            }
        }

        public bool IsAdvancedPPtrExpanded
        {
            get => _isAdvancedPPtrExpanded;
            set => SetProperty(ref _isAdvancedPPtrExpanded, value);
        }

        public bool IsRemoved
        {
            get => _isRemoved;
            set
            {
                if (SetProperty(ref _isRemoved, value))
                {
                    if (_isRemoved)
                    {
                        ValidationError = null;
                        IsTexturePickerOpen = false;
                    }
                    else
                    {
                        RevalidateAll();
                    }

                    NotifyMetadataAndAssignmentChanged();
                    NotifyStateChanged();
                }
            }
        }

        public bool IsEditable => !_isRemoved;

        public string RemoveButtonText => _isRemoved ? "Undo" : "Remove";

        public MaterialTextureChoice? SelectedTextureChoice
        {
            get => _selectedTextureChoice;
            set
            {
                if (!SetProperty(ref _selectedTextureChoice, value) || _suppressSync)
                {
                    return;
                }

                if (value != null)
                {
                    _suppressSync = true;
                    try
                    {
                        ClearLocalReplacementFieldsSilent();
                        _currentFileId = value.FileId;
                        _currentPathId = value.PathId;
                        _fileIdText = value.FileId.ToString(CultureInfo.InvariantCulture);
                        _pathIdText = value.PathId.ToString(CultureInfo.InvariantCulture);
                        _resolvedTextureName = _domainService.ComputeResolvedTextureName(_currentFileId, _currentPathId, value);
                        _hydratedThumbnailPng = value.ThumbnailPngBytes;
                        _hydratedDimensionsText = value.DimensionsText;
                        _hydratedSourceFileLabel = value.SourceFileLabel;
                        RevalidateAll();
                    }
                    finally
                    {
                        _suppressSync = false;
                    }

                    OnPropertyChanged(nameof(FileIdText));
                    OnPropertyChanged(nameof(PathIdText));
                    OnPropertyChanged(nameof(ResolvedTextureName));
                    NotifyLocalReplacementChanged();
                    NotifyMetadataAndAssignmentChanged();
                    NotifyStateChanged();
                }
            }
        }

        public string ResolvedTextureName
        {
            get => _resolvedTextureName;
            private set => SetProperty(ref _resolvedTextureName, value);
        }

        public string FileIdText
        {
            get => _fileIdText;
            set
            {
                string next = value ?? string.Empty;
                if (!SetProperty(ref _fileIdText, next) || _suppressSync)
                {
                    return;
                }

                int prevFileId = _currentFileId;
                RevalidateAll();
                if (_currentFileId != prevFileId)
                {
                    ClearLocalReplacementFieldsSilent();
                }
                SyncSelectionFromIds();
                NotifyLocalReplacementChanged();
                NotifyMetadataAndAssignmentChanged();
                NotifyStateChanged();
            }
        }

        public string PathIdText
        {
            get => _pathIdText;
            set
            {
                string next = value ?? string.Empty;
                if (!SetProperty(ref _pathIdText, next) || _suppressSync)
                {
                    return;
                }

                long prevPathId = _currentPathId;
                RevalidateAll();
                if (_currentPathId != prevPathId)
                {
                    ClearLocalReplacementFieldsSilent();
                }
                SyncSelectionFromIds();
                NotifyLocalReplacementChanged();
                NotifyMetadataAndAssignmentChanged();
                NotifyStateChanged();
            }
        }

        public string ScaleXText
        {
            get => _scaleXText;
            set => UpdateUvText(ref _scaleXText, value, nameof(ScaleXText), nameof(CurrentScale));
        }

        public string ScaleYText
        {
            get => _scaleYText;
            set => UpdateUvText(ref _scaleYText, value, nameof(ScaleYText), nameof(CurrentScale));
        }

        public string OffsetXText
        {
            get => _offsetXText;
            set => UpdateUvText(ref _offsetXText, value, nameof(OffsetXText), nameof(CurrentOffset));
        }

        public string OffsetYText
        {
            get => _offsetYText;
            set => UpdateUvText(ref _offsetYText, value, nameof(OffsetYText), nameof(CurrentOffset));
        }

        public string? ValidationError
        {
            get => _validationError;
            private set
            {
                if (SetProperty(ref _validationError, value))
                {
                    OnPropertyChanged(nameof(HasValidationError));
                }
            }
        }

        public bool HasValidationError => !string.IsNullOrEmpty(_validationError);

        public bool IsModified
        {
            get
            {
                if (IsAdded)
                {
                    return !_isRemoved;
                }

                if (_isRemoved)
                {
                    return true;
                }

                return HasLocalReplacementImage
                    || _currentFileId != _originalFileId
                    || _currentPathId != _originalPathId
                    || !_domainService.FloatBitEqual(_currentScaleX, _originalScale.X)
                    || !_domainService.FloatBitEqual(_currentScaleY, _originalScale.Y)
                    || !_domainService.FloatBitEqual(_currentOffsetX, _originalOffset.X)
                    || !_domainService.FloatBitEqual(_currentOffsetY, _originalOffset.Y);
            }
        }

        public string StatusBadgeText => _domainService.FormatPropertyStatusBadge(
            _isRemoved,
            IsAdded,
            IsModified,
            IsInternalShaderSlot,
            IsStaleProperty,
            HasLocalReplacementImage);

        public bool HasStatusBadge => !string.IsNullOrEmpty(StatusBadgeText);

        public RelayCommand ClearTextureCommand { get; }

        public RelayCommand ClearLocalReplacementImageCommand { get; }

        public RelayCommand ToggleTexturePickerCommand { get; }

        public RelayCommand<MaterialTextureChoice> SelectTextureChoiceCommand { get; }

        public RelayCommand ToggleAdvancedPPtrCommand { get; }

        public RelayCommand ResetCommand { get; }

        public RelayCommand ToggleRemoveCommand { get; }

        public void SelectTextureChoice(MaterialTextureChoice? choice)
        {
            if (choice == null || _isRemoved)
            {
                return;
            }

            SelectedTextureChoice = choice;
            IsTexturePickerOpen = false;
        }

        public void SetLocalReplacementImage(string filePath, byte[]? thumbnailPngBytes, int width, int height)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("Local image file path is required.", nameof(filePath));
            }

            _pendingLocalImagePath = filePath.Trim();
            _localReplacementThumbnailPng = thumbnailPngBytes;
            _localReplacementWidth = Math.Max(0, width);
            _localReplacementHeight = Math.Max(0, height);

            NotifyLocalReplacementChanged();
            NotifyMetadataAndAssignmentChanged();
            NotifyStateChanged();
        }

        public void ClearLocalReplacementImage()
        {
            if (!HasLocalReplacementImage)
            {
                return;
            }

            ClearLocalReplacementFieldsSilent();
            NotifyLocalReplacementChanged();
            NotifyMetadataAndAssignmentChanged();
            NotifyStateChanged();
        }

        public void UpdateChoiceMetadata(
            int fileId,
            long pathId,
            byte[]? thumbnailPngBytes,
            string? dimensionsText,
            string? sourceFileLabel)
        {
            var matchedInList = _domainService.FindMatchingTextureChoice(_availableTextures, fileId, pathId);

            if (_currentFileId == fileId && _currentPathId == pathId)
            {
                _suppressSync = true;
                try
                {
                    if (matchedInList != null)
                    {
                        _selectedTextureChoice = matchedInList;
                        _resolvedTextureName = _domainService.ComputeResolvedTextureName(fileId, pathId, matchedInList);
                    }

                    _domainService.CoalesceHydratedMetadata(
                        ref _hydratedThumbnailPng,
                        ref _hydratedDimensionsText,
                        ref _hydratedSourceFileLabel,
                        incomingThumbnailPng: thumbnailPngBytes,
                        incomingDimensionsText: dimensionsText,
                        incomingSourceFileLabel: sourceFileLabel,
                        fallbackChoice: matchedInList);
                }
                finally
                {
                    _suppressSync = false;
                }

                OnPropertyChanged(nameof(SelectedTextureChoice));
                OnPropertyChanged(nameof(ResolvedTextureName));
                NotifyMetadataAndAssignmentChanged();
            }

            if (matchedInList != null && !_filteredPickerDirty)
            {
                ReplacePickerEntry(_filteredPickerTextures, fileId, pathId, matchedInList);
                ReplacePickerEntry(_activePickerTextures, fileId, pathId, matchedInList);
            }
        }

        public MaterialTexturePatch? BuildPatchIfChanged() => _domainService.BuildTexturePatchIfChanged(
            PropertyName,
            _isRemoved,
            HasValidationError,
            IsAdded,
            _originalFileId,
            _originalPathId,
            _originalScale,
            _originalOffset,
            _currentFileId,
            _currentPathId,
            CurrentScale,
            CurrentOffset);

        public void ApplyPatch(MaterialTexturePatch patch)
        {
            ArgumentNullException.ThrowIfNull(patch);

            _suppressSync = true;
            try
            {
                _isRemoved = false;
                ClearLocalReplacementFieldsSilent();
                if (patch.FileId.HasValue)
                {
                    _currentFileId = patch.FileId.Value;
                    _fileIdText = _currentFileId.ToString(CultureInfo.InvariantCulture);
                }
                if (patch.PathId.HasValue)
                {
                    _currentPathId = patch.PathId.Value;
                    _pathIdText = _currentPathId.ToString(CultureInfo.InvariantCulture);
                }
                if (patch.Scale.HasValue)
                {
                    _currentScaleX = patch.Scale.Value.X;
                    _currentScaleY = patch.Scale.Value.Y;
                    _scaleXText = _currentScaleX.ToString(CultureInfo.InvariantCulture);
                    _scaleYText = _currentScaleY.ToString(CultureInfo.InvariantCulture);
                }
                if (patch.Offset.HasValue)
                {
                    _currentOffsetX = patch.Offset.Value.X;
                    _currentOffsetY = patch.Offset.Value.Y;
                    _offsetXText = _currentOffsetX.ToString(CultureInfo.InvariantCulture);
                    _offsetYText = _currentOffsetY.ToString(CultureInfo.InvariantCulture);
                }

                _selectedTextureChoice = _domainService.FindMatchingTextureChoice(_availableTextures, _currentFileId, _currentPathId);
                _resolvedTextureName = _domainService.ComputeResolvedTextureName(_currentFileId, _currentPathId, _selectedTextureChoice);
                _hydratedThumbnailPng = _selectedTextureChoice?.ThumbnailPngBytes;
                _hydratedDimensionsText = _selectedTextureChoice?.DimensionsText;
                _hydratedSourceFileLabel = _selectedTextureChoice?.SourceFileLabel;
                ValidationError = null;
            }
            finally
            {
                _suppressSync = false;
            }

            OnPropertyChanged(nameof(IsRemoved));
            OnPropertyChanged(nameof(FileIdText));
            OnPropertyChanged(nameof(PathIdText));
            OnPropertyChanged(nameof(ScaleXText));
            OnPropertyChanged(nameof(ScaleYText));
            OnPropertyChanged(nameof(OffsetXText));
            OnPropertyChanged(nameof(OffsetYText));
            OnPropertyChanged(nameof(CurrentScale));
            OnPropertyChanged(nameof(CurrentOffset));
            OnPropertyChanged(nameof(SelectedTextureChoice));
            OnPropertyChanged(nameof(ResolvedTextureName));
            NotifyLocalReplacementChanged();
            NotifyMetadataAndAssignmentChanged();
            NotifyStateChanged();
        }

        public void ClearTexture()
        {
            _suppressSync = true;
            try
            {
                ClearLocalReplacementFieldsSilent();
                _currentFileId = 0;
                _currentPathId = 0;
                _fileIdText = "0";
                _pathIdText = "0";
                _selectedTextureChoice = _domainService.FindMatchingTextureChoice(_availableTextures, 0, 0);
                _resolvedTextureName = _domainService.ComputeResolvedTextureName(0, 0, _selectedTextureChoice);
                _hydratedThumbnailPng = null;
                _hydratedDimensionsText = null;
                _hydratedSourceFileLabel = null;
                RevalidateAll();
            }
            finally
            {
                _suppressSync = false;
            }

            OnPropertyChanged(nameof(FileIdText));
            OnPropertyChanged(nameof(PathIdText));
            OnPropertyChanged(nameof(SelectedTextureChoice));
            OnPropertyChanged(nameof(ResolvedTextureName));
            NotifyLocalReplacementChanged();
            NotifyMetadataAndAssignmentChanged();
            NotifyStateChanged();
        }

        public void ResetToOriginal()
        {
            ApplyPatch(new MaterialTexturePatch(
                PropertyName,
                FileId: _originalFileId,
                PathId: _originalPathId,
                Scale: _originalScale,
                Offset: _originalOffset));
        }

        private void ToggleTexturePicker() => IsTexturePickerOpen = !IsTexturePickerOpen;

        private void ToggleRemove() => IsRemoved = !IsRemoved;

        private void UpdateUvText(ref string field, string? value, string textPropertyName, string vectorPropertyName)
        {
            string next = value ?? string.Empty;
            if (!SetProperty(ref field, next, textPropertyName) || _suppressSync)
            {
                return;
            }

            RevalidateAll();
            OnPropertyChanged(vectorPropertyName);
            NotifyStateChanged();
        }

        private void ClearLocalReplacementFieldsSilent()
        {
            _pendingLocalImagePath = null;
            _localReplacementThumbnailPng = null;
            _localReplacementWidth = 0;
            _localReplacementHeight = 0;
        }

        private void RebuildFilteredPickerTextures()
        {
            _filteredPickerDirty = false;
            var filtered = _domainService.FilterTexturePickerChoices(_availableTextures, _pickerSearchText);
            _filteredPickerTextures.ReplaceAll(filtered);
            _activePickerTextures.ReplaceAll(_isTexturePickerOpen ? filtered : Array.Empty<MaterialTextureChoice>());
            OnPropertyChanged(nameof(HasNoFilteredPickerTextures));
        }

        private void ScheduleDebouncedPickerFilter(string query)
        {
            CancelPendingPickerFilter();
            if (_disposed)
            {
                return;
            }

            long generation = Interlocked.Increment(ref _pickerFilterGeneration);
            var cts = new CancellationTokenSource();
            _pickerFilterCts = cts;
            var snapshot = _availableTextures;
            bool isOpen = _isTexturePickerOpen;
            _ = RunDebouncedPickerFilterAsync(snapshot, query, isOpen, generation, cts);
        }

        private async Task RunDebouncedPickerFilterAsync(
            IReadOnlyList<MaterialTextureChoice> snapshot,
            string query,
            bool isOpen,
            long generation,
            CancellationTokenSource cts)
        {
            var ct = cts.Token;
            try
            {
                await Task.Delay(PickerDebounceMilliseconds, ct).ConfigureAwait(false);
                IReadOnlyList<MaterialTextureChoice> filtered = snapshot.Count >= OffUiPickerFilterThreshold
                    ? await Task.Run(() => _domainService.FilterTexturePickerChoices(snapshot, query), ct).ConfigureAwait(false)
                    : _domainService.FilterTexturePickerChoices(snapshot, query);

                if (_disposed || generation != Volatile.Read(ref _pickerFilterGeneration))
                {
                    return;
                }

                await RunOnUiAsync(() =>
                {
                    if (_disposed || generation != Volatile.Read(ref _pickerFilterGeneration))
                    {
                        return;
                    }

                    _pickerSearchText = query;
                    OnPropertyChanged(nameof(PickerSearchText));
                    if (_isTexturePickerOpen || isOpen || !_filteredPickerDirty)
                    {
                        _filteredPickerDirty = false;
                        _filteredPickerTextures.ReplaceAll(filtered);
                        _activePickerTextures.ReplaceAll(_isTexturePickerOpen ? filtered : Array.Empty<MaterialTextureChoice>());
                        OnPropertyChanged(nameof(HasNoFilteredPickerTextures));
                    }
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref _pickerFilterCts, null, cts), cts))
                {
                    cts.Dispose();
                }
            }
        }

        private void CancelPendingPickerFilter()
        {
            Interlocked.Increment(ref _pickerFilterGeneration);
            var prev = Interlocked.Exchange(ref _pickerFilterCts, null);
            if (prev != null)
            {
                try
                {
                    prev.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
                finally
                {
                    prev.Dispose();
                }
            }
        }

        private Task RunOnUiAsync(Action action)
        {
            if (_uiContext == null || SynchronizationContext.Current == _uiContext)
            {
                action();
                return Task.CompletedTask;
            }

            var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _uiContext.Post(_ =>
            {
                try
                {
                    action();
                    tcs.TrySetResult(null);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }, null);
            return tcs.Task;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CancelPendingPickerFilter();
        }

        private static void ReplacePickerEntry(
            ObservableCollection<MaterialTextureChoice> collection,
            int fileId,
            long pathId,
            MaterialTextureChoice updated)
        {
            for (int i = 0; i < collection.Count; i++)
            {
                var item = collection[i];
                if (item.FileId == fileId && item.PathId == pathId)
                {
                    collection[i] = updated;
                    break;
                }
            }
        }

        private void SyncSelectionFromIds()
        {
            _suppressSync = true;
            try
            {
                var resolved = _domainService.ResolveSelectionFromIdTexts(_availableTextures, _fileIdText, _pathIdText);
                _selectedTextureChoice = resolved.MatchedChoice;
                _resolvedTextureName = resolved.ResolvedTextureName;
                _hydratedThumbnailPng = resolved.ThumbnailPngBytes;
                _hydratedDimensionsText = resolved.DimensionsText;
                _hydratedSourceFileLabel = resolved.SourceFileLabel;
            }
            finally
            {
                _suppressSync = false;
            }

            OnPropertyChanged(nameof(SelectedTextureChoice));
            OnPropertyChanged(nameof(ResolvedTextureName));
        }

        private void RevalidateAll()
        {
            if (_isRemoved)
            {
                ValidationError = null;
                return;
            }

            var result = _domainService.ValidateTextureSlotFields(
                PropertyName,
                _fileIdText,
                _pathIdText,
                _scaleXText,
                _scaleYText,
                _offsetXText,
                _offsetYText);

            if (!result.IsValid)
            {
                ValidationError = result.ErrorMessage;
                return;
            }

            _currentFileId = result.FileId;
            _currentPathId = result.PathId;
            _currentScaleX = result.ScaleX;
            _currentScaleY = result.ScaleY;
            _currentOffsetX = result.OffsetX;
            _currentOffsetY = result.OffsetY;
            ValidationError = null;
        }

        private void NotifyLocalReplacementChanged()
        {
            OnPropertyChanged(nameof(PendingLocalImagePath));
            OnPropertyChanged(nameof(HasLocalReplacementImage));
            OnPropertyChanged(nameof(LocalReplacementWidth));
            OnPropertyChanged(nameof(LocalReplacementHeight));
            OnPropertyChanged(nameof(LocalReplacementSummary));
            ClearLocalReplacementImageCommand.NotifyCanExecuteChanged();
        }

        private void NotifyMetadataAndAssignmentChanged()
        {
            OnPropertyChanged(nameof(CurrentFileId));
            OnPropertyChanged(nameof(CurrentPathId));
            OnPropertyChanged(nameof(IsAssigned));
            OnPropertyChanged(nameof(CanReplaceLocalImage));
            OnPropertyChanged(nameof(ThumbnailPngBytes));
            OnPropertyChanged(nameof(HasThumbnail));
            OnPropertyChanged(nameof(SourceFileDisplay));
            OnPropertyChanged(nameof(HasSourceFileDisplay));
            OnPropertyChanged(nameof(DimensionsDisplay));
            OnPropertyChanged(nameof(HasDimensionsDisplay));
            OnPropertyChanged(nameof(MetadataSummary));
            OnPropertyChanged(nameof(TargetSerializedFileName));
            OnPropertyChanged(nameof(TargetSourceDiskPath));
            OnPropertyChanged(nameof(HasAvailableTextures));
        }

        private void NotifyStateChanged()
        {
            OnPropertyChanged(nameof(IsEditable));
            OnPropertyChanged(nameof(RemoveButtonText));
            OnPropertyChanged(nameof(IsModified));
            OnPropertyChanged(nameof(StatusBadgeText));
            OnPropertyChanged(nameof(HasStatusBadge));
            ClearTextureCommand.NotifyCanExecuteChanged();
            ClearLocalReplacementImageCommand.NotifyCanExecuteChanged();
            ToggleTexturePickerCommand.NotifyCanExecuteChanged();
            SelectTextureChoiceCommand.NotifyCanExecuteChanged();
            ResetCommand.NotifyCanExecuteChanged();
            _onChanged();
        }
    }

    public sealed class MaterialKeywordRowViewModel : ViewModelBase
    {
        private readonly Action _onChanged;
        private bool _isEnabled;

        public MaterialKeywordRowViewModel(string keyword, bool isAdded, Action onChanged)
        {
            Keyword = keyword ?? throw new ArgumentNullException(nameof(keyword));
            IsAdded = isAdded;
            _isEnabled = true;
            _onChanged = onChanged ?? throw new ArgumentNullException(nameof(onChanged));
        }

        public string Keyword { get; }

        public bool IsAdded { get; }

        public bool IsEnabled
        {
            get => _isEnabled;
            set
            {
                if (SetProperty(ref _isEnabled, value))
                {
                    OnPropertyChanged(nameof(IsModified));
                    OnPropertyChanged(nameof(StatusBadgeText));
                    OnPropertyChanged(nameof(HasStatusBadge));
                    _onChanged();
                }
            }
        }

        public bool IsModified => IsAdded ? _isEnabled : !_isEnabled;

        public string StatusBadgeText => IsAdded
            ? (_isEnabled ? "Added" : "Discarded")
            : (_isEnabled ? string.Empty : "Will Remove");

        public bool HasStatusBadge => !string.IsNullOrEmpty(StatusBadgeText);
    }

    public sealed class MaterialEditorViewModel : ViewModelBase, IDisposable
    {
        private const int SearchDebounceMilliseconds = 120;
        private const int OffUiFilterThreshold = 256;

        private readonly MaterialEditorDomainService _domainService;
        private readonly MaterialEditorSnapshot _snapshot;
        private readonly List<MaterialTextureChoice> _availableTextures;
        private readonly SynchronizationContext? _uiContext;
        private readonly BulkObservableCollection<MaterialColorRowViewModel> _colors = new();
        private readonly BulkObservableCollection<MaterialColorRowViewModel> _filteredColors = new();
        private readonly BulkObservableCollection<MaterialScalarRowViewModel> _scalars = new();
        private readonly BulkObservableCollection<MaterialScalarRowViewModel> _filteredScalars = new();
        private readonly BulkObservableCollection<MaterialTextureRowViewModel> _textures = new();
        private readonly BulkObservableCollection<MaterialTextureRowViewModel> _filteredTextures = new();
        private readonly BulkObservableCollection<MaterialKeywordRowViewModel> _keywords = new();
        private readonly BulkObservableCollection<MaterialKeywordRowViewModel> _filteredKeywords = new();
        private CancellationTokenSource? _filterCts;
        private long _filterGeneration;
        private bool _disposed;

        private bool _isDockedMode;
        private bool _livePreviewEnabled = true;
        private bool _showEmptyTextureSlots = true;
        private bool _showInternalAndUnusedProperties;
        private int _assignedTextureSlotCount;
        private int _emptyTextureSlotCount;
        private int _internalOrUnusedPropertyCount;

        private string _searchText = string.Empty;
        private string _searchTextInput = string.Empty;
        private bool _showModifiedOnly;
        private string _newColorName = string.Empty;
        private string _newScalarName = string.Empty;
        private bool _newScalarIsInt;
        private string _newScalarValueText = "0";
        private string _newTextureSlotName = string.Empty;
        private string _newKeywordText = string.Empty;

        private string _customRenderQueueText;
        private int _currentCustomRenderQueue;
        private bool _enableInstancingVariants;
        private bool _doubleSidedGI;
        private string _shaderFileIdText;
        private int _currentShaderFileId;
        private string _shaderPathIdText;
        private long _currentShaderPathId;
        private string? _renderStateValidationError;

        private int _pendingChangeCount;
        private bool _hasMaterialPropertyChanges;
        private bool _hasPendingLocalImageReplacements;
        private bool _hasValidationErrors;
        private string _validationSummaryText = string.Empty;
        private string _summaryText = "No pending changes — edit any property above.";
        private string _statusText = "Ready. Original files are never modified.";
        private bool _suppressUpdates;

        public MaterialEditorViewModel(
            Material material,
            IReadOnlyList<MaterialTextureChoice>? availableTextures = null,
            string? displayNameOverride = null)
            : this(material, availableTextures, displayNameOverride, domainService: null)
        {
        }

        internal MaterialEditorViewModel(
            Material material,
            IReadOnlyList<MaterialTextureChoice>? availableTextures,
            string? displayNameOverride,
            MaterialEditorDomainService? domainService)
            : this(
                (domainService ?? MaterialEditorDomainService.Default).CreateSnapshot(material, displayNameOverride),
                availableTextures,
                domainService)
        {
        }

        public MaterialEditorViewModel(
            MaterialEditorSnapshot snapshot,
            IReadOnlyList<MaterialTextureChoice>? availableTextures = null)
            : this(snapshot, availableTextures, domainService: null)
        {
        }

        internal MaterialEditorViewModel(
            MaterialEditorSnapshot snapshot,
            IReadOnlyList<MaterialTextureChoice>? availableTextures,
            MaterialEditorDomainService? domainService)
        {
            _domainService = domainService ?? MaterialEditorDomainService.Default;
            _uiContext = SynchronizationContext.Current;
            _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
            _availableTextures = availableTextures != null
                ? new List<MaterialTextureChoice>(availableTextures)
                : new List<MaterialTextureChoice>();

            Colors = _colors;
            FilteredColors = _filteredColors;
            Scalars = _scalars;
            FilteredScalars = _filteredScalars;
            Textures = _textures;
            FilteredTextures = _filteredTextures;
            Keywords = _keywords;
            FilteredKeywords = _filteredKeywords;

            _currentCustomRenderQueue = _snapshot.CustomRenderQueue;
            _customRenderQueueText = _snapshot.CustomRenderQueue.ToString(CultureInfo.InvariantCulture);
            _enableInstancingVariants = _snapshot.EnableInstancingVariants;
            _doubleSidedGI = _snapshot.DoubleSidedGI;
            _currentShaderFileId = _snapshot.ShaderFileId;
            _shaderFileIdText = _snapshot.ShaderFileId.ToString(CultureInfo.InvariantCulture);
            _currentShaderPathId = _snapshot.ShaderPathId;
            _shaderPathIdText = _snapshot.ShaderPathId.ToString(CultureInfo.InvariantCulture);

            AddColorCommand = new RelayCommand(AddColor, CanAddColor);
            AddScalarCommand = new RelayCommand(AddScalar, CanAddScalar);
            AddTextureSlotCommand = new RelayCommand(AddTextureSlot, CanAddTextureSlot);
            AddKeywordCommand = new RelayCommand(AddKeyword, CanAddKeyword);
            ImportJsonCommand = new AsyncRelayCommand(ImportJsonInteractiveAsync);
            ExportJsonCommand = new AsyncRelayCommand(ExportJsonInteractiveAsync, () => CanExportJson);
            ReplaceSlotImageCommand = new AsyncRelayCommand<MaterialTextureRowViewModel>(
                ReplaceSlotImageInteractiveAsync,
                row => row != null && row.CanReplaceLocalImage);
            ResetAllCommand = new RelayCommand(ResetAll, () => PendingChangeCount > 0 || HasValidationErrors);
            QueueCommand = new RelayCommand(QueueAndClose, () => CanSave);
            SaveCommand = new RelayCommand(SaveAndClose, () => CanSave);
            CancelCommand = new RelayCommand(CancelAndClose);

            PopulateFromSnapshot(initializeFilterDefaults: true);
        }

        public event Action<bool>? RequestClose;

        public event Action? LivePreviewChanged;

        public Func<string, Task<string?>>? PickImportJsonFileAsync { get; set; }

        public Func<string, string, Task<string?>>? PickExportJsonFileAsync { get; set; }

        public Func<string, Task<string?>>? PickReplacementImageFileAsync { get; set; }

        public Func<string, Task<(byte[]? ThumbnailPng, int Width, int Height)?>>? DecodeReplacementImageAsync { get; set; }

        public Func<string, string, Task>? ShowErrorAsync { get; set; }

        public MaterialEditorSnapshot Snapshot => _snapshot;

        public string MaterialName => _snapshot.MaterialName;

        public string ShaderName => _snapshot.ShaderName;

        public bool HasShaderName => !string.IsNullOrWhiteSpace(_snapshot.ShaderName);

        public long PathId => _snapshot.PathId;

        public bool IsDockedMode
        {
            get => _isDockedMode;
            set
            {
                if (SetProperty(ref _isDockedMode, value))
                {
                    OnPropertyChanged(nameof(IsDialogMode));
                }
            }
        }

        public bool IsDialogMode => !_isDockedMode;

        public bool LivePreviewEnabled
        {
            get => _livePreviewEnabled;
            set
            {
                if (SetProperty(ref _livePreviewEnabled, value))
                {
                    LivePreviewChanged?.Invoke();
                }
            }
        }

        public bool ShowInternalAndUnusedProperties
        {
            get => _showInternalAndUnusedProperties;
            set
            {
                if (SetProperty(ref _showInternalAndUnusedProperties, value))
                {
                    FlushPendingFilter();
                }
            }
        }

        public int InternalOrUnusedPropertyCount => _internalOrUnusedPropertyCount;

        public bool HasInternalOrUnusedProperties => _internalOrUnusedPropertyCount > 0;

        public string ShowInternalAndUnusedLabel =>
            string.Create(CultureInfo.InvariantCulture, $"Internal/Unused ({_internalOrUnusedPropertyCount})");

        public ShaderCompositeClassification CompositeClassification =>
            _snapshot.CompositeClassification ?? ShaderCompositeClassification.None;

        public bool HasCompositeNotice => CompositeClassification.IsComposite;

        public string CompositeNoticeText => HasCompositeNotice
            ? $"Composite shader: {CompositeClassification.Reason}"
            : string.Empty;

        public bool ShowEmptyTextureSlots
        {
            get => _showEmptyTextureSlots;
            set
            {
                if (SetProperty(ref _showEmptyTextureSlots, value))
                {
                    FlushPendingFilter();
                }
            }
        }

        public int AssignedTextureSlotCount => _assignedTextureSlotCount;

        public int EmptyTextureSlotCount => _emptyTextureSlotCount;

        public bool HasEmptyTextureSlots => _emptyTextureSlotCount > 0;

        public bool HasHiddenEmptyTextureSlots =>
            !_showEmptyTextureSlots
            && _emptyTextureSlotCount > 0
            && string.IsNullOrWhiteSpace(_searchText)
            && !_showModifiedOnly;

        public string ShowEmptyTextureSlotsLabel =>
            string.Create(CultureInfo.InvariantCulture, $"Show empty slots ({_emptyTextureSlotCount})");

        public string TextureSlotFilterSummary => _domainService.FormatTextureSlotFilterSummary(
            Textures.Count,
            FilteredTextures.Count,
            _assignedTextureSlotCount,
            _emptyTextureSlotCount,
            _searchText,
            _showModifiedOnly,
            HasHiddenEmptyTextureSlots);

        public string DialogTitle => string.Create(CultureInfo.InvariantCulture, $"Visual Material Editor — {MaterialName} (PathID {PathId})");

        public string HeaderTitle => MaterialName;

        public string HeaderSubtitle => _domainService.FormatHeaderSubtitle(
            _snapshot,
            Colors.Count,
            Scalars.Count,
            _assignedTextureSlotCount,
            Textures.Count,
            Keywords.Count);

        public string SafetyNoticeText => "Edits produce a verified copy + .bak — original files are never overwritten.";

        public IReadOnlyList<MaterialTextureChoice> AvailableTextures => _availableTextures;

        public ObservableCollection<MaterialColorRowViewModel> Colors { get; }

        public ObservableCollection<MaterialColorRowViewModel> FilteredColors { get; }

        public ObservableCollection<MaterialScalarRowViewModel> Scalars { get; }

        public ObservableCollection<MaterialScalarRowViewModel> FilteredScalars { get; }

        public ObservableCollection<MaterialTextureRowViewModel> Textures { get; }

        public ObservableCollection<MaterialTextureRowViewModel> FilteredTextures { get; }

        public ObservableCollection<MaterialKeywordRowViewModel> Keywords { get; }

        public ObservableCollection<MaterialKeywordRowViewModel> FilteredKeywords { get; }

        public bool HasNoFilteredColors => FilteredColors.Count == 0;

        public bool HasNoFilteredScalars => FilteredScalars.Count == 0;

        public bool HasNoFilteredTextures => FilteredTextures.Count == 0;

        public bool HasNoFilteredKeywords => FilteredKeywords.Count == 0;

        public string ColorsTabHeader => string.Create(CultureInfo.InvariantCulture, $"Colors ({FilteredColors.Count})");

        public string ScalarsTabHeader => string.Create(CultureInfo.InvariantCulture, $"Floats & Ints ({FilteredScalars.Count})");

        public string TexturesTabHeader => _domainService.FormatTexturesTabHeader(
            Textures.Count,
            FilteredTextures.Count,
            _assignedTextureSlotCount,
            _emptyTextureSlotCount);

        public string RenderStateTabHeader => string.Create(CultureInfo.InvariantCulture, $"State ({FilteredKeywords.Count})");

        public string SearchText
        {
            get => _searchText;
            set
            {
                string next = value ?? string.Empty;
                CancelPendingFilter();
                bool inputChanged = SetProperty(ref _searchTextInput, next, nameof(SearchTextInput));
                if (SetProperty(ref _searchText, next) || inputChanged)
                {
                    RebuildFilteredCollections();
                }
            }
        }

        public string SearchTextInput
        {
            get => _searchTextInput;
            set
            {
                string next = value ?? string.Empty;
                if (!SetProperty(ref _searchTextInput, next))
                {
                    return;
                }

                ScheduleDebouncedFilter(next);
            }
        }

        public void FlushPendingFilter()
        {
            CancelPendingFilter();
            if (!string.Equals(_searchText, _searchTextInput, StringComparison.Ordinal))
            {
                _searchText = _searchTextInput;
                OnPropertyChanged(nameof(SearchText));
            }

            RebuildFilteredCollections();
        }

        public bool ShowModifiedOnly
        {
            get => _showModifiedOnly;
            set
            {
                if (SetProperty(ref _showModifiedOnly, value))
                {
                    FlushPendingFilter();
                }
            }
        }

        public string NewColorName
        {
            get => _newColorName;
            set
            {
                if (SetProperty(ref _newColorName, value ?? string.Empty))
                {
                    AddColorCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public string NewScalarName
        {
            get => _newScalarName;
            set
            {
                if (SetProperty(ref _newScalarName, value ?? string.Empty))
                {
                    AddScalarCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public bool NewScalarIsInt
        {
            get => _newScalarIsInt;
            set
            {
                if (SetProperty(ref _newScalarIsInt, value))
                {
                    AddScalarCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public string NewScalarValueText
        {
            get => _newScalarValueText;
            set
            {
                if (SetProperty(ref _newScalarValueText, value ?? string.Empty))
                {
                    AddScalarCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public string NewTextureSlotName
        {
            get => _newTextureSlotName;
            set
            {
                if (SetProperty(ref _newTextureSlotName, value ?? string.Empty))
                {
                    AddTextureSlotCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public string NewKeywordText
        {
            get => _newKeywordText;
            set
            {
                if (SetProperty(ref _newKeywordText, value ?? string.Empty))
                {
                    AddKeywordCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public string CustomRenderQueueText
        {
            get => _customRenderQueueText;
            set
            {
                if (SetProperty(ref _customRenderQueueText, value ?? string.Empty))
                {
                    ValidateRenderState();
                    RecalculateSummary();
                }
            }
        }

        public bool EnableInstancingVariants
        {
            get => _enableInstancingVariants;
            set
            {
                if (SetProperty(ref _enableInstancingVariants, value))
                {
                    RecalculateSummary();
                }
            }
        }

        public bool DoubleSidedGI
        {
            get => _doubleSidedGI;
            set
            {
                if (SetProperty(ref _doubleSidedGI, value))
                {
                    RecalculateSummary();
                }
            }
        }

        public string ShaderFileIdText
        {
            get => _shaderFileIdText;
            set
            {
                if (SetProperty(ref _shaderFileIdText, value ?? string.Empty))
                {
                    ValidateRenderState();
                    RecalculateSummary();
                }
            }
        }

        public string ShaderPathIdText
        {
            get => _shaderPathIdText;
            set
            {
                if (SetProperty(ref _shaderPathIdText, value ?? string.Empty))
                {
                    ValidateRenderState();
                    RecalculateSummary();
                }
            }
        }

        public string? RenderStateValidationError
        {
            get => _renderStateValidationError;
            private set
            {
                if (SetProperty(ref _renderStateValidationError, value))
                {
                    OnPropertyChanged(nameof(HasRenderStateValidationError));
                }
            }
        }

        public bool HasRenderStateValidationError => !string.IsNullOrEmpty(_renderStateValidationError);

        public int PendingChangeCount
        {
            get => _pendingChangeCount;
            private set => SetProperty(ref _pendingChangeCount, value);
        }

        public bool HasPendingLocalImageReplacements
        {
            get => _hasPendingLocalImageReplacements;
            private set => SetProperty(ref _hasPendingLocalImageReplacements, value);
        }

        public bool HasValidationErrors
        {
            get => _hasValidationErrors;
            private set => SetProperty(ref _hasValidationErrors, value);
        }

        public string ValidationSummaryText
        {
            get => _validationSummaryText;
            private set => SetProperty(ref _validationSummaryText, value);
        }

        public string SummaryText
        {
            get => _summaryText;
            private set => SetProperty(ref _summaryText, value);
        }

        public string StatusText
        {
            get => _statusText;
            set => SetProperty(ref _statusText, value ?? string.Empty);
        }

        public bool CanSave => PendingChangeCount > 0 && !HasValidationErrors;

        public bool CanExportJson => _hasMaterialPropertyChanges && !HasValidationErrors;

        public MaterialEditSpec? ConfirmedSpec { get; private set; }

        public IReadOnlyList<MaterialPendingLocalTextureEdit> ConfirmedLocalTextureEdits { get; private set; } =
            Array.Empty<MaterialPendingLocalTextureEdit>();

        public MaterialEditorDialogOutcome Outcome { get; private set; } = MaterialEditorDialogOutcome.Cancelled;

        public RelayCommand AddColorCommand { get; }

        public RelayCommand AddScalarCommand { get; }

        public RelayCommand AddTextureSlotCommand { get; }

        public RelayCommand AddKeywordCommand { get; }

        public AsyncRelayCommand ImportJsonCommand { get; }

        public AsyncRelayCommand ExportJsonCommand { get; }

        public AsyncRelayCommand<MaterialTextureRowViewModel> ReplaceSlotImageCommand { get; }

        public RelayCommand ResetAllCommand { get; }

        public RelayCommand QueueCommand { get; }

        public RelayCommand SaveCommand { get; }

        public RelayCommand CancelCommand { get; }

        public IReadOnlyList<MaterialPendingLocalTextureEdit> GetPendingLocalTextureReplacements() =>
            _domainService.CollectPendingLocalTextureReplacements(Textures);

        public void UpdateAvailableTextures(IReadOnlyList<MaterialTextureChoice> choices)
        {
            if (!ReferenceEquals(_availableTextures, choices))
            {
                _availableTextures.Clear();
                if (choices != null && choices.Count > 0)
                {
                    _availableTextures.AddRange(choices);
                }
            }

            foreach (var row in Textures)
            {
                row.SetAvailableTextures(_availableTextures);
            }
        }

        public void ApplyHydratedTextureMetadata(
            int fileId,
            long pathId,
            byte[]? thumbnailPngBytes,
            string? dimensionsText,
            string? sourceFileLabel,
            string? displayName = null)
        {
            if (pathId == 0)
            {
                return;
            }

            _domainService.TryMergeHydratedTextureChoice(
                _availableTextures,
                fileId,
                pathId,
                thumbnailPngBytes,
                dimensionsText,
                sourceFileLabel,
                displayName);

            foreach (var row in Textures)
            {
                row.UpdateChoiceMetadata(fileId, pathId, thumbnailPngBytes, dimensionsText, sourceFileLabel);
            }
        }

        public (
            Dictionary<string, UnityColor> Colors,
            Dictionary<string, float> Floats,
            Dictionary<string, UnityTexEnv> TexEnvs,
            HashSet<string> Keywords,
            int RenderQueue) BuildMergedLiveMaterialState(SerializedFile? sourceFile = null) =>
            _domainService.BuildMergedLiveMaterialState(
                Colors,
                Scalars,
                Textures,
                Keywords,
                _currentCustomRenderQueue,
                sourceFile);

        public MaterialEditSpec? BuildEditSpec()
        {
            ValidateRenderState();
            if (HasValidationErrors || HasRenderStateValidationError)
            {
                return null;
            }

            return _domainService.BuildEditSpec(
                _snapshot,
                Colors,
                Scalars,
                Textures,
                Keywords,
                _currentCustomRenderQueue,
                _enableInstancingVariants,
                _doubleSidedGI,
                _currentShaderFileId,
                _currentShaderPathId);
        }

        public void ApplySpec(MaterialEditSpec spec)
        {
            ArgumentNullException.ThrowIfNull(spec);

            _suppressUpdates = true;
            try
            {
                _domainService.ApplySpecToCollections(
                    spec,
                    Colors,
                    Scalars,
                    Textures,
                    Keywords,
                    _availableTextures,
                    OnRowChanged);

                if (spec.ShaderPPtr.HasValue)
                {
                    _currentShaderFileId = spec.ShaderPPtr.Value.FileId;
                    _currentShaderPathId = spec.ShaderPPtr.Value.PathId;
                    _shaderFileIdText = _currentShaderFileId.ToString(CultureInfo.InvariantCulture);
                    _shaderPathIdText = _currentShaderPathId.ToString(CultureInfo.InvariantCulture);
                    OnPropertyChanged(nameof(ShaderFileIdText));
                    OnPropertyChanged(nameof(ShaderPathIdText));
                }

                if (spec.CustomRenderQueue.HasValue)
                {
                    _currentCustomRenderQueue = spec.CustomRenderQueue.Value;
                    _customRenderQueueText = _currentCustomRenderQueue.ToString(CultureInfo.InvariantCulture);
                    OnPropertyChanged(nameof(CustomRenderQueueText));
                }

                if (spec.EnableInstancingVariants.HasValue)
                {
                    _enableInstancingVariants = spec.EnableInstancingVariants.Value;
                    OnPropertyChanged(nameof(EnableInstancingVariants));
                }

                if (spec.DoubleSidedGI.HasValue)
                {
                    _doubleSidedGI = spec.DoubleSidedGI.Value;
                    OnPropertyChanged(nameof(DoubleSidedGI));
                }
            }
            finally
            {
                _suppressUpdates = false;
            }

            ValidateRenderState();
            RebuildFilteredCollections();
            RecalculateSummary();
            OnPropertyChanged(nameof(HeaderSubtitle));
        }

        public void ApplySpecFromJsonFile(string jsonPath)
        {
            var spec = _domainService.ParsePatchFromJsonFile(jsonPath);
            ApplySpec(spec);
            StatusText = $"Imported Material patch JSON: {Path.GetFileName(jsonPath)} ({PendingChangeCount} pending change(s)).";
        }

        public void ExportSpecToJsonFile(string jsonPath)
        {
            if (string.IsNullOrWhiteSpace(jsonPath))
            {
                throw new ArgumentException("Export JSON path is required.", nameof(jsonPath));
            }

            var spec = BuildEditSpec()
                ?? throw new InvalidOperationException("No valid pending changes to export.");

            string fullPath = _domainService.ExportSpecToJsonFile(spec, jsonPath);
            StatusText = $"Exported Material patch JSON: {Path.GetFileName(fullPath)}.";
        }

        public void ResetAll()
        {
            PopulateFromSnapshot(initializeFilterDefaults: false);
            StatusText = "Reset all Material edits to original values.";
        }

        private void PopulateFromSnapshot(bool initializeFilterDefaults)
        {
            _suppressUpdates = true;
            try
            {
                var catalog = _domainService.BuildSnapshotCatalog(_snapshot);

                for (int i = 0; i < _textures.Count; i++)
                {
                    _textures[i].Dispose();
                }

                var colorRows = new List<MaterialColorRowViewModel>(catalog.Colors.Count);
                foreach (var entry in catalog.Colors)
                {
                    colorRows.Add(new MaterialColorRowViewModel(
                        entry.PropertyName,
                        entry.InitialColor,
                        isAdded: false,
                        OnRowChanged,
                        shaderDescription: entry.Classification.Description,
                        isInternalShaderProperty: entry.Classification.IsInternal,
                        isStaleProperty: entry.Classification.IsStale,
                        domainService: _domainService));
                }
                _colors.ReplaceAll(colorRows);

                var scalarRows = new List<MaterialScalarRowViewModel>(catalog.Scalars.Count);
                foreach (var entry in catalog.Scalars)
                {
                    scalarRows.Add(entry.IsInt
                        ? new MaterialScalarRowViewModel(
                            entry.PropertyName,
                            entry.InitialInt,
                            isAdded: false,
                            OnRowChanged,
                            shaderDescription: entry.Classification.Description,
                            isInternalShaderProperty: entry.Classification.IsInternal,
                            isStaleProperty: entry.Classification.IsStale,
                            domainService: _domainService)
                        : new MaterialScalarRowViewModel(
                            entry.PropertyName,
                            entry.InitialFloat,
                            isAdded: false,
                            OnRowChanged,
                            shaderDescription: entry.Classification.Description,
                            isInternalShaderProperty: entry.Classification.IsInternal,
                            isStaleProperty: entry.Classification.IsStale,
                            domainService: _domainService));
                }
                _scalars.ReplaceAll(scalarRows);

                var textureRows = new List<MaterialTextureRowViewModel>(catalog.Textures.Count);
                foreach (var entry in catalog.Textures)
                {
                    textureRows.Add(new MaterialTextureRowViewModel(
                        entry.PropertyName,
                        entry.FileId,
                        entry.PathId,
                        entry.Scale,
                        entry.Offset,
                        _availableTextures,
                        isAdded: false,
                        OnRowChanged,
                        shaderDescription: entry.Classification.Description,
                        isInternalShaderSlot: entry.Classification.IsInternal,
                        isStaleProperty: entry.Classification.IsStale,
                        domainService: _domainService));
                }
                _textures.ReplaceAll(textureRows);

                _internalOrUnusedPropertyCount = catalog.InternalOrUnusedPropertyCount;

                var keywordRows = new List<MaterialKeywordRowViewModel>(catalog.Keywords.Count);
                foreach (var kw in catalog.Keywords)
                {
                    keywordRows.Add(new MaterialKeywordRowViewModel(kw, isAdded: false, OnRowChanged));
                }
                _keywords.ReplaceAll(keywordRows);

                _currentCustomRenderQueue = _snapshot.CustomRenderQueue;
                _customRenderQueueText = _snapshot.CustomRenderQueue.ToString(CultureInfo.InvariantCulture);
                _enableInstancingVariants = _snapshot.EnableInstancingVariants;
                _doubleSidedGI = _snapshot.DoubleSidedGI;
                _currentShaderFileId = _snapshot.ShaderFileId;
                _shaderFileIdText = _snapshot.ShaderFileId.ToString(CultureInfo.InvariantCulture);
                _currentShaderPathId = _snapshot.ShaderPathId;
                _shaderPathIdText = _snapshot.ShaderPathId.ToString(CultureInfo.InvariantCulture);
                RenderStateValidationError = null;

                if (initializeFilterDefaults)
                {
                    _showEmptyTextureSlots = catalog.DefaultShowEmptyTextureSlots;
                    _showInternalAndUnusedProperties = false;
                }
            }
            finally
            {
                _suppressUpdates = false;
            }

            OnPropertyChanged(nameof(CustomRenderQueueText));
            OnPropertyChanged(nameof(EnableInstancingVariants));
            OnPropertyChanged(nameof(DoubleSidedGI));
            OnPropertyChanged(nameof(ShaderFileIdText));
            OnPropertyChanged(nameof(ShaderPathIdText));
            OnPropertyChanged(nameof(ShowEmptyTextureSlots));
            OnPropertyChanged(nameof(ShowInternalAndUnusedProperties));
            OnPropertyChanged(nameof(InternalOrUnusedPropertyCount));
            OnPropertyChanged(nameof(HasInternalOrUnusedProperties));
            OnPropertyChanged(nameof(ShowInternalAndUnusedLabel));
            OnPropertyChanged(nameof(HeaderSubtitle));

            RebuildFilteredCollections();
            RecalculateSummary();
        }

        private bool CanAddColor() =>
            _domainService.CanAddPropertyName(_newColorName, Colors.Select(static r => r.PropertyName));

        private void AddColor()
        {
            if (!CanAddColor())
            {
                return;
            }

            string name = _newColorName.Trim();
            Colors.Add(new MaterialColorRowViewModel(
                name,
                new UnityColor(1f, 1f, 1f, 1f),
                isAdded: true,
                OnRowChanged,
                shaderDescription: null,
                isInternalShaderProperty: false,
                isStaleProperty: false,
                domainService: _domainService));
            NewColorName = string.Empty;
            OnPropertyChanged(nameof(HeaderSubtitle));
            RebuildFilteredCollections();
            RecalculateSummary();
            StatusText = $"Added color property '{name}'.";
        }

        private bool CanAddScalar() =>
            _domainService.TryParseNewScalar(_newScalarName, _newScalarIsInt, _newScalarValueText, Scalars, out _, out _, out _);

        private void AddScalar()
        {
            if (!_domainService.TryParseNewScalar(_newScalarName, _newScalarIsInt, _newScalarValueText, Scalars, out string name, out int iv, out float fv))
            {
                return;
            }

            Scalars.Add(_newScalarIsInt
                ? new MaterialScalarRowViewModel(
                    name,
                    iv,
                    isAdded: true,
                    OnRowChanged,
                    shaderDescription: null,
                    isInternalShaderProperty: false,
                    isStaleProperty: false,
                    domainService: _domainService)
                : new MaterialScalarRowViewModel(
                    name,
                    fv,
                    isAdded: true,
                    OnRowChanged,
                    shaderDescription: null,
                    isInternalShaderProperty: false,
                    isStaleProperty: false,
                    domainService: _domainService));

            NewScalarName = string.Empty;
            NewScalarValueText = "0";
            OnPropertyChanged(nameof(HeaderSubtitle));
            RebuildFilteredCollections();
            RecalculateSummary();
            StatusText = $"Added {(_newScalarIsInt ? "int" : "float")} property '{name}'.";
        }

        private bool CanAddTextureSlot() =>
            _domainService.CanAddPropertyName(_newTextureSlotName, Textures.Select(static r => r.PropertyName));

        private void AddTextureSlot()
        {
            if (!CanAddTextureSlot())
            {
                return;
            }

            string name = _newTextureSlotName.Trim();
            Textures.Add(new MaterialTextureRowViewModel(
                name,
                fileId: 0,
                pathId: 0,
                scale: new Vector2(1f, 1f),
                offset: Vector2.Zero,
                _availableTextures,
                isAdded: true,
                OnRowChanged,
                shaderDescription: null,
                isInternalShaderSlot: false,
                isStaleProperty: false,
                domainService: _domainService));

            NewTextureSlotName = string.Empty;
            OnPropertyChanged(nameof(HeaderSubtitle));
            RebuildFilteredCollections();
            RecalculateSummary();
            StatusText = $"Added texture slot '{name}'.";
        }

        private bool CanAddKeyword() =>
            _domainService.TryNormalizeKeywordForAdd(_newKeywordText, out _);

        private void AddKeyword()
        {
            if (!_domainService.TryNormalizeKeywordForAdd(_newKeywordText, out string kw))
            {
                return;
            }

            var existing = Keywords.FirstOrDefault(k => string.Equals(k.Keyword, kw, StringComparison.Ordinal));
            if (existing != null)
            {
                existing.IsEnabled = true;
            }
            else
            {
                Keywords.Add(new MaterialKeywordRowViewModel(kw, isAdded: true, OnRowChanged));
            }

            NewKeywordText = string.Empty;
            OnPropertyChanged(nameof(HeaderSubtitle));
            RebuildFilteredCollections();
            RecalculateSummary();
            StatusText = $"Enabled shader keyword '{kw}'.";
        }

        private void OnRowChanged()
        {
            if (_suppressUpdates)
            {
                return;
            }

            UpdateTextureSlotCounts();
            RecalculateSummary();
        }

        private void UpdateTextureSlotCounts()
        {
            var (assigned, empty) = _domainService.CountTextureSlots(Textures);
            bool countsChanged = assigned != _assignedTextureSlotCount || empty != _emptyTextureSlotCount;
            _assignedTextureSlotCount = assigned;
            _emptyTextureSlotCount = empty;

            OnPropertyChanged(nameof(AssignedTextureSlotCount));
            OnPropertyChanged(nameof(EmptyTextureSlotCount));
            OnPropertyChanged(nameof(HasEmptyTextureSlots));
            OnPropertyChanged(nameof(HasHiddenEmptyTextureSlots));
            OnPropertyChanged(nameof(ShowEmptyTextureSlotsLabel));
            OnPropertyChanged(nameof(TextureSlotFilterSummary));
            OnPropertyChanged(nameof(TexturesTabHeader));
            if (countsChanged)
            {
                OnPropertyChanged(nameof(HeaderSubtitle));
            }
        }

        private void ValidateRenderState()
        {
            var result = _domainService.ValidateRenderStateFields(_customRenderQueueText, _shaderFileIdText, _shaderPathIdText);
            if (!result.IsValid)
            {
                RenderStateValidationError = result.ErrorMessage;
                return;
            }

            _currentCustomRenderQueue = result.CustomRenderQueue;
            _currentShaderFileId = result.ShaderFileId;
            _currentShaderPathId = result.ShaderPathId;
            RenderStateValidationError = null;
        }

        private void RebuildFilteredCollections()
        {
            ReplaceCollection(
                _filteredColors,
                _domainService.FilterColors(_colors, _searchText, _showModifiedOnly, _showInternalAndUnusedProperties));

            ReplaceCollection(
                _filteredScalars,
                _domainService.FilterScalars(_scalars, _searchText, _showModifiedOnly, _showInternalAndUnusedProperties));

            ReplaceCollection(
                _filteredTextures,
                _domainService.FilterAndPrioritizeTextures(
                    _textures,
                    _searchText,
                    _showModifiedOnly,
                    _showInternalAndUnusedProperties,
                    _showEmptyTextureSlots));

            ReplaceCollection(
                _filteredKeywords,
                _domainService.FilterKeywords(_keywords, _searchText, _showModifiedOnly));

            NotifyFilteredCollectionsChanged();
        }

        private void NotifyFilteredCollectionsChanged()
        {
            UpdateTextureSlotCounts();

            OnPropertyChanged(nameof(HasNoFilteredColors));
            OnPropertyChanged(nameof(HasNoFilteredScalars));
            OnPropertyChanged(nameof(HasNoFilteredTextures));
            OnPropertyChanged(nameof(HasNoFilteredKeywords));
            OnPropertyChanged(nameof(ColorsTabHeader));
            OnPropertyChanged(nameof(ScalarsTabHeader));
            OnPropertyChanged(nameof(TexturesTabHeader));
            OnPropertyChanged(nameof(RenderStateTabHeader));
        }

        private void ScheduleDebouncedFilter(string query)
        {
            CancelPendingFilter();
            if (_disposed)
            {
                return;
            }

            long generation = Interlocked.Increment(ref _filterGeneration);
            var cts = new CancellationTokenSource();
            _filterCts = cts;
            var colorsSnapshot = _colors.ToArray();
            var scalarsSnapshot = _scalars.ToArray();
            var texturesSnapshot = _textures.ToArray();
            var keywordsSnapshot = _keywords.ToArray();
            bool showModifiedOnly = _showModifiedOnly;
            bool showInternal = _showInternalAndUnusedProperties;
            bool showEmptySlots = _showEmptyTextureSlots;
            int totalCount = colorsSnapshot.Length + scalarsSnapshot.Length + texturesSnapshot.Length + keywordsSnapshot.Length;

            _ = RunDebouncedFilterAsync(
                colorsSnapshot,
                scalarsSnapshot,
                texturesSnapshot,
                keywordsSnapshot,
                query,
                showModifiedOnly,
                showInternal,
                showEmptySlots,
                totalCount,
                generation,
                cts);
        }

        private async Task RunDebouncedFilterAsync(
            MaterialColorRowViewModel[] colorsSnapshot,
            MaterialScalarRowViewModel[] scalarsSnapshot,
            MaterialTextureRowViewModel[] texturesSnapshot,
            MaterialKeywordRowViewModel[] keywordsSnapshot,
            string query,
            bool showModifiedOnly,
            bool showInternal,
            bool showEmptySlots,
            int totalCount,
            long generation,
            CancellationTokenSource cts)
        {
            var ct = cts.Token;
            try
            {
                await Task.Delay(SearchDebounceMilliseconds, ct).ConfigureAwait(false);
                (IReadOnlyList<MaterialColorRowViewModel> Colors,
                 IReadOnlyList<MaterialScalarRowViewModel> Scalars,
                 IReadOnlyList<MaterialTextureRowViewModel> Textures,
                 IReadOnlyList<MaterialKeywordRowViewModel> Keywords) result = totalCount >= OffUiFilterThreshold
                    ? await Task.Run(() => (
                        _domainService.FilterColors(colorsSnapshot, query, showModifiedOnly, showInternal),
                        _domainService.FilterScalars(scalarsSnapshot, query, showModifiedOnly, showInternal),
                        _domainService.FilterAndPrioritizeTextures(texturesSnapshot, query, showModifiedOnly, showInternal, showEmptySlots),
                        _domainService.FilterKeywords(keywordsSnapshot, query, showModifiedOnly)), ct).ConfigureAwait(false)
                    : (
                        _domainService.FilterColors(colorsSnapshot, query, showModifiedOnly, showInternal),
                        _domainService.FilterScalars(scalarsSnapshot, query, showModifiedOnly, showInternal),
                        _domainService.FilterAndPrioritizeTextures(texturesSnapshot, query, showModifiedOnly, showInternal, showEmptySlots),
                        _domainService.FilterKeywords(keywordsSnapshot, query, showModifiedOnly));

                if (_disposed || generation != Volatile.Read(ref _filterGeneration))
                {
                    return;
                }

                await RunOnUiAsync(() =>
                {
                    if (_disposed || generation != Volatile.Read(ref _filterGeneration))
                    {
                        return;
                    }

                    _searchText = query;
                    OnPropertyChanged(nameof(SearchText));
                    ReplaceCollection(_filteredColors, result.Colors);
                    ReplaceCollection(_filteredScalars, result.Scalars);
                    ReplaceCollection(_filteredTextures, result.Textures);
                    ReplaceCollection(_filteredKeywords, result.Keywords);
                    NotifyFilteredCollectionsChanged();
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref _filterCts, null, cts), cts))
                {
                    cts.Dispose();
                }
            }
        }

        private void CancelPendingFilter()
        {
            Interlocked.Increment(ref _filterGeneration);
            var prev = Interlocked.Exchange(ref _filterCts, null);
            if (prev != null)
            {
                try
                {
                    prev.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
                finally
                {
                    prev.Dispose();
                }
            }
        }

        private Task RunOnUiAsync(Action action)
        {
            if (_uiContext == null || SynchronizationContext.Current == _uiContext)
            {
                action();
                return Task.CompletedTask;
            }

            var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _uiContext.Post(_ =>
            {
                try
                {
                    action();
                    tcs.TrySetResult(null);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }, null);
            return tcs.Task;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CancelPendingFilter();
            for (int i = 0; i < _textures.Count; i++)
            {
                _textures[i].Dispose();
            }

            ImportJsonCommand.Cancel();
            ExportJsonCommand.Cancel();
            ReplaceSlotImageCommand.Cancel();
        }

        private static void ReplaceCollection<T>(BulkObservableCollection<T> target, IReadOnlyList<T> items)
        {
            target.ReplaceAll(items);
        }

        private void RecalculateSummary()
        {
            var summary = _domainService.ComputeChangeSummary(
                _snapshot,
                Colors,
                Scalars,
                Textures,
                Keywords,
                RenderStateValidationError,
                _currentCustomRenderQueue,
                _enableInstancingVariants,
                _doubleSidedGI,
                _currentShaderFileId,
                _currentShaderPathId);

            _hasMaterialPropertyChanges = summary.HasMaterialPropertyChanges;
            HasPendingLocalImageReplacements = summary.HasPendingLocalImageReplacements;
            PendingChangeCount = summary.PendingChangeCount;
            HasValidationErrors = summary.HasValidationErrors;
            ValidationSummaryText = summary.ValidationSummaryText;
            SummaryText = summary.SummaryText;

            OnPropertyChanged(nameof(CanSave));
            OnPropertyChanged(nameof(CanExportJson));
            ExportJsonCommand.NotifyCanExecuteChanged();
            ReplaceSlotImageCommand.NotifyCanExecuteChanged();
            QueueCommand.NotifyCanExecuteChanged();
            SaveCommand.NotifyCanExecuteChanged();
            ResetAllCommand.NotifyCanExecuteChanged();
            AddColorCommand.NotifyCanExecuteChanged();
            AddScalarCommand.NotifyCanExecuteChanged();
            AddTextureSlotCommand.NotifyCanExecuteChanged();
            AddKeywordCommand.NotifyCanExecuteChanged();

            if (!_suppressUpdates)
            {
                LivePreviewChanged?.Invoke();
            }
        }

        private async Task ImportJsonInteractiveAsync()
        {
            var picker = PickImportJsonFileAsync;
            if (picker == null)
            {
                return;
            }

            try
            {
                string? path = await picker($"Import Material Patch JSON for '{MaterialName}'");
                if (!string.IsNullOrWhiteSpace(path))
                {
                    ApplySpecFromJsonFile(path);
                }
            }
            catch (Exception ex)
            {
                StatusText = $"Failed to import Material patch JSON: {ex.Message}";
                if (ShowErrorAsync != null)
                {
                    await ShowErrorAsync("Import Material Patch JSON", $"Failed to import Material patch JSON:\n\n{ex.Message}");
                }
            }
        }

        private async Task ExportJsonInteractiveAsync()
        {
            var picker = PickExportJsonFileAsync;
            if (picker == null || !CanExportJson)
            {
                return;
            }

            try
            {
                string suggestedFileName = _domainService.BuildDefaultPatchExportFileName(MaterialName);
                string? path = await picker("Export Material Patch JSON", suggestedFileName);
                if (!string.IsNullOrWhiteSpace(path))
                {
                    ExportSpecToJsonFile(path);
                }
            }
            catch (Exception ex)
            {
                StatusText = $"Failed to export Material patch JSON: {ex.Message}";
                if (ShowErrorAsync != null)
                {
                    await ShowErrorAsync("Export Material Patch JSON", $"Failed to export Material patch JSON:\n\n{ex.Message}");
                }
            }
        }

        private async Task ReplaceSlotImageInteractiveAsync(MaterialTextureRowViewModel? row)
        {
            var picker = PickReplacementImageFileAsync;
            if (row == null || !row.CanReplaceLocalImage || picker == null)
            {
                return;
            }

            try
            {
                string? filePath = await picker($"Select replacement image for '{row.PropertyName}' ({row.ResolvedTextureName})");
                if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                {
                    return;
                }

                var decoder = DecodeReplacementImageAsync;
                var decoded = decoder != null
                    ? await decoder(filePath)
                    : await _domainService.DecodeLocalReplacementThumbnailAsync(filePath);
                if (decoded == null)
                {
                    StatusText = $"Could not decode image file: {Path.GetFileName(filePath)}";
                    if (ShowErrorAsync != null)
                    {
                        await ShowErrorAsync("Replace Slot Image", $"Could not decode image file:\n\n{filePath}");
                    }
                    return;
                }

                row.SetLocalReplacementImage(filePath, decoded.Value.ThumbnailPng, decoded.Value.Width, decoded.Value.Height);
                StatusText = $"Staged local image '{Path.GetFileName(filePath)}' ({decoded.Value.Width}×{decoded.Value.Height}) for {row.PropertyName}.";
            }
            catch (Exception ex)
            {
                StatusText = $"Failed to load replacement image: {ex.Message}";
                if (ShowErrorAsync != null)
                {
                    await ShowErrorAsync("Replace Slot Image", $"Failed to load replacement image:\n\n{ex.Message}");
                }
            }
        }

        private void QueueAndClose() => ConfirmAndClose(MaterialEditorDialogOutcome.AddToBatchQueue);

        private void SaveAndClose() => ConfirmAndClose(MaterialEditorDialogOutcome.SaveImmediate);

        private void ConfirmAndClose(MaterialEditorDialogOutcome outcome)
        {
            if (!CanSave)
            {
                return;
            }

            var spec = BuildEditSpec();
            var localTexEdits = GetPendingLocalTextureReplacements();
            if (spec == null && localTexEdits.Count == 0)
            {
                return;
            }

            ConfirmedSpec = spec;
            ConfirmedLocalTextureEdits = localTexEdits;
            Outcome = outcome;
            RequestClose?.Invoke(true);
        }

        private void CancelAndClose()
        {
            ConfirmedSpec = null;
            ConfirmedLocalTextureEdits = Array.Empty<MaterialPendingLocalTextureEdit>();
            Outcome = MaterialEditorDialogOutcome.Cancelled;
            RequestClose?.Invoke(false);
        }
    }
}
