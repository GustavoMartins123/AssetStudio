#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;

namespace AssetStudio.Avalonia.ViewModels
{
    public sealed class Texture2DEditorViewModel : ViewModelBase
    {
        private byte[]? _originalThumbnailPngBytes;
        private string? _replacementFilePath;
        private int _replacementWidth;
        private int _replacementHeight;
        private byte[]? _replacementThumbnailPngBytes;
        private bool _generateMipmaps = true;
        private bool _livePreviewEnabled = true;
        private bool _isDockedMode = true;
        private string _statusText = "Ready. Original files are never modified.";
        private string _summaryText = "No replacement image selected — choose a local image below.";

        public Texture2DEditorViewModel(
            Texture2D texture,
            byte[]? originalThumbnailPngBytes = null,
            bool isDockedMode = true)
            : this(
                RequireTexture(texture).m_Name,
                texture.m_PathID,
                texture.m_Width,
                texture.m_Height,
                texture.m_TextureFormat.ToString(),
                originalThumbnailPngBytes,
                isDockedMode)
        {
        }

        public Texture2DEditorViewModel(
            string assetName,
            long pathId,
            int originalWidth,
            int originalHeight,
            string originalFormatText,
            byte[]? originalThumbnailPngBytes = null,
            bool isDockedMode = true)
        {
            AssetName = string.IsNullOrWhiteSpace(assetName)
                ? string.Create(CultureInfo.InvariantCulture, $"Texture2D #{pathId}")
                : assetName.Trim();
            PathId = pathId;
            OriginalWidth = Math.Max(0, originalWidth);
            OriginalHeight = Math.Max(0, originalHeight);
            OriginalFormatText = string.IsNullOrWhiteSpace(originalFormatText)
                ? "Unknown"
                : originalFormatText.Trim();
            _originalThumbnailPngBytes = originalThumbnailPngBytes is { Length: > 0 } ? originalThumbnailPngBytes : null;
            _isDockedMode = isDockedMode;

            ChooseReplacementImageCommand = new AsyncRelayCommand(ChooseReplacementImageInteractiveAsync);
            ResetAllCommand = new RelayCommand(ClearReplacementImage, () => HasReplacementImage);
            QueueCommand = new RelayCommand(QueueAndClose, () => CanSave);
            SaveCommand = new RelayCommand(SaveAndClose, () => CanSave);
            CancelCommand = new RelayCommand(CancelAndClose);
        }

        public event Action? LivePreviewChanged;

        public event Action<bool>? RequestClose;

        public Func<string, Task<string?>>? PickReplacementImageFileAsync { get; set; }

        public Func<string, Task<(byte[]? ThumbnailPng, int Width, int Height)?>>? DecodeReplacementImageAsync { get; set; }

        public Func<string, string, Task>? ShowErrorAsync { get; set; }

        public string AssetName { get; }

        public long PathId { get; }

        public string HeaderTitle => AssetName;

        public string HeaderSubtitle => OriginalWidth > 0 && OriginalHeight > 0
            ? string.Create(CultureInfo.InvariantCulture, $"PathID {PathId}  ·  {OriginalDimensionsText}  ·  {OriginalFormatText}")
            : string.Create(CultureInfo.InvariantCulture, $"PathID {PathId}  ·  {OriginalFormatText}");

        public int OriginalWidth { get; }

        public int OriginalHeight { get; }

        public string OriginalFormatText { get; }

        public string OriginalDimensionsText => OriginalWidth > 0 && OriginalHeight > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{OriginalWidth}×{OriginalHeight}")
            : "Unknown";

        public byte[]? OriginalThumbnailPngBytes
        {
            get => _originalThumbnailPngBytes;
            private set
            {
                if (SetProperty(ref _originalThumbnailPngBytes, value))
                {
                    OnPropertyChanged(nameof(HasOriginalThumbnail));
                }
            }
        }

        public bool HasOriginalThumbnail => _originalThumbnailPngBytes is { Length: > 0 };

        public string? ReplacementFilePath
        {
            get => _replacementFilePath;
            private set => SetProperty(ref _replacementFilePath, value);
        }

        public string ReplacementFileName => string.IsNullOrWhiteSpace(_replacementFilePath)
            ? "No replacement selected"
            : Path.GetFileName(_replacementFilePath);

        public int ReplacementWidth
        {
            get => _replacementWidth;
            private set => SetProperty(ref _replacementWidth, value);
        }

        public int ReplacementHeight
        {
            get => _replacementHeight;
            private set => SetProperty(ref _replacementHeight, value);
        }

        public string ReplacementDimensionsText => HasReplacementImage && _replacementWidth > 0 && _replacementHeight > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{_replacementWidth}×{_replacementHeight}")
            : "—";

        public byte[]? ReplacementThumbnailPngBytes
        {
            get => _replacementThumbnailPngBytes;
            private set => SetProperty(ref _replacementThumbnailPngBytes, value);
        }

        public bool HasReplacementThumbnail => _replacementThumbnailPngBytes is { Length: > 0 };

        public bool HasReplacementImage => !string.IsNullOrWhiteSpace(_replacementFilePath);

        public bool HasReplacementImageWithoutThumbnail => HasReplacementImage && !HasReplacementThumbnail;

        public bool GenerateMipmaps
        {
            get => _generateMipmaps;
            set => SetProperty(ref _generateMipmaps, value);
        }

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

