#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Editing;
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

        public string CompactSubtitle
        {
            get
            {
                var parts = new List<string>(3);
                if (!string.IsNullOrWhiteSpace(SourceFileLabel))
                {
                    parts.Add(SourceFileLabel.Trim());
                }
                if (!string.IsNullOrWhiteSpace(DimensionsText))
                {
                    parts.Add(DimensionsText.Trim());
                }
                parts.Add(IdSummary);
                return string.Join(" · ", parts);
            }
        }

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
        public static MaterialEditorSnapshot FromMaterial(Material material, string? displayNameOverride = null)
        {
            ArgumentNullException.ThrowIfNull(material);

            var sheet = material.m_SavedProperties ?? new UnityPropertySheet();
            string name = !string.IsNullOrWhiteSpace(displayNameOverride)
                ? displayNameOverride.Trim()
                : (!string.IsNullOrWhiteSpace(material.m_Name) ? material.m_Name : $"Material #{material.m_PathID}");

            var colors = (sheet.m_Colors ?? Array.Empty<KeyValuePair<string, UnityColor>>()).ToArray();
            var floats = (sheet.m_Floats ?? Array.Empty<KeyValuePair<string, float>>()).ToArray();
            var ints = (sheet.m_Ints ?? Array.Empty<KeyValuePair<string, int>>()).ToArray();
            var textures = (sheet.m_TexEnvs ?? Array.Empty<KeyValuePair<string, UnityTexEnv>>())
                .Select(static kv => new MaterialEditorTextureSnapshot(
                    kv.Key,
                    kv.Value?.m_Texture?.m_FileID ?? 0,
                    kv.Value?.m_Texture?.m_PathID ?? 0,
                    kv.Value?.m_Scale ?? new Vector2(1f, 1f),
                    kv.Value?.m_Offset ?? Vector2.Zero))
                .ToArray();
            var keywords = (material.m_ValidKeywords ?? Array.Empty<string>())
                .Where(static k => !string.IsNullOrWhiteSpace(k))
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            string shaderName = string.Empty;
            ShaderPropertyMetadata? shaderMetadata = null;
            ShaderCompositeClassification? compositeClassification = null;
            try
            {
                var shader = ShaderPropertyMetadata.ResolveMaterialShader(material);
                if (shader != null)
                {
                    shaderName = !string.IsNullOrWhiteSpace(shader.m_ParsedForm?.m_Name)
                        ? shader.m_ParsedForm.m_Name
                        : (shader.m_Name ?? string.Empty);
                    shaderMetadata = ShaderPropertyMetadata.GetOrCreate(shader);
                    compositeClassification = shaderMetadata?.ClassifyComposite(material);
                }
            }
            catch
            {
                shaderName = string.Empty;
                shaderMetadata = null;
                compositeClassification = null;
            }

            return new MaterialEditorSnapshot(
                MaterialName: name,
                PathId: material.m_PathID,
                Colors: colors,
                Floats: floats,
                Ints: ints,
                Textures: textures,
                ValidKeywords: keywords,
                ShaderFileId: material.m_Shader?.m_FileID ?? 0,
                ShaderPathId: material.m_Shader?.m_PathID ?? 0,
                CustomRenderQueue: material.m_CustomRenderQueue,
                EnableInstancingVariants: material.m_EnableInstancingVariants,
                DoubleSidedGI: material.m_DoubleSidedGI,
                ShaderName: shaderName,
                ShaderMetadata: shaderMetadata,
                CompositeClassification: compositeClassification);
        }
    }

    public sealed class MaterialColorRowViewModel : ViewModelBase
    {
        private const float MaxHdrChannel = 10f;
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
        {
            PropertyName = propertyName ?? throw new ArgumentNullException(nameof(propertyName));
            ShaderDescription = (shaderDescription ?? string.Empty).Trim();
            IsInternalShaderProperty = isInternalShaderProperty;
            IsStaleProperty = isStaleProperty;
            _originalColor = ClampColor(initialColor);
            IsAdded = isAdded;
            _onChanged = onChanged ?? throw new ArgumentNullException(nameof(onChanged));

            _r = _originalColor.R;
            _g = _originalColor.G;
            _b = _originalColor.B;
            _a = _originalColor.A;
            _rText = FormatFloat(_r);
            _gText = FormatFloat(_g);
            _bText = FormatFloat(_b);
            _aText = FormatFloat(_a);
            _hexText = FormatHex(_r, _g, _b, _a);
            _previewColor = ToPreviewColor(_r, _g, _b, _a);
            _previewArgbHex = _previewColor.ToArgbHex();

            ResetCommand = new RelayCommand(ResetToOriginal, () => IsModified || HasValidationError || IsRemoved);
            ToggleRemoveCommand = new RelayCommand(ToggleRemove);
        }

        public string PropertyName { get; }

        public string ShaderDescription { get; }

        public bool IsInternalShaderProperty { get; }

        public bool IsStaleProperty { get; }

        public string DisplayLabel =>
            !string.IsNullOrWhiteSpace(ShaderDescription)
            && !string.Equals(ShaderDescription, PropertyName, StringComparison.OrdinalIgnoreCase)
                ? $"{ShaderDescription} ({PropertyName})"
                : PropertyName;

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
            set
            {
                double clamped = Math.Clamp(value, 0.0, 1.0);
                if (Math.Abs(clamped - Math.Clamp(_r, 0f, 1f)) > 1e-6)
                {
                    R = (float)clamped;
                }
            }
        }

        public double GSlider
        {
            get => Math.Clamp(_g, 0f, 1f);
            set
            {
                double clamped = Math.Clamp(value, 0.0, 1.0);
                if (Math.Abs(clamped - Math.Clamp(_g, 0f, 1f)) > 1e-6)
                {
                    G = (float)clamped;
                }
            }
        }

        public double BSlider
        {
            get => Math.Clamp(_b, 0f, 1f);
            set
            {
                double clamped = Math.Clamp(value, 0.0, 1.0);
                if (Math.Abs(clamped - Math.Clamp(_b, 0f, 1f)) > 1e-6)
                {
                    B = (float)clamped;
                }
            }
        }

        public double ASlider
        {
            get => Math.Clamp(_a, 0f, 1f);
            set
            {
                double clamped = Math.Clamp(value, 0.0, 1.0);
                if (Math.Abs(clamped - Math.Clamp(_a, 0f, 1f)) > 1e-6)
                {
                    A = (float)clamped;
                }
            }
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

                if (TryParseHex(next, out float r, out float g, out float b, out float a))
                {
                    _suppressSync = true;
                    try
                    {
                        _r = r;
                        _g = g;
                        _b = b;
                        _a = a;
                        _rText = FormatFloat(_r);
                        _gText = FormatFloat(_g);
                        _bText = FormatFloat(_b);
                        _aText = FormatFloat(_a);
                        ValidationError = null;
                        UpdatePreviewFromChannels();
                    }
                    finally
                    {
                        _suppressSync = false;
                    }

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
                    NotifyStateChanged();
                }
                else
                {
                    ValidationError = $"Color '{PropertyName}': invalid hex '{next}' (expected #RRGGBB or #RRGGBBAA).";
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

                return !FloatBitEqual(_r, _originalColor.R)
                    || !FloatBitEqual(_g, _originalColor.G)
                    || !FloatBitEqual(_b, _originalColor.B)
                    || !FloatBitEqual(_a, _originalColor.A);
            }
        }

        public string StatusBadgeText => _isRemoved
            ? (IsAdded ? "Discarded" : "Removed")
            : (IsAdded
                ? "Added"
                : (IsModified
                    ? "Modified"
                    : (IsInternalShaderProperty ? "Internal" : (IsStaleProperty ? "Unused" : string.Empty))));

        public bool HasStatusBadge => !string.IsNullOrEmpty(StatusBadgeText);

        public RelayCommand ResetCommand { get; }

        public RelayCommand ToggleRemoveCommand { get; }

        public UnityColor ToUnityColor() => new(_r, _g, _b, _a);

        public void SetColor(UnityColor color)
        {
            var clamped = ClampColor(color);
            _suppressSync = true;
            try
            {
                _isRemoved = false;
                _r = clamped.R;
                _g = clamped.G;
                _b = clamped.B;
                _a = clamped.A;
                _rText = FormatFloat(_r);
                _gText = FormatFloat(_g);
                _bText = FormatFloat(_b);
                _aText = FormatFloat(_a);
                _hexText = FormatHex(_r, _g, _b, _a);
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
            OnPropertyChanged(nameof(HexText));
            NotifyStateChanged();
        }

        public void ResetToOriginal()
        {
            SetColor(_originalColor);
        }

        private void ToggleRemove()
        {
            IsRemoved = !IsRemoved;
        }

        private void UpdateChannel(
            ref float backingField,
            float value,
            string propName,
            string sliderName,
            string textName,
            Action<string> setTextField)
        {
            float clamped = ClampChannel(value);
            if (FloatBitEqual(backingField, clamped) && !HasValidationError)
            {
                return;
            }

            backingField = clamped;
            _suppressSync = true;
            try
            {
                setTextField(FormatFloat(clamped));
                _hexText = FormatHex(_r, _g, _b, _a);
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

            if (TryParseChannel(next, out float parsed))
            {
                channelField = parsed;
                _suppressSync = true;
                try
                {
                    _hexText = FormatHex(_r, _g, _b, _a);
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
                ValidationError = $"Color '{PropertyName}' channel {channelLabel}: expected finite number in [0, 10].";
            }

            NotifyStateChanged();
        }

        private void RevalidateAllTextFields()
        {
            if (_isRemoved)
            {
                ValidationError = null;
                return;
            }

            if (!TryParseChannel(_rText, out _))
            {
                ValidationError = $"Color '{PropertyName}' channel R: expected finite number in [0, 10].";
            }
            else if (!TryParseChannel(_gText, out _))
            {
                ValidationError = $"Color '{PropertyName}' channel G: expected finite number in [0, 10].";
            }
            else if (!TryParseChannel(_bText, out _))
            {
                ValidationError = $"Color '{PropertyName}' channel B: expected finite number in [0, 10].";
            }
            else if (!TryParseChannel(_aText, out _))
            {
                ValidationError = $"Color '{PropertyName}' channel A: expected finite number in [0, 10].";
            }
            else if (!TryParseHex(_hexText, out _, out _, out _, out _))
            {
                ValidationError = $"Color '{PropertyName}': invalid hex '{_hexText}' (expected #RRGGBB or #RRGGBBAA).";
            }
            else
            {
                ValidationError = null;
            }
        }

        private void UpdatePreviewFromChannels()
        {
            var nextColor = ToPreviewColor(_r, _g, _b, _a);
            PreviewColor = nextColor;
            PreviewArgbHex = nextColor.ToArgbHex();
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

        private static bool TryParseChannel(string text, out float value)
        {
            if (float.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                && float.IsFinite(value)
                && value >= 0f
                && value <= MaxHdrChannel)
            {
                return true;
            }

            value = 0f;
            return false;
        }

        private static bool TryParseHex(string text, out float r, out float g, out float b, out float a)
        {
            r = g = b = 0f;
            a = 1f;
            string trimmed = text.Trim();
            if (trimmed.StartsWith('#'))
            {
                trimmed = trimmed[1..];
            }

            if (trimmed.Length != 6 && trimmed.Length != 8)
            {
                return false;
            }

            if (!byte.TryParse(trimmed.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte rb)
                || !byte.TryParse(trimmed.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte gb)
                || !byte.TryParse(trimmed.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte bb))
            {
                return false;
            }

            byte ab = 255;
            if (trimmed.Length == 8
                && !byte.TryParse(trimmed.AsSpan(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ab))
            {
                return false;
            }

            r = rb / 255f;
            g = gb / 255f;
            b = bb / 255f;
            a = ab / 255f;
            return true;
        }

        private static UnityColor ClampColor(UnityColor c) => new(
            ClampChannel(c.R),
            ClampChannel(c.G),
            ClampChannel(c.B),
            ClampChannel(c.A));

        private static float ClampChannel(float value) =>
            float.IsFinite(value) ? Math.Clamp(value, 0f, MaxHdrChannel) : 0f;

        private static byte ToByte(float channel) =>
            (byte)Math.Clamp((int)Math.Round(Math.Clamp(channel, 0f, 1f) * 255f, MidpointRounding.AwayFromZero), 0, 255);

        private static PreviewRgbaColor ToPreviewColor(float r, float g, float b, float a) =>
            new(ToByte(a), ToByte(r), ToByte(g), ToByte(b));

        private static string FormatHex(float r, float g, float b, float a) =>
            string.Create(CultureInfo.InvariantCulture, $"#{ToByte(r):X2}{ToByte(g):X2}{ToByte(b):X2}{ToByte(a):X2}");

        private static string FormatFloat(float value) =>
            value.ToString("0.####", CultureInfo.InvariantCulture);

        private static bool FloatBitEqual(float a, float b) =>
            BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);
    }

    public sealed class MaterialScalarRowViewModel : ViewModelBase
    {
        private static readonly HashSet<string> CommonNormalizedFloatProps = new(StringComparer.OrdinalIgnoreCase)
        {
            "_Metallic",
            "_Smoothness",
            "_Glossiness",
            "_GlossMapScale",
            "_Cutoff",
            "_BumpScale",
            "_OcclusionStrength",
            "_DetailNormalMapScale",
            "_Roughness",
            "_Alpha",
            "_Opacity",
            "_Parallax",
            "_SpecHighlights",
            "_GlossyReflections",
            "_WorkflowMode",
            "_Surface",
            "_Blend"
        };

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
        {
            PropertyName = propertyName ?? throw new ArgumentNullException(nameof(propertyName));
            ShaderDescription = (shaderDescription ?? string.Empty).Trim();
            IsInternalShaderProperty = isInternalShaderProperty;
            IsStaleProperty = isStaleProperty;
            IsInt = false;
            IsAdded = isAdded;
            _onChanged = onChanged ?? throw new ArgumentNullException(nameof(onChanged));

            _originalFloat = float.IsFinite(initialValue) ? initialValue : 0f;
            _currentFloat = _originalFloat;
            _valueText = _currentFloat.ToString(CultureInfo.InvariantCulture);
            ShowSlider = (_originalFloat >= 0f && _originalFloat <= 1f) || CommonNormalizedFloatProps.Contains(propertyName);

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
        {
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

        public string DisplayLabel =>
            !string.IsNullOrWhiteSpace(ShaderDescription)
            && !string.Equals(ShaderDescription, PropertyName, StringComparison.OrdinalIgnoreCase)
                ? $"{ShaderDescription} ({PropertyName})"
                : PropertyName;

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
                    float next = float.IsFinite((float)value) ? (float)value : 0f;
                    if (BitConverter.SingleToInt32Bits(next) == BitConverter.SingleToInt32Bits(_currentFloat) && !HasValidationError)
                    {
                        return;
                    }

                    _currentFloat = next;
                    _suppressSync = true;
                    try
                    {
                        _valueText = next.ToString("0.####", CultureInfo.InvariantCulture);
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
                    : BitConverter.SingleToInt32Bits(_currentFloat) != BitConverter.SingleToInt32Bits(_originalFloat);
            }
        }

        public string StatusBadgeText => _isRemoved
            ? (IsAdded ? "Discarded" : "Removed")
            : (IsAdded
                ? "Added"
                : (IsModified
                    ? "Modified"
                    : (IsInternalShaderProperty ? "Internal" : (IsStaleProperty ? "Unused" : string.Empty))));

        public bool HasStatusBadge => !string.IsNullOrEmpty(StatusBadgeText);

        public RelayCommand ResetCommand { get; }

        public RelayCommand ToggleRemoveCommand { get; }

        public void SetFloatValue(float value)
        {
            _isRemoved = false;
            _currentFloat = float.IsFinite(value) ? value : 0f;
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

        private void ToggleRemove()
        {
            IsRemoved = !IsRemoved;
        }

        private void ValidateCurrentText()
        {
            if (_isRemoved)
            {
                ValidationError = null;
                return;
            }

            string trimmed = _valueText.Trim();
            if (IsInt)
            {
                if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                {
                    _currentInt = parsed;
                    ValidationError = null;
                }
                else
                {
                    ValidationError = $"Int '{PropertyName}': invalid 32-bit integer '{_valueText}'.";
                }
            }
            else
            {
                if (float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
                    && float.IsFinite(parsed))
                {
                    _currentFloat = parsed;
                    ValidationError = null;
                }
                else
                {
                    ValidationError = $"Float '{PropertyName}': invalid finite number '{_valueText}'.";
                }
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

    public sealed class MaterialTextureRowViewModel : ViewModelBase
    {
        private const int MaxVisiblePickerEntries = 200;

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
        private bool _isAdvancedPPtrExpanded;
        private bool _filteredPickerDirty = true;
        private readonly ObservableCollection<MaterialTextureChoice> _filteredPickerTextures = new();
        private readonly ObservableCollection<MaterialTextureChoice> _activePickerTextures = new();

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
        {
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

            _selectedTextureChoice = FindMatchingChoice(fileId, pathId);
            _resolvedTextureName = ComputeResolvedTextureName(fileId, pathId, _selectedTextureChoice);
            _hydratedThumbnailPng = _selectedTextureChoice?.ThumbnailPngBytes;
            _hydratedDimensionsText = _selectedTextureChoice?.DimensionsText;
            _hydratedSourceFileLabel = _selectedTextureChoice?.SourceFileLabel;

            // Keep UI picker collections empty until the user explicitly opens this slot's inline picker
            // so opening a material with 15+ texture slots never materializes hidden UI containers.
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

        public string DisplayLabel =>
            !string.IsNullOrWhiteSpace(ShaderDescription)
            && !string.Equals(ShaderDescription, PropertyName, StringComparison.OrdinalIgnoreCase)
                ? $"{ShaderDescription} ({PropertyName})"
                : PropertyName;

        public bool IsAdded { get; }

        public IReadOnlyList<MaterialTextureChoice> AvailableTextures => _availableTextures;

        public bool HasAvailableTextures => _availableTextures.Count > 0;

        public void SetAvailableTextures(IReadOnlyList<MaterialTextureChoice> choices)
        {
            _availableTextures = choices ?? Array.Empty<MaterialTextureChoice>();
            OnPropertyChanged(nameof(AvailableTextures));
            OnPropertyChanged(nameof(HasAvailableTextures));
            ToggleTexturePickerCommand.NotifyCanExecuteChanged();

            var matched = FindMatchingChoice(_currentFileId, _currentPathId);
            if (matched != null)
            {
                _suppressSync = true;
                try
                {
                    _selectedTextureChoice = matched;
                    _resolvedTextureName = ComputeResolvedTextureName(_currentFileId, _currentPathId, matched);
                    if (_hydratedThumbnailPng == null && matched.ThumbnailPngBytes is { Length: > 0 })
                    {
                        _hydratedThumbnailPng = matched.ThumbnailPngBytes;
                    }
                    if (string.IsNullOrWhiteSpace(_hydratedDimensionsText) && !string.IsNullOrWhiteSpace(matched.DimensionsText))
                    {
                        _hydratedDimensionsText = matched.DimensionsText;
                    }
                    if (string.IsNullOrWhiteSpace(_hydratedSourceFileLabel) && !string.IsNullOrWhiteSpace(matched.SourceFileLabel))
                    {
                        _hydratedSourceFileLabel = matched.SourceFileLabel;
                    }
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
        /// so collapsed pickers materialize zero Avalonia containers.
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
            ? _hydratedSourceFileLabel!
            : (_selectedTextureChoice?.SourceFileLabel ?? string.Empty);

        public bool HasSourceFileDisplay => !string.IsNullOrWhiteSpace(SourceFileDisplay);

        public string DimensionsDisplay
        {
            get
            {
                if (HasLocalReplacementImage && _localReplacementWidth > 0 && _localReplacementHeight > 0)
                {
                    return string.Create(CultureInfo.InvariantCulture, $"{_localReplacementWidth}×{_localReplacementHeight}");
                }

                if (!string.IsNullOrWhiteSpace(_hydratedDimensionsText))
                {
                    return _hydratedDimensionsText!;
                }

                return _selectedTextureChoice?.DimensionsText ?? string.Empty;
            }
        }

        public bool HasDimensionsDisplay => !string.IsNullOrWhiteSpace(DimensionsDisplay);

        public string MetadataSummary
        {
            get
            {
                if (!IsAssigned)
                {
                    return "Empty texture slot";
                }

                var parts = new List<string>(3);
                if (HasSourceFileDisplay)
                {
                    parts.Add(SourceFileDisplay);
                }
                if (HasDimensionsDisplay)
                {
                    parts.Add(DimensionsDisplay);
                }
                if (parts.Count == 0)
                {
                    parts.Add(string.Create(CultureInfo.InvariantCulture, $"FileID {_currentFileId} · PathID {_currentPathId}"));
                }
                return string.Join(" · ", parts);
            }
        }

        public string? TargetSerializedFileName => _selectedTextureChoice?.SerializedFileName;

        public string? TargetSourceDiskPath => _selectedTextureChoice?.SourceDiskPath;

        public string? PendingLocalImagePath => _pendingLocalImagePath;

        public bool HasLocalReplacementImage => !string.IsNullOrWhiteSpace(_pendingLocalImagePath);

        public int LocalReplacementWidth => _localReplacementWidth;

        public int LocalReplacementHeight => _localReplacementHeight;

        public string LocalReplacementSummary
        {
            get
            {
                if (!HasLocalReplacementImage)
                {
                    return string.Empty;
                }

                string fileName = Path.GetFileName(_pendingLocalImagePath!) ?? _pendingLocalImagePath!;
                return _localReplacementWidth > 0 && _localReplacementHeight > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"Local: {fileName} ({_localReplacementWidth}×{_localReplacementHeight})")
                    : $"Local: {fileName}";
            }
        }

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
                        _activePickerTextures.Clear();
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
                if (SetProperty(ref _pickerSearchText, next))
                {
                    if (_isTexturePickerOpen || !_filteredPickerDirty)
                    {
                        RebuildFilteredPickerTextures();
                    }
                }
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
                        _resolvedTextureName = ComputeResolvedTextureName(_currentFileId, _currentPathId, value);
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
            set
            {
                string next = value ?? string.Empty;
                if (!SetProperty(ref _scaleXText, next) || _suppressSync)
                {
                    return;
                }

                RevalidateAll();
                OnPropertyChanged(nameof(CurrentScale));
                NotifyStateChanged();
            }
        }

        public string ScaleYText
        {
            get => _scaleYText;
            set
            {
                string next = value ?? string.Empty;
                if (!SetProperty(ref _scaleYText, next) || _suppressSync)
                {
                    return;
                }

                RevalidateAll();
                OnPropertyChanged(nameof(CurrentScale));
                NotifyStateChanged();
            }
        }

        public string OffsetXText
        {
            get => _offsetXText;
            set
            {
                string next = value ?? string.Empty;
                if (!SetProperty(ref _offsetXText, next) || _suppressSync)
                {
                    return;
                }

                RevalidateAll();
                OnPropertyChanged(nameof(CurrentOffset));
                NotifyStateChanged();
            }
        }

        public string OffsetYText
        {
            get => _offsetYText;
            set
            {
                string next = value ?? string.Empty;
                if (!SetProperty(ref _offsetYText, next) || _suppressSync)
                {
                    return;
                }

                RevalidateAll();
                OnPropertyChanged(nameof(CurrentOffset));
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

                return HasLocalReplacementImage
                    || _currentFileId != _originalFileId
                    || _currentPathId != _originalPathId
                    || !FloatBitEqual(_currentScaleX, _originalScale.X)
                    || !FloatBitEqual(_currentScaleY, _originalScale.Y)
                    || !FloatBitEqual(_currentOffsetX, _originalOffset.X)
                    || !FloatBitEqual(_currentOffsetY, _originalOffset.Y);
            }
        }

        public string StatusBadgeText => _isRemoved
            ? (IsAdded ? "Discarded" : "Removed")
            : (HasLocalReplacementImage
                ? "Local Image"
                : (IsAdded
                    ? "Added"
                    : (IsModified
                        ? "Modified"
                        : (IsInternalShaderSlot ? "Internal" : (IsStaleProperty ? "Unused" : string.Empty)))));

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
            var matchedInList = FindMatchingChoice(fileId, pathId);

            if (_currentFileId == fileId && _currentPathId == pathId)
            {
                _suppressSync = true;
                try
                {
                    if (matchedInList != null)
                    {
                        _selectedTextureChoice = matchedInList;
                        _resolvedTextureName = ComputeResolvedTextureName(fileId, pathId, matchedInList);
                    }

                    if (thumbnailPngBytes is { Length: > 0 })
                    {
                        _hydratedThumbnailPng = thumbnailPngBytes;
                    }
                    else if (_hydratedThumbnailPng == null && matchedInList?.ThumbnailPngBytes is { Length: > 0 })
                    {
                        _hydratedThumbnailPng = matchedInList.ThumbnailPngBytes;
                    }

                    if (!string.IsNullOrWhiteSpace(dimensionsText))
                    {
                        _hydratedDimensionsText = dimensionsText.Trim();
                    }
                    else if (string.IsNullOrWhiteSpace(_hydratedDimensionsText) && !string.IsNullOrWhiteSpace(matchedInList?.DimensionsText))
                    {
                        _hydratedDimensionsText = matchedInList!.DimensionsText;
                    }

                    if (!string.IsNullOrWhiteSpace(sourceFileLabel))
                    {
                        _hydratedSourceFileLabel = sourceFileLabel.Trim();
                    }
                    else if (string.IsNullOrWhiteSpace(_hydratedSourceFileLabel) && !string.IsNullOrWhiteSpace(matchedInList?.SourceFileLabel))
                    {
                        _hydratedSourceFileLabel = matchedInList!.SourceFileLabel;
                    }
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
                for (int i = 0; i < _filteredPickerTextures.Count; i++)
                {
                    var item = _filteredPickerTextures[i];
                    if (item.FileId == fileId && item.PathId == pathId)
                    {
                        _filteredPickerTextures[i] = matchedInList;
                        break;
                    }
                }
                for (int i = 0; i < _activePickerTextures.Count; i++)
                {
                    var item = _activePickerTextures[i];
                    if (item.FileId == fileId && item.PathId == pathId)
                    {
                        _activePickerTextures[i] = matchedInList;
                        break;
                    }
                }
            }
        }

        public MaterialTexturePatch? BuildPatchIfChanged()
        {
            if (_isRemoved || HasValidationError)
            {
                return null;
            }

            if (IsAdded)
            {
                return new MaterialTexturePatch(
                    PropertyName,
                    FileId: _currentFileId,
                    PathId: _currentPathId,
                    Scale: new Vector2(_currentScaleX, _currentScaleY),
                    Offset: new Vector2(_currentOffsetX, _currentOffsetY));
            }

            bool fileChanged = _currentFileId != _originalFileId;
            bool pathChanged = _currentPathId != _originalPathId;
            bool scaleChanged = !FloatBitEqual(_currentScaleX, _originalScale.X) || !FloatBitEqual(_currentScaleY, _originalScale.Y);
            bool offsetChanged = !FloatBitEqual(_currentOffsetX, _originalOffset.X) || !FloatBitEqual(_currentOffsetY, _originalOffset.Y);

            if (!fileChanged && !pathChanged && !scaleChanged && !offsetChanged)
            {
                return null;
            }

            return new MaterialTexturePatch(
                PropertyName,
                FileId: (fileChanged || pathChanged) ? _currentFileId : null,
                PathId: (fileChanged || pathChanged) ? _currentPathId : null,
                Scale: scaleChanged ? new Vector2(_currentScaleX, _currentScaleY) : null,
                Offset: offsetChanged ? new Vector2(_currentOffsetX, _currentOffsetY) : null);
        }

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

                _selectedTextureChoice = FindMatchingChoice(_currentFileId, _currentPathId);
                _resolvedTextureName = ComputeResolvedTextureName(_currentFileId, _currentPathId, _selectedTextureChoice);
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
                _selectedTextureChoice = FindMatchingChoice(0, 0);
                _resolvedTextureName = ComputeResolvedTextureName(0, 0, _selectedTextureChoice);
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

        private void ToggleTexturePicker()
        {
            IsTexturePickerOpen = !IsTexturePickerOpen;
        }

        private void ToggleRemove()
        {
            IsRemoved = !IsRemoved;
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
            _filteredPickerTextures.Clear();
            _activePickerTextures.Clear();
            string query = _pickerSearchText.Trim();
            int added = 0;

            for (int i = 0; i < _availableTextures.Count && added < MaxVisiblePickerEntries; i++)
            {
                var choice = _availableTextures[i];
                if (query.Length > 0 && !MatchesPickerQuery(choice, query))
                {
                    continue;
                }

                _filteredPickerTextures.Add(choice);
                if (_isTexturePickerOpen)
                {
                    _activePickerTextures.Add(choice);
                }
                added++;
            }

            OnPropertyChanged(nameof(HasNoFilteredPickerTextures));
        }

        private static bool MatchesPickerQuery(MaterialTextureChoice choice, string query)
        {
            if (choice.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (!string.IsNullOrWhiteSpace(choice.SourceFileLabel)
                && choice.SourceFileLabel.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (!string.IsNullOrWhiteSpace(choice.SerializedFileName)
                && choice.SerializedFileName.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (choice.PathId.ToString(CultureInfo.InvariantCulture).Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (choice.FileId.ToString(CultureInfo.InvariantCulture).Equals(query, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        private void SyncSelectionFromIds()
        {
            _suppressSync = true;
            try
            {
                if (int.TryParse(_fileIdText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int fId)
                    && long.TryParse(_pathIdText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long pId))
                {
                    var matched = FindMatchingChoice(fId, pId);
                    _selectedTextureChoice = matched;
                    _resolvedTextureName = ComputeResolvedTextureName(fId, pId, matched);
                    _hydratedThumbnailPng = matched?.ThumbnailPngBytes;
                    _hydratedDimensionsText = matched?.DimensionsText;
                    _hydratedSourceFileLabel = matched?.SourceFileLabel;
                }
                else
                {
                    _selectedTextureChoice = null;
                    _resolvedTextureName = "(Invalid PPtr)";
                    _hydratedThumbnailPng = null;
                    _hydratedDimensionsText = null;
                    _hydratedSourceFileLabel = null;
                }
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

            var inv = CultureInfo.InvariantCulture;
            if (!int.TryParse(_fileIdText.Trim(), NumberStyles.Integer, inv, out int fId) || fId < 0)
            {
                ValidationError = $"Texture '{PropertyName}': FileID must be a non-negative 32-bit integer.";
                return;
            }
            if (!long.TryParse(_pathIdText.Trim(), NumberStyles.Integer, inv, out long pId))
            {
                ValidationError = $"Texture '{PropertyName}': PathID must be a 64-bit integer.";
                return;
            }
            if (!TryParseFiniteFloat(_scaleXText, out float sx))
            {
                ValidationError = $"Texture '{PropertyName}': Scale X must be a finite number.";
                return;
            }
            if (!TryParseFiniteFloat(_scaleYText, out float sy))
            {
                ValidationError = $"Texture '{PropertyName}': Scale Y must be a finite number.";
                return;
            }
            if (!TryParseFiniteFloat(_offsetXText, out float ox))
            {
                ValidationError = $"Texture '{PropertyName}': Offset X must be a finite number.";
                return;
            }
            if (!TryParseFiniteFloat(_offsetYText, out float oy))
            {
                ValidationError = $"Texture '{PropertyName}': Offset Y must be a finite number.";
                return;
            }

            _currentFileId = fId;
            _currentPathId = pId;
            _currentScaleX = sx;
            _currentScaleY = sy;
            _currentOffsetX = ox;
            _currentOffsetY = oy;
            ValidationError = null;
        }

        private MaterialTextureChoice? FindMatchingChoice(int fileId, long pathId)
        {
            if (pathId == 0 && fileId == 0)
            {
                return null;
            }

            for (int i = 0; i < AvailableTextures.Count; i++)
            {
                var c = AvailableTextures[i];
                if (c.FileId == fileId && c.PathId == pathId)
                {
                    return c;
                }
            }

            return null;
        }

        private static string ComputeResolvedTextureName(int fileId, long pathId, MaterialTextureChoice? matched)
        {
            if (matched != null)
            {
                return matched.DisplayName;
            }

            if (fileId == 0 && pathId == 0)
            {
                return "None (empty slot)";
            }

            return string.Create(CultureInfo.InvariantCulture, $"Custom PPtr (FileID {fileId}, PathID {pathId})");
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

        private static bool TryParseFiniteFloat(string text, out float value)
        {
            if (float.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value))
            {
                return true;
            }

            value = 0f;
            return false;
        }

        private static bool FloatBitEqual(float a, float b) =>
            BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);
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

    public sealed class MaterialEditorViewModel : ViewModelBase
    {
        private readonly MaterialEditorSnapshot _snapshot;
        private readonly List<MaterialTextureChoice> _availableTextures;

        private bool _isDockedMode;
        private bool _livePreviewEnabled = true;
        private bool _showEmptyTextureSlots = true;
        private bool _showInternalAndUnusedProperties;
        private int _assignedTextureSlotCount;
        private int _emptyTextureSlotCount;
        private int _internalOrUnusedPropertyCount;

        private string _searchText = string.Empty;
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
            : this(MaterialEditorSnapshot.FromMaterial(material, displayNameOverride), availableTextures)
        {
        }

        public MaterialEditorViewModel(
            MaterialEditorSnapshot snapshot,
            IReadOnlyList<MaterialTextureChoice>? availableTextures = null)
        {
            _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
            _availableTextures = availableTextures != null
                ? new List<MaterialTextureChoice>(availableTextures)
                : new List<MaterialTextureChoice>();

            Colors = new ObservableCollection<MaterialColorRowViewModel>();
            FilteredColors = new ObservableCollection<MaterialColorRowViewModel>();
            Scalars = new ObservableCollection<MaterialScalarRowViewModel>();
            FilteredScalars = new ObservableCollection<MaterialScalarRowViewModel>();
            Textures = new ObservableCollection<MaterialTextureRowViewModel>();
            FilteredTextures = new ObservableCollection<MaterialTextureRowViewModel>();
            Keywords = new ObservableCollection<MaterialKeywordRowViewModel>();
            FilteredKeywords = new ObservableCollection<MaterialKeywordRowViewModel>();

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
                    RebuildFilteredCollections();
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
                    RebuildFilteredCollections();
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

        public string TextureSlotFilterSummary
        {
            get
            {
                if (Textures.Count == 0)
                {
                    return "No texture slots on this material";
                }

                if (!string.IsNullOrWhiteSpace(_searchText) || _showModifiedOnly)
                {
                    return string.Create(CultureInfo.InvariantCulture, $"Showing {FilteredTextures.Count} of {Textures.Count} slots");
                }

                if (HasHiddenEmptyTextureSlots)
                {
                    return string.Create(
                        CultureInfo.InvariantCulture,
                        $"{_assignedTextureSlotCount} assigned · {_emptyTextureSlotCount} empty hidden");
                }

                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"Showing all {Textures.Count} slots ({_assignedTextureSlotCount} assigned, {_emptyTextureSlotCount} empty)");
            }
        }

        public string DialogTitle => string.Create(CultureInfo.InvariantCulture, $"Visual Material Editor — {MaterialName} (PathID {PathId})");

        public string HeaderTitle => MaterialName;

        public string HeaderSubtitle => HasShaderName
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{ShaderName}  ·  PathID {PathId}  ·  {Colors.Count}C / {Scalars.Count}S / {_assignedTextureSlotCount}/{Textures.Count}T")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"PathID {PathId}  ·  {Colors.Count} color(s), {Scalars.Count} float/int(s), {Textures.Count} texture slot(s), {Keywords.Count} keyword(s)");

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

        public string TexturesTabHeader => Textures.Count > 0 && _assignedTextureSlotCount > 0 && _emptyTextureSlotCount > 0
            ? string.Create(CultureInfo.InvariantCulture, $"Textures ({_assignedTextureSlotCount}/{Textures.Count})")
            : string.Create(CultureInfo.InvariantCulture, $"Textures ({FilteredTextures.Count})");

        public string RenderStateTabHeader => string.Create(CultureInfo.InvariantCulture, $"State ({FilteredKeywords.Count})");

        public string SearchText
        {
            get => _searchText;
            set
            {
                string next = value ?? string.Empty;
                if (SetProperty(ref _searchText, next))
                {
                    RebuildFilteredCollections();
                }
            }
        }

        public bool ShowModifiedOnly
        {
            get => _showModifiedOnly;
            set
            {
                if (SetProperty(ref _showModifiedOnly, value))
                {
                    RebuildFilteredCollections();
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

        public IReadOnlyList<MaterialPendingLocalTextureEdit> GetPendingLocalTextureReplacements()
        {
            var list = new List<MaterialPendingLocalTextureEdit>();
            foreach (var row in Textures)
            {
                if (row.IsRemoved || !row.HasLocalReplacementImage || row.HasValidationError)
                {
                    continue;
                }

                list.Add(new MaterialPendingLocalTextureEdit(
                    SlotPropertyName: row.PropertyName,
                    TargetFileId: row.CurrentFileId,
                    TargetPathId: row.CurrentPathId,
                    TargetTextureName: row.ResolvedTextureName,
                    TargetSerializedFileName: row.TargetSerializedFileName,
                    TargetSourceDiskPath: row.TargetSourceDiskPath,
                    LocalImageFilePath: row.PendingLocalImagePath!,
                    ImageWidth: row.LocalReplacementWidth,
                    ImageHeight: row.LocalReplacementHeight));
            }

            return list;
        }

        public void UpdateAvailableTextures(IReadOnlyList<MaterialTextureChoice> choices)
        {
            _availableTextures.Clear();
            if (choices != null && choices.Count > 0)
            {
                _availableTextures.AddRange(choices);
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

            for (int i = 0; i < _availableTextures.Count; i++)
            {
                var existing = _availableTextures[i];
                if (existing.FileId == fileId && existing.PathId == pathId)
                {
                    string nextDisplayName = !string.IsNullOrWhiteSpace(displayName)
                        && (existing.DisplayName.StartsWith("Texture2D #", StringComparison.Ordinal)
                            || existing.DisplayName.StartsWith("Custom PPtr", StringComparison.Ordinal))
                        ? displayName.Trim()
                        : existing.DisplayName;

                    _availableTextures[i] = existing with
                    {
                        DisplayName = nextDisplayName,
                        ThumbnailPngBytes = thumbnailPngBytes is { Length: > 0 } ? thumbnailPngBytes : existing.ThumbnailPngBytes,
                        DimensionsText = !string.IsNullOrWhiteSpace(dimensionsText) ? dimensionsText.Trim() : existing.DimensionsText,
                        SourceFileLabel = !string.IsNullOrWhiteSpace(sourceFileLabel) ? sourceFileLabel.Trim() : existing.SourceFileLabel
                    };
                    break;
                }
            }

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
            int RenderQueue) BuildMergedLiveMaterialState(SerializedFile? sourceFile = null)
        {
            var colors = new Dictionary<string, UnityColor>(Colors.Count, StringComparer.Ordinal);
            foreach (var row in Colors)
            {
                if (!row.IsRemoved)
                {
                    colors[row.PropertyName] = row.ToUnityColor();
                }
            }

            var floats = new Dictionary<string, float>(Scalars.Count, StringComparer.Ordinal);
            foreach (var row in Scalars)
            {
                if (!row.IsRemoved)
                {
                    floats[row.PropertyName] = row.IsInt ? row.CurrentIntValue : row.CurrentFloatValue;
                }
            }

            var texEnvs = new Dictionary<string, UnityTexEnv>(Textures.Count, StringComparer.Ordinal);
            foreach (var row in Textures)
            {
                if (!row.IsRemoved)
                {
                    var pptr = new PPtr<Texture>(row.CurrentFileId, row.CurrentPathId, sourceFile!);
                    texEnvs[row.PropertyName] = new UnityTexEnv(pptr, row.CurrentScale, row.CurrentOffset);
                }
            }

            var keywords = new HashSet<string>(StringComparer.Ordinal);
            foreach (var kw in Keywords)
            {
                if (kw.IsEnabled)
                {
                    keywords.Add(kw.Keyword);
                }
            }

            return (colors, floats, texEnvs, keywords, _currentCustomRenderQueue);
        }

        public MaterialEditSpec? BuildEditSpec()
        {
            ValidateRenderState();
            if (HasValidationErrors)
            {
                return null;
            }

            Dictionary<string, UnityColor>? colors = null;
            Dictionary<string, float>? floats = null;
            Dictionary<string, int>? ints = null;
            List<MaterialTexturePatch>? textures = null;
            List<string>? removeProps = null;
            List<string>? addKeywords = null;
            List<string>? removeKeywords = null;

            foreach (var row in Colors)
            {
                if (row.IsRemoved)
                {
                    if (!row.IsAdded)
                    {
                        (removeProps ??= new List<string>()).Add(row.PropertyName);
                    }
                }
                else if (row.IsModified)
                {
                    (colors ??= new Dictionary<string, UnityColor>(StringComparer.Ordinal))[row.PropertyName] = row.ToUnityColor();
                }
            }

            foreach (var row in Scalars)
            {
                if (row.IsRemoved)
                {
                    if (!row.IsAdded)
                    {
                        (removeProps ??= new List<string>()).Add(row.PropertyName);
                    }
                }
                else if (row.IsModified)
                {
                    if (row.IsInt)
                    {
                        (ints ??= new Dictionary<string, int>(StringComparer.Ordinal))[row.PropertyName] = row.CurrentIntValue;
                    }
                    else
                    {
                        (floats ??= new Dictionary<string, float>(StringComparer.Ordinal))[row.PropertyName] = row.CurrentFloatValue;
                    }
                }
            }

            foreach (var row in Textures)
            {
                if (row.IsRemoved)
                {
                    if (!row.IsAdded)
                    {
                        (removeProps ??= new List<string>()).Add(row.PropertyName);
                    }
                }
                else
                {
                    var patch = row.BuildPatchIfChanged();
                    if (patch != null)
                    {
                        (textures ??= new List<MaterialTexturePatch>()).Add(patch);
                    }
                }
            }

            foreach (var kw in Keywords)
            {
                if (kw.IsAdded && kw.IsEnabled)
                {
                    (addKeywords ??= new List<string>()).Add(kw.Keyword);
                }
                else if (!kw.IsAdded && !kw.IsEnabled)
                {
                    (removeKeywords ??= new List<string>()).Add(kw.Keyword);
                }
            }

            (int FileId, long PathId)? shaderPPtr =
                (_currentShaderFileId != _snapshot.ShaderFileId || _currentShaderPathId != _snapshot.ShaderPathId)
                    ? (_currentShaderFileId, _currentShaderPathId)
                    : null;

            int? customRenderQueue = _currentCustomRenderQueue != _snapshot.CustomRenderQueue
                ? _currentCustomRenderQueue
                : null;

            bool? enableInstancing = _enableInstancingVariants != _snapshot.EnableInstancingVariants
                ? _enableInstancingVariants
                : null;

            bool? doubleSidedGi = _doubleSidedGI != _snapshot.DoubleSidedGI
                ? _doubleSidedGI
                : null;

            bool hasAny =
                (colors is { Count: > 0 })
                || (floats is { Count: > 0 })
                || (ints is { Count: > 0 })
                || (textures is { Count: > 0 })
                || (removeProps is { Count: > 0 })
                || shaderPPtr.HasValue
                || customRenderQueue.HasValue
                || enableInstancing.HasValue
                || doubleSidedGi.HasValue
                || (addKeywords is { Count: > 0 })
                || (removeKeywords is { Count: > 0 });

            if (!hasAny)
            {
                return null;
            }

            return new MaterialEditSpec
            {
                Colors = colors,
                Floats = floats,
                Ints = ints,
                Textures = textures,
                RemoveProperties = removeProps,
                ShaderPPtr = shaderPPtr,
                CustomRenderQueue = customRenderQueue,
                EnableInstancingVariants = enableInstancing,
                DoubleSidedGI = doubleSidedGi,
                AddValidKeywords = addKeywords,
                RemoveValidKeywords = removeKeywords
            };
        }

        public void ApplySpec(MaterialEditSpec spec)
        {
            ArgumentNullException.ThrowIfNull(spec);

            _suppressUpdates = true;
            try
            {
                if (spec.RemoveProperties != null)
                {
                    var removedSet = new HashSet<string>(spec.RemoveProperties, StringComparer.Ordinal);
                    foreach (var row in Colors)
                    {
                        if (removedSet.Contains(row.PropertyName))
                        {
                            row.IsRemoved = true;
                        }
                    }
                    foreach (var row in Scalars)
                    {
                        if (removedSet.Contains(row.PropertyName))
                        {
                            row.IsRemoved = true;
                        }
                    }
                    foreach (var row in Textures)
                    {
                        if (removedSet.Contains(row.PropertyName))
                        {
                            row.IsRemoved = true;
                        }
                    }
                }

                if (spec.Colors != null)
                {
                    foreach (var kv in spec.Colors)
                    {
                        var existing = Colors.FirstOrDefault(r => string.Equals(r.PropertyName, kv.Key, StringComparison.Ordinal));
                        if (existing != null)
                        {
                            existing.SetColor(kv.Value);
                        }
                        else
                        {
                            Colors.Add(new MaterialColorRowViewModel(kv.Key, kv.Value, isAdded: true, OnRowChanged));
                        }
                    }
                }

                if (spec.Floats != null)
                {
                    foreach (var kv in spec.Floats)
                    {
                        var existing = Scalars.FirstOrDefault(r => !r.IsInt && string.Equals(r.PropertyName, kv.Key, StringComparison.Ordinal));
                        if (existing != null)
                        {
                            existing.SetFloatValue(kv.Value);
                        }
                        else
                        {
                            Scalars.Add(new MaterialScalarRowViewModel(kv.Key, kv.Value, isAdded: true, OnRowChanged));
                        }
                    }
                }

                if (spec.Ints != null)
                {
                    foreach (var kv in spec.Ints)
                    {
                        var existing = Scalars.FirstOrDefault(r => r.IsInt && string.Equals(r.PropertyName, kv.Key, StringComparison.Ordinal));
                        if (existing != null)
                        {
                            existing.SetIntValue(kv.Value);
                        }
                        else
                        {
                            Scalars.Add(new MaterialScalarRowViewModel(kv.Key, kv.Value, isAdded: true, OnRowChanged));
                        }
                    }
                }

                if (spec.Textures != null)
                {
                    foreach (var texPatch in spec.Textures)
                    {
                        var existing = Textures.FirstOrDefault(r => string.Equals(r.PropertyName, texPatch.PropertyName, StringComparison.Ordinal));
                        if (existing != null)
                        {
                            existing.ApplyPatch(texPatch);
                        }
                        else
                        {
                            Textures.Add(new MaterialTextureRowViewModel(
                                texPatch.PropertyName,
                                texPatch.FileId ?? 0,
                                texPatch.PathId ?? 0,
                                texPatch.Scale ?? new Vector2(1f, 1f),
                                texPatch.Offset ?? Vector2.Zero,
                                _availableTextures,
                                isAdded: true,
                                OnRowChanged));
                        }
                    }
                }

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

                if (spec.RemoveValidKeywords != null)
                {
                    foreach (var kw in spec.RemoveValidKeywords)
                    {
                        var existing = Keywords.FirstOrDefault(r => string.Equals(r.Keyword, kw, StringComparison.Ordinal));
                        if (existing != null)
                        {
                            existing.IsEnabled = false;
                        }
                    }
                }

                if (spec.AddValidKeywords != null)
                {
                    foreach (var kw in spec.AddValidKeywords)
                    {
                        if (string.IsNullOrWhiteSpace(kw) || kw.Any(char.IsWhiteSpace))
                        {
                            continue;
                        }

                        var existing = Keywords.FirstOrDefault(r => string.Equals(r.Keyword, kw, StringComparison.Ordinal));
                        if (existing != null)
                        {
                            existing.IsEnabled = true;
                        }
                        else
                        {
                            Keywords.Add(new MaterialKeywordRowViewModel(kw, isAdded: true, OnRowChanged));
                        }
                    }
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
            var spec = EditPatchFiles.ParseMaterialEditSpecFromJsonFile(jsonPath);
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

            string fullPath = Path.GetFullPath(jsonPath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var stream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None);
            using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });

            writer.WriteStartObject();

            if (spec.Colors is { Count: > 0 })
            {
                writer.WritePropertyName("colors");
                writer.WriteStartObject();
                foreach (var kv in spec.Colors)
                {
                    writer.WritePropertyName(kv.Key);
                    writer.WriteStartArray();
                    writer.WriteNumberValue(kv.Value.R);
                    writer.WriteNumberValue(kv.Value.G);
                    writer.WriteNumberValue(kv.Value.B);
                    writer.WriteNumberValue(kv.Value.A);
                    writer.WriteEndArray();
                }
                writer.WriteEndObject();
            }

            if (spec.Floats is { Count: > 0 })
            {
                writer.WritePropertyName("floats");
                writer.WriteStartObject();
                foreach (var kv in spec.Floats)
                {
                    writer.WriteNumber(kv.Key, kv.Value);
                }
                writer.WriteEndObject();
            }

            if (spec.Ints is { Count: > 0 })
            {
                writer.WritePropertyName("ints");
                writer.WriteStartObject();
                foreach (var kv in spec.Ints)
                {
                    writer.WriteNumber(kv.Key, kv.Value);
                }
                writer.WriteEndObject();
            }

            if (spec.Textures is { Count: > 0 })
            {
                writer.WritePropertyName("textures");
                writer.WriteStartObject();
                foreach (var tex in spec.Textures)
                {
                    writer.WritePropertyName(tex.PropertyName);
                    writer.WriteStartObject();
                    if (tex.FileId.HasValue)
                    {
                        writer.WriteNumber("fileId", tex.FileId.Value);
                    }
                    if (tex.PathId.HasValue)
                    {
                        writer.WriteNumber("pathId", tex.PathId.Value);
                    }
                    if (tex.Scale.HasValue)
                    {
                        writer.WritePropertyName("scale");
                        writer.WriteStartArray();
                        writer.WriteNumberValue(tex.Scale.Value.X);
                        writer.WriteNumberValue(tex.Scale.Value.Y);
                        writer.WriteEndArray();
                    }
                    if (tex.Offset.HasValue)
                    {
                        writer.WritePropertyName("offset");
                        writer.WriteStartArray();
                        writer.WriteNumberValue(tex.Offset.Value.X);
                        writer.WriteNumberValue(tex.Offset.Value.Y);
                        writer.WriteEndArray();
                    }
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
            }

            if (spec.RemoveProperties is { Count: > 0 })
            {
                writer.WritePropertyName("removeProperties");
                writer.WriteStartArray();
                foreach (var prop in spec.RemoveProperties)
                {
                    writer.WriteStringValue(prop);
                }
                writer.WriteEndArray();
            }

            if (spec.ShaderPPtr.HasValue)
            {
                writer.WritePropertyName("shader");
                writer.WriteStartObject();
                writer.WriteNumber("fileId", spec.ShaderPPtr.Value.FileId);
                writer.WriteNumber("pathId", spec.ShaderPPtr.Value.PathId);
                writer.WriteEndObject();
            }

            if (spec.CustomRenderQueue.HasValue)
            {
                writer.WriteNumber("customRenderQueue", spec.CustomRenderQueue.Value);
            }

            if (spec.EnableInstancingVariants.HasValue)
            {
                writer.WriteBoolean("enableInstancingVariants", spec.EnableInstancingVariants.Value);
            }

            if (spec.DoubleSidedGI.HasValue)
            {
                writer.WriteBoolean("doubleSidedGI", spec.DoubleSidedGI.Value);
            }

            if (spec.AddValidKeywords is { Count: > 0 })
            {
                writer.WritePropertyName("addValidKeywords");
                writer.WriteStartArray();
                foreach (var kw in spec.AddValidKeywords)
                {
                    writer.WriteStringValue(kw);
                }
                writer.WriteEndArray();
            }

            if (spec.RemoveValidKeywords is { Count: > 0 })
            {
                writer.WritePropertyName("removeValidKeywords");
                writer.WriteStartArray();
                foreach (var kw in spec.RemoveValidKeywords)
                {
                    writer.WriteStringValue(kw);
                }
                writer.WriteEndArray();
            }

            writer.WriteEndObject();
            writer.Flush();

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
                var shaderMeta = _snapshot.ShaderMetadata;
                int internalOrUnusedCount = 0;

                Colors.Clear();
                foreach (var kv in _snapshot.Colors)
                {
                    ShaderPropertyDescriptor? desc = null;
                    bool hasDesc = shaderMeta != null && shaderMeta.TryGetDescriptor(kv.Key, out desc) && desc != null;
                    bool isInternal = hasDesc && desc!.IsHiddenInInspector;
                    bool isStale = shaderMeta != null && shaderMeta.IsStaleUndeclaredProperty(kv.Key);
                    if (isInternal || isStale) internalOrUnusedCount++;
                    Colors.Add(new MaterialColorRowViewModel(
                        kv.Key,
                        kv.Value,
                        isAdded: false,
                        OnRowChanged,
                        shaderDescription: hasDesc ? desc!.Description : null,
                        isInternalShaderProperty: isInternal,
                        isStaleProperty: isStale));
                }

                Scalars.Clear();
                foreach (var kv in _snapshot.Floats)
                {
                    ShaderPropertyDescriptor? desc = null;
                    bool hasDesc = shaderMeta != null && shaderMeta.TryGetDescriptor(kv.Key, out desc) && desc != null;
                    bool isInternal = hasDesc && desc!.IsHiddenInInspector;
                    bool isStale = shaderMeta != null && shaderMeta.IsStaleUndeclaredProperty(kv.Key);
                    if (isInternal || isStale) internalOrUnusedCount++;
                    Scalars.Add(new MaterialScalarRowViewModel(
                        kv.Key,
                        kv.Value,
                        isAdded: false,
                        OnRowChanged,
                        shaderDescription: hasDesc ? desc!.Description : null,
                        isInternalShaderProperty: isInternal,
                        isStaleProperty: isStale));
                }
                foreach (var kv in _snapshot.Ints)
                {
                    ShaderPropertyDescriptor? desc = null;
                    bool hasDesc = shaderMeta != null && shaderMeta.TryGetDescriptor(kv.Key, out desc) && desc != null;
                    bool isInternal = hasDesc && desc!.IsHiddenInInspector;
                    bool isStale = shaderMeta != null && shaderMeta.IsStaleUndeclaredProperty(kv.Key);
                    if (isInternal || isStale) internalOrUnusedCount++;
                    Scalars.Add(new MaterialScalarRowViewModel(
                        kv.Key,
                        kv.Value,
                        isAdded: false,
                        OnRowChanged,
                        shaderDescription: hasDesc ? desc!.Description : null,
                        isInternalShaderProperty: isInternal,
                        isStaleProperty: isStale));
                }

                Textures.Clear();
                foreach (var tex in _snapshot.Textures)
                {
                    ShaderPropertyDescriptor? desc = null;
                    bool hasDesc = shaderMeta != null && shaderMeta.TryGetDescriptor(tex.PropertyName, out desc) && desc != null;
                    bool isInternal = (hasDesc && (desc!.IsNonModifiableTexture || desc.IsHiddenInInspector || desc.IsPerRendererData))
                        || ShaderPropertyMetadata.IsGeneratedInternalPropertyName(tex.PropertyName);
                    bool isStale = shaderMeta != null && shaderMeta.IsStaleUndeclaredProperty(tex.PropertyName);
                    if (isInternal || isStale) internalOrUnusedCount++;
                    Textures.Add(new MaterialTextureRowViewModel(
                        tex.PropertyName,
                        tex.FileId,
                        tex.PathId,
                        tex.Scale,
                        tex.Offset,
                        _availableTextures,
                        isAdded: false,
                        OnRowChanged,
                        shaderDescription: hasDesc ? desc!.Description : null,
                        isInternalShaderSlot: isInternal,
                        isStaleProperty: isStale));
                }

                _internalOrUnusedPropertyCount = internalOrUnusedCount;

                Keywords.Clear();
                foreach (var kw in _snapshot.ValidKeywords)
                {
                    Keywords.Add(new MaterialKeywordRowViewModel(kw, isAdded: false, OnRowChanged));
                }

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
                    _showEmptyTextureSlots = !Textures.Any(static t => t.IsAssigned && !t.IsInternalShaderSlot && !t.IsStaleProperty);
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

        private bool CanAddColor()
        {
            string name = _newColorName.Trim();
            return name.Length > 0
                && !Colors.Any(r => string.Equals(r.PropertyName, name, StringComparison.Ordinal));
        }

        private void AddColor()
        {
            string name = _newColorName.Trim();
            if (!CanAddColor())
            {
                return;
            }

            Colors.Add(new MaterialColorRowViewModel(name, new UnityColor(1f, 1f, 1f, 1f), isAdded: true, OnRowChanged));
            NewColorName = string.Empty;
            OnPropertyChanged(nameof(HeaderSubtitle));
            RebuildFilteredCollections();
            RecalculateSummary();
            StatusText = $"Added color property '{name}'.";
        }

        private bool CanAddScalar()
        {
            string name = _newScalarName.Trim();
            if (name.Length == 0)
            {
                return false;
            }

            if (Scalars.Any(r => r.IsInt == _newScalarIsInt && string.Equals(r.PropertyName, name, StringComparison.Ordinal)))
            {
                return false;
            }

            string val = _newScalarValueText.Trim();
            return _newScalarIsInt
                ? int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
                : (float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out float f) && float.IsFinite(f));
        }

        private void AddScalar()
        {
            string name = _newScalarName.Trim();
            if (!CanAddScalar())
            {
                return;
            }

            string val = _newScalarValueText.Trim();
            if (_newScalarIsInt)
            {
                int iv = int.Parse(val, NumberStyles.Integer, CultureInfo.InvariantCulture);
                Scalars.Add(new MaterialScalarRowViewModel(name, iv, isAdded: true, OnRowChanged));
            }
            else
            {
                float fv = float.Parse(val, NumberStyles.Float, CultureInfo.InvariantCulture);
                Scalars.Add(new MaterialScalarRowViewModel(name, fv, isAdded: true, OnRowChanged));
            }

            NewScalarName = string.Empty;
            NewScalarValueText = "0";
            OnPropertyChanged(nameof(HeaderSubtitle));
            RebuildFilteredCollections();
            RecalculateSummary();
            StatusText = $"Added {(_newScalarIsInt ? "int" : "float")} property '{name}'.";
        }

        private bool CanAddTextureSlot()
        {
            string name = _newTextureSlotName.Trim();
            return name.Length > 0
                && !Textures.Any(r => string.Equals(r.PropertyName, name, StringComparison.Ordinal));
        }

        private void AddTextureSlot()
        {
            string name = _newTextureSlotName.Trim();
            if (!CanAddTextureSlot())
            {
                return;
            }

            Textures.Add(new MaterialTextureRowViewModel(
                name,
                fileId: 0,
                pathId: 0,
                scale: new Vector2(1f, 1f),
                offset: Vector2.Zero,
                _availableTextures,
                isAdded: true,
                OnRowChanged));

            NewTextureSlotName = string.Empty;
            OnPropertyChanged(nameof(HeaderSubtitle));
            RebuildFilteredCollections();
            RecalculateSummary();
            StatusText = $"Added texture slot '{name}'.";
        }

        private bool CanAddKeyword()
        {
            string kw = _newKeywordText.Trim();
            return kw.Length > 0 && !kw.Any(char.IsWhiteSpace);
        }

        private void AddKeyword()
        {
            string kw = _newKeywordText.Trim();
            if (!CanAddKeyword())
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
            int assigned = 0;
            int empty = 0;
            foreach (var row in Textures)
            {
                if (row.IsAssigned)
                {
                    assigned++;
                }
                else
                {
                    empty++;
                }
            }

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
            var inv = CultureInfo.InvariantCulture;
            if (!int.TryParse(_customRenderQueueText.Trim(), NumberStyles.Integer, inv, out int rq))
            {
                RenderStateValidationError = "Custom Render Queue must be a valid 32-bit integer.";
                return;
            }
            if (!int.TryParse(_shaderFileIdText.Trim(), NumberStyles.Integer, inv, out int sf) || sf < 0)
            {
                RenderStateValidationError = "Shader FileID must be a non-negative 32-bit integer.";
                return;
            }
            if (!long.TryParse(_shaderPathIdText.Trim(), NumberStyles.Integer, inv, out long sp))
            {
                RenderStateValidationError = "Shader PathID must be a valid 64-bit integer.";
                return;
            }

            _currentCustomRenderQueue = rq;
            _currentShaderFileId = sf;
            _currentShaderPathId = sp;
            RenderStateValidationError = null;
        }

        private void RebuildFilteredCollections()
        {
            string q = _searchText.Trim();

            FilteredColors.Clear();
            foreach (var row in Colors)
            {
                if (_showModifiedOnly && !row.IsModified)
                {
                    continue;
                }
                if (q.Length > 0)
                {
                    if (!row.PropertyName.Contains(q, StringComparison.OrdinalIgnoreCase)
                        && !row.ShaderDescription.Contains(q, StringComparison.OrdinalIgnoreCase)
                        && !row.HexText.Contains(q, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }
                else if (!_showModifiedOnly && !_showInternalAndUnusedProperties && (row.IsInternalShaderProperty || row.IsStaleProperty) && !row.IsModified)
                {
                    continue;
                }
                FilteredColors.Add(row);
            }

            FilteredScalars.Clear();
            foreach (var row in Scalars)
            {
                if (_showModifiedOnly && !row.IsModified)
                {
                    continue;
                }
                if (q.Length > 0)
                {
                    if (!row.PropertyName.Contains(q, StringComparison.OrdinalIgnoreCase)
                        && !row.ShaderDescription.Contains(q, StringComparison.OrdinalIgnoreCase)
                        && !row.TypeLabel.Contains(q, StringComparison.OrdinalIgnoreCase)
                        && !row.ValueText.Contains(q, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }
                else if (!_showModifiedOnly && !_showInternalAndUnusedProperties && (row.IsInternalShaderProperty || row.IsStaleProperty) && !row.IsModified)
                {
                    continue;
                }
                FilteredScalars.Add(row);
            }

            FilteredTextures.Clear();
            var prioritizedTextures = new List<MaterialTextureRowViewModel>(Textures.Count);
            var secondaryTextures = new List<MaterialTextureRowViewModel>(Textures.Count);
            foreach (var row in Textures)
            {
                if (_showModifiedOnly && !row.IsModified)
                {
                    continue;
                }

                if (q.Length > 0)
                {
                    if (!row.PropertyName.Contains(q, StringComparison.OrdinalIgnoreCase)
                        && !row.ShaderDescription.Contains(q, StringComparison.OrdinalIgnoreCase)
                        && !row.ResolvedTextureName.Contains(q, StringComparison.OrdinalIgnoreCase)
                        && !row.SourceFileDisplay.Contains(q, StringComparison.OrdinalIgnoreCase)
                        && !row.PathIdText.Contains(q, StringComparison.OrdinalIgnoreCase)
                        && !row.LocalReplacementSummary.Contains(q, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }
                else if (!_showModifiedOnly)
                {
                    if (!_showInternalAndUnusedProperties && (row.IsInternalShaderSlot || row.IsStaleProperty) && !row.IsModified)
                    {
                        continue;
                    }
                    if (!_showEmptyTextureSlots && !row.IsAssigned && !row.IsModified)
                    {
                        continue;
                    }
                }

                if (row.IsAssigned || row.IsModified)
                {
                    prioritizedTextures.Add(row);
                }
                else
                {
                    secondaryTextures.Add(row);
                }
            }

            foreach (var row in prioritizedTextures)
            {
                FilteredTextures.Add(row);
            }
            foreach (var row in secondaryTextures)
            {
                FilteredTextures.Add(row);
            }

            FilteredKeywords.Clear();
            foreach (var row in Keywords)
            {
                if (_showModifiedOnly && !row.IsModified)
                {
                    continue;
                }
                if (q.Length > 0 && !row.Keyword.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                FilteredKeywords.Add(row);
            }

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

        private void RecalculateSummary()
        {
            int changes = 0;
            int materialChanges = 0;
            int localImageChanges = 0;
            var errors = new List<string>();

            foreach (var row in Colors)
            {
                if (row.IsModified)
                {
                    changes++;
                    materialChanges++;
                }
                if (row.HasValidationError) errors.Add(row.ValidationError!);
            }

            foreach (var row in Scalars)
            {
                if (row.IsModified)
                {
                    changes++;
                    materialChanges++;
                }
                if (row.HasValidationError) errors.Add(row.ValidationError!);
            }

            foreach (var row in Textures)
            {
                if (row.IsModified) changes++;
                if (!row.IsRemoved && row.HasLocalReplacementImage)
                {
                    localImageChanges++;
                }
                if ((row.IsRemoved && !row.IsAdded) || row.BuildPatchIfChanged() != null)
                {
                    materialChanges++;
                }
                if (row.HasValidationError) errors.Add(row.ValidationError!);
            }

            foreach (var kw in Keywords)
            {
                if (kw.IsModified)
                {
                    changes++;
                    materialChanges++;
                }
            }

            if (HasRenderStateValidationError)
            {
                errors.Add(RenderStateValidationError!);
            }
            else
            {
                if (_currentCustomRenderQueue != _snapshot.CustomRenderQueue) { changes++; materialChanges++; }
                if (_enableInstancingVariants != _snapshot.EnableInstancingVariants) { changes++; materialChanges++; }
                if (_doubleSidedGI != _snapshot.DoubleSidedGI) { changes++; materialChanges++; }
                if (_currentShaderFileId != _snapshot.ShaderFileId || _currentShaderPathId != _snapshot.ShaderPathId) { changes++; materialChanges++; }
            }

            _hasMaterialPropertyChanges = materialChanges > 0;
            HasPendingLocalImageReplacements = localImageChanges > 0;
            PendingChangeCount = changes;
            HasValidationErrors = errors.Count > 0;
            ValidationSummaryText = errors.Count == 0
                ? string.Empty
                : (errors.Count == 1
                    ? errors[0]
                    : string.Create(CultureInfo.InvariantCulture, $"{errors.Count} validation error(s) — first: {errors[0]}"));

            if (HasValidationErrors)
            {
                SummaryText = ValidationSummaryText;
            }
            else if (changes == 0)
            {
                SummaryText = "No pending changes — edit any property above.";
            }
            else if (localImageChanges > 0 && materialChanges > 0)
            {
                SummaryText = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{changes} pending change(s) ({localImageChanges} local image replacement(s)) — original files untouched");
            }
            else if (localImageChanges > 0)
            {
                SummaryText = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{localImageChanges} local image replacement(s) staged — original files untouched");
            }
            else
            {
                SummaryText = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{changes} pending change(s) — original file will not be modified");
            }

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
                string safeName = AssetExportHelper.FixFileName(MaterialName);
                if (string.IsNullOrWhiteSpace(safeName))
                {
                    safeName = "material";
                }

                string? path = await picker("Export Material Patch JSON", $"{safeName}_patch.json");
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
            const int replacementThumbnailMaxDimension = 72;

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
                    : await Task.Run(() => ImageThumbnailHelper.DecodeLocalImageThumbnail(filePath, replacementThumbnailMaxDimension));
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

        private void QueueAndClose()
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
            Outcome = MaterialEditorDialogOutcome.AddToBatchQueue;
            RequestClose?.Invoke(true);
        }

        private void SaveAndClose()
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
            Outcome = MaterialEditorDialogOutcome.SaveImmediate;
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