        public string StatusText
        {
            get => _statusText;
            set => SetProperty(ref _statusText, value ?? string.Empty);
        }

        public string SummaryText
        {
            get => _summaryText;
            private set => SetProperty(ref _summaryText, value);
        }

        public bool CanSave => HasReplacementImage;

        public MaterialEditorDialogOutcome Outcome { get; private set; } = MaterialEditorDialogOutcome.Cancelled;

        public string? ConfirmedReplacementFilePath { get; private set; }

        public AsyncRelayCommand ChooseReplacementImageCommand { get; }

        public RelayCommand ResetAllCommand { get; }

        public RelayCommand QueueCommand { get; }

        public RelayCommand SaveCommand { get; }

        public RelayCommand CancelCommand { get; }

        public void SetOriginalThumbnail(byte[]? thumbnailPngBytes)
        {
            OriginalThumbnailPngBytes = thumbnailPngBytes is { Length: > 0 } ? thumbnailPngBytes : null;
        }

        public void SetReplacementImage(string filePath, int width, int height, byte[]? thumbnailPngBytes)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("Replacement image file path is required.", nameof(filePath));
            }

            _replacementFilePath = filePath.Trim();
            _replacementWidth = Math.Max(0, width);
            _replacementHeight = Math.Max(0, height);
            _replacementThumbnailPngBytes = thumbnailPngBytes is { Length: > 0 } ? thumbnailPngBytes : null;

            NotifyReplacementStateChanged();

            string dimSuffix = _replacementWidth > 0 && _replacementHeight > 0
                ? string.Create(CultureInfo.InvariantCulture, $" ({_replacementWidth}×{_replacementHeight})")
                : string.Empty;
            SummaryText = $"Replacement staged: {ReplacementFileName}{dimSuffix} — original file will not be modified";
            StatusText = $"Staged replacement image '{ReplacementFileName}'{dimSuffix}.";

            LivePreviewChanged?.Invoke();
        }

        public void ClearReplacementImage()
        {
            bool hadReplacement = HasReplacementImage || _replacementThumbnailPngBytes != null;

            _replacementFilePath = null;
            _replacementWidth = 0;
            _replacementHeight = 0;
            _replacementThumbnailPngBytes = null;

            NotifyReplacementStateChanged();

            SummaryText = "No replacement image selected — choose a local image below.";
            StatusText = hadReplacement
                ? "Cleared replacement image."
                : "Ready. Original files are never modified.";

            LivePreviewChanged?.Invoke();
        }

        private void NotifyReplacementStateChanged()
        {
            OnPropertyChanged(nameof(ReplacementFilePath));
            OnPropertyChanged(nameof(ReplacementFileName));
            OnPropertyChanged(nameof(ReplacementWidth));
            OnPropertyChanged(nameof(ReplacementHeight));
            OnPropertyChanged(nameof(ReplacementDimensionsText));
            OnPropertyChanged(nameof(ReplacementThumbnailPngBytes));
            OnPropertyChanged(nameof(HasReplacementThumbnail));
            OnPropertyChanged(nameof(HasReplacementImage));
            OnPropertyChanged(nameof(HasReplacementImageWithoutThumbnail));
            OnPropertyChanged(nameof(CanSave));

            ResetAllCommand.NotifyCanExecuteChanged();
            QueueCommand.NotifyCanExecuteChanged();
            SaveCommand.NotifyCanExecuteChanged();
        }

        private async Task ChooseReplacementImageInteractiveAsync()
        {
            const int replacementThumbnailMaxDimension = 160;

            var picker = PickReplacementImageFileAsync;
            if (picker == null)
            {
                return;
            }

            try
            {
                string? filePath = await picker($"Choose Replacement Image for '{AssetName}'");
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
                    StatusText = $"Could not decode image '{Path.GetFileName(filePath)}'.";
                    if (ShowErrorAsync != null)
                    {
                        await ShowErrorAsync("Choose Replacement Image", $"Could not decode image file:\n\n{filePath}");
                    }
                    return;
                }

                SetReplacementImage(filePath, decoded.Value.Width, decoded.Value.Height, decoded.Value.ThumbnailPng);
            }
            catch (Exception ex)
            {
                StatusText = $"Failed to load replacement image: {ex.Message}";
                if (ShowErrorAsync != null)
                {
                    await ShowErrorAsync("Choose Replacement Image", $"Failed to load replacement image:\n\n{ex.Message}");
                }
            }
        }

        private void QueueAndClose()
        {
            if (!CanSave)
            {
                return;
            }

            ConfirmedReplacementFilePath = _replacementFilePath;
            Outcome = MaterialEditorDialogOutcome.AddToBatchQueue;
            RequestClose?.Invoke(true);
        }

        private void SaveAndClose()
        {
            if (!CanSave)
            {
                return;
            }

            ConfirmedReplacementFilePath = _replacementFilePath;
            Outcome = MaterialEditorDialogOutcome.SaveImmediate;
            RequestClose?.Invoke(true);
        }

        private void CancelAndClose()
        {
            ConfirmedReplacementFilePath = null;
            Outcome = MaterialEditorDialogOutcome.Cancelled;
            RequestClose?.Invoke(false);
        }

        private static Texture2D RequireTexture(Texture2D texture)
        {
            ArgumentNullException.ThrowIfNull(texture);
            return texture;
        }
    }
}
