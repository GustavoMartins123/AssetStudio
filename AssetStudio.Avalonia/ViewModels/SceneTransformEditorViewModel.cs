#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using AssetStudio.Avalonia.Services;
using AssetStudio.Editing;
using NumMatrix4x4 = System.Numerics.Matrix4x4;
using NumQuaternion = System.Numerics.Quaternion;
using NumVector3 = System.Numerics.Vector3;
using UnityQuaternion = AssetStudio.Quaternion;
using UnityVector3 = AssetStudio.Vector3;

namespace AssetStudio.Avalonia.ViewModels
{
    public enum SceneTransformEditorOutcome
    {
        Cancelled,
        SaveImmediate,
        AddToBatchQueue
    }

    public sealed class SceneTransformEditorViewModel : ViewModelBase
    {
        private const float DegToRad = MathF.PI / 180f;
        private const float RadToDeg = 180f / MathF.PI;
        private const float CompareEpsilon = 1e-5f;

        private readonly NumVector3 _initialLocalPosition;
        private readonly NumQuaternion _initialLocalRotation;
        private readonly NumVector3 _initialEulerDegrees;
        private readonly NumVector3 _initialLocalScale;
        private readonly bool _initialIsActive;
        private readonly int _initialLayer;
        private readonly NumMatrix4x4 _parentWorldMatrixLH;

        private float _positionX;
        private float _positionY;
        private float _positionZ;
        private string _positionXText;
        private string _positionYText;
        private string _positionZText;

        private float _rotationX;
        private float _rotationY;
        private float _rotationZ;
        private string _rotationXText;
        private string _rotationYText;
        private string _rotationZText;
        private NumQuaternion _currentLocalRotation;
        private bool _isRotationDirty;

        private float _scaleX;
        private float _scaleY;
        private float _scaleZ;
        private string _scaleXText;
        private string _scaleYText;
        private string _scaleZText;

        private string _globalPositionXText = "0";
        private string _globalPositionYText = "0";
        private string _globalPositionZText = "0";
        private string _globalRotationXText = "0";
        private string _globalRotationYText = "0";
        private string _globalRotationZText = "0";

        private bool _isActive;
        private int _layer;
        private string _layerText;

        private bool _livePreviewEnabled = true;
        private Scene3DGizmoMode _gizmoMode = Scene3DGizmoMode.Translate;
        private Scene3DGizmoSpace _gizmoSpace = Scene3DGizmoSpace.World;
        private int _pendingChangeCount;
        private bool _hasValidationErrors;
        private string _validationSummaryText = string.Empty;
        private string _summaryText = "No pending edits";
        private string _statusText = "Drag the 3D gizmo axes or edit numeric values for live preview.";
        private string _worldPositionReadout = string.Empty;
        private string _secondarySpaceReadout = string.Empty;
        private bool _suppressSync;

        private string? _positionError;
        private string? _rotationError;
        private string? _scaleError;
        private string? _layerError;

        public SceneTransformEditorViewModel(
            string objectName,
            string sourceFileName,
            long gameObjectPathId,
            long transformPathId,
            NumVector3 initialLocalPos,
            NumQuaternion initialLocalRot,
            NumVector3 initialLocalScale,
            bool initialIsActive,
            int initialLayer,
            NumMatrix4x4 parentWorldMatrixLH)
        {
            ObjectName = string.IsNullOrWhiteSpace(objectName) ? "GameObject" : objectName.Trim();
            SourceFileName = (sourceFileName ?? string.Empty).Trim();
            GameObjectPathId = gameObjectPathId;
            TransformPathId = transformPathId;

            _initialLocalPosition = SanitizeVector3(initialLocalPos, NumVector3.Zero);
            _initialLocalRotation = NormalizeQuaternionSafe(initialLocalRot);
            _initialEulerDegrees = QuaternionToEulerDegrees(_initialLocalRotation);
            _initialLocalScale = SanitizeVector3(initialLocalScale, NumVector3.One);
            _initialIsActive = initialIsActive;
            _initialLayer = Math.Clamp(initialLayer, 0, 31);
            _parentWorldMatrixLH = parentWorldMatrixLH;

            _positionX = _initialLocalPosition.X;
            _positionY = _initialLocalPosition.Y;
            _positionZ = _initialLocalPosition.Z;
            _positionXText = FormatFloat(_positionX);
            _positionYText = FormatFloat(_positionY);
            _positionZText = FormatFloat(_positionZ);

            _rotationX = _initialEulerDegrees.X;
            _rotationY = _initialEulerDegrees.Y;
            _rotationZ = _initialEulerDegrees.Z;
            _rotationXText = FormatFloat(_rotationX);
            _rotationYText = FormatFloat(_rotationY);
            _rotationZText = FormatFloat(_rotationZ);
            _currentLocalRotation = _initialLocalRotation;
            _isRotationDirty = false;

            _scaleX = _initialLocalScale.X;
            _scaleY = _initialLocalScale.Y;
            _scaleZ = _initialLocalScale.Z;
            _scaleXText = FormatFloat(_scaleX);
            _scaleYText = FormatFloat(_scaleY);
            _scaleZText = FormatFloat(_scaleZ);

            _isActive = _initialIsActive;
            _layer = _initialLayer;
            _layerText = _layer.ToString(CultureInfo.InvariantCulture);

            ResetPositionCommand = new RelayCommand(
                ResetPosition,
                () => CanEditTransform && (IsPositionModified || !string.IsNullOrEmpty(_positionError)));
            ResetRotationCommand = new RelayCommand(
                ResetRotation,
                () => CanEditTransform && (IsRotationModified || !string.IsNullOrEmpty(_rotationError)));
            ResetScaleCommand = new RelayCommand(
                ResetScale,
                () => CanEditTransform && (IsScaleModified || !string.IsNullOrEmpty(_scaleError)));
            ResetAllCommand = new RelayCommand(
                ResetAll,
                () => PendingChangeCount > 0 || HasValidationErrors);
            SetTranslateModeCommand = new RelayCommand(() => GizmoMode = Scene3DGizmoMode.Translate);
            SetRotateModeCommand = new RelayCommand(() => GizmoMode = Scene3DGizmoMode.Rotate);
            SetScaleModeCommand = new RelayCommand(() => GizmoMode = Scene3DGizmoMode.Scale);
            SetLocalSpaceCommand = new RelayCommand(() => GizmoSpace = Scene3DGizmoSpace.Local);
            SetGlobalSpaceCommand = new RelayCommand(() => GizmoSpace = Scene3DGizmoSpace.World);
            ToggleGizmoSpaceCommand = new RelayCommand(() =>
                GizmoSpace = GizmoSpace == Scene3DGizmoSpace.World ? Scene3DGizmoSpace.Local : Scene3DGizmoSpace.World);
            SaveCommand = new RelayCommand(ExecuteSave, () => CanSave);
            QueueCommand = new RelayCommand(ExecuteQueue, () => CanSave);
            CancelCommand = new RelayCommand(ExecuteCancel);

            SyncGlobalTextsFromLocal();
            RecalculateState(raiseLivePreview: false);
        }

        public event Action? LivePreviewChanged;

        public event Action? GizmoStateChanged;

        public event Action<bool>? RequestClose;

        public string ObjectName { get; }

        public string SourceFileName { get; }

        public long GameObjectPathId { get; }

        public long TransformPathId { get; }

        public bool CanEditTransform => TransformPathId != 0;

        public bool CanEditGameObject => GameObjectPathId != 0;

        public string HeaderTitle => ObjectName;

        public string HeaderSubtitle
        {
            get
            {
                var parts = new List<string>(3);
                if (!string.IsNullOrEmpty(SourceFileName))
                {
                    parts.Add(SourceFileName);
                }
                if (GameObjectPathId != 0)
                {
                    parts.Add(string.Create(CultureInfo.InvariantCulture, $"GO #{GameObjectPathId}"));
                }
                if (TransformPathId != 0)
                {
                    parts.Add(string.Create(CultureInfo.InvariantCulture, $"TR #{TransformPathId}"));
                }
                return parts.Count > 0 ? string.Join(" · ", parts) : "Scene Object";
            }
        }

        public NumMatrix4x4 ParentWorldMatrixLH => _parentWorldMatrixLH;

        public NumVector3 CurrentLocalPosition => new(_positionX, _positionY, _positionZ);

        public NumQuaternion CurrentLocalRotation => _currentLocalRotation;

        public NumVector3 CurrentLocalScale => new(_scaleX, _scaleY, _scaleZ);

        public NumVector3 CurrentGlobalPosition =>
            Scene3DGizmoMath.LocalPositionLHToWorldPositionLH(CurrentLocalPosition, _parentWorldMatrixLH);

        public NumQuaternion CurrentGlobalRotation =>
            Scene3DGizmoMath.LocalRotationLHToWorldRotationLH(_currentLocalRotation, _parentWorldMatrixLH);

        public NumVector3 CurrentGlobalEulerDegrees =>
            QuaternionToEulerDegrees(CurrentGlobalRotation);

        public string ActivePositionXText
        {
            get => IsLocalSpace ? _positionXText : _globalPositionXText;
            set
            {
                if (IsLocalSpace)
                {
                    PositionXText = value;
                }
                else
                {
                    UpdateGlobalPositionText(ref _globalPositionXText, value, axisIndex: 0);
                }
            }
        }

        public string ActivePositionYText
        {
            get => IsLocalSpace ? _positionYText : _globalPositionYText;
            set
            {
                if (IsLocalSpace)
                {
                    PositionYText = value;
                }
                else
                {
                    UpdateGlobalPositionText(ref _globalPositionYText, value, axisIndex: 1);
                }
            }
        }

        public string ActivePositionZText
        {
            get => IsLocalSpace ? _positionZText : _globalPositionZText;
            set
            {
                if (IsLocalSpace)
                {
                    PositionZText = value;
                }
                else
                {
                    UpdateGlobalPositionText(ref _globalPositionZText, value, axisIndex: 2);
                }
            }
        }

        public string ActiveRotationXText
        {
            get => IsLocalSpace ? _rotationXText : _globalRotationXText;
            set
            {
                if (IsLocalSpace)
                {
                    RotationXText = value;
                }
                else
                {
                    UpdateGlobalRotationText(ref _globalRotationXText, value);
                }
            }
        }

        public string ActiveRotationYText
        {
            get => IsLocalSpace ? _rotationYText : _globalRotationYText;
            set
            {
                if (IsLocalSpace)
                {
                    RotationYText = value;
                }
                else
                {
                    UpdateGlobalRotationText(ref _globalRotationYText, value);
                }
            }
        }

        public string ActiveRotationZText
        {
            get => IsLocalSpace ? _rotationZText : _globalRotationZText;
            set
            {
                if (IsLocalSpace)
                {
                    RotationZText = value;
                }
                else
                {
                    UpdateGlobalRotationText(ref _globalRotationZText, value);
                }
            }
        }

        public bool EffectiveLiveIsActive => LivePreviewEnabled ? _isActive : _initialIsActive;

        public float PositionX
        {
            get => _positionX;
            set => UpdatePositionComponent(ref _positionX, ref _positionXText, value, nameof(PositionX), nameof(PositionXText));
        }

        public float PositionY
        {
            get => _positionY;
            set => UpdatePositionComponent(ref _positionY, ref _positionYText, value, nameof(PositionY), nameof(PositionYText));
        }

        public float PositionZ
        {
            get => _positionZ;
            set => UpdatePositionComponent(ref _positionZ, ref _positionZText, value, nameof(PositionZ), nameof(PositionZText));
        }

        public string PositionXText
        {
            get => _positionXText;
            set => UpdatePositionText(ref _positionXText, value, ref _positionX, nameof(PositionXText), nameof(PositionX));
        }

        public string PositionYText
        {
            get => _positionYText;
            set => UpdatePositionText(ref _positionYText, value, ref _positionY, nameof(PositionYText), nameof(PositionY));
        }

        public string PositionZText
        {
            get => _positionZText;
            set => UpdatePositionText(ref _positionZText, value, ref _positionZ, nameof(PositionZText), nameof(PositionZ));
        }

        public float RotationX
        {
            get => _rotationX;
            set => UpdateRotationComponent(ref _rotationX, ref _rotationXText, value, nameof(RotationX), nameof(RotationXText));
        }

        public float RotationY
        {
            get => _rotationY;
            set => UpdateRotationComponent(ref _rotationY, ref _rotationYText, value, nameof(RotationY), nameof(RotationYText));
        }

        public float RotationZ
        {
            get => _rotationZ;
            set => UpdateRotationComponent(ref _rotationZ, ref _rotationZText, value, nameof(RotationZ), nameof(RotationZText));
        }

        public string RotationXText
        {
            get => _rotationXText;
            set => UpdateRotationText(ref _rotationXText, value, ref _rotationX, nameof(RotationXText), nameof(RotationX));
        }

        public string RotationYText
        {
            get => _rotationYText;
            set => UpdateRotationText(ref _rotationYText, value, ref _rotationY, nameof(RotationYText), nameof(RotationY));
        }

        public string RotationZText
        {
            get => _rotationZText;
            set => UpdateRotationText(ref _rotationZText, value, ref _rotationZ, nameof(RotationZText), nameof(RotationZ));
        }

        public float ScaleX
        {
            get => _scaleX;
            set => UpdateScaleComponent(ref _scaleX, ref _scaleXText, value, nameof(ScaleX), nameof(ScaleXText));
        }

        public float ScaleY
        {
            get => _scaleY;
            set => UpdateScaleComponent(ref _scaleY, ref _scaleYText, value, nameof(ScaleY), nameof(ScaleYText));
        }

        public float ScaleZ
        {
            get => _scaleZ;
            set => UpdateScaleComponent(ref _scaleZ, ref _scaleZText, value, nameof(ScaleZ), nameof(ScaleZText));
        }

        public string ScaleXText
        {
            get => _scaleXText;
            set => UpdateScaleText(ref _scaleXText, value, ref _scaleX, nameof(ScaleXText), nameof(ScaleX));
        }

        public string ScaleYText
        {
            get => _scaleYText;
            set => UpdateScaleText(ref _scaleYText, value, ref _scaleY, nameof(ScaleYText), nameof(ScaleY));
        }

        public string ScaleZText
        {
            get => _scaleZText;
            set => UpdateScaleText(ref _scaleZText, value, ref _scaleZ, nameof(ScaleZText), nameof(ScaleZ));
        }

        public bool IsActive
        {
            get => _isActive;
            set
            {
                if (!CanEditGameObject)
                {
                    return;
                }
                if (SetProperty(ref _isActive, value))
                {
                    OnPropertyChanged(nameof(EffectiveLiveIsActive));
                    RecalculateState(raiseLivePreview: true);
                }
            }
        }

        public int Layer
        {
            get => _layer;
            set
            {
                if (!CanEditGameObject)
                {
                    return;
                }
                int clamped = Math.Clamp(value, 0, 31);
                if (_layer == clamped && string.IsNullOrEmpty(_layerError))
                {
                    return;
                }

                _layer = clamped;
                _layerError = null;
                _suppressSync = true;
                try
                {
                    _layerText = clamped.ToString(CultureInfo.InvariantCulture);
                }
                finally
                {
                    _suppressSync = false;
                }

                OnPropertyChanged(nameof(Layer));
                OnPropertyChanged(nameof(LayerText));
                RecalculateState(raiseLivePreview: false);
            }
        }

        public string LayerText
        {
            get => _layerText;
            set
            {
                if (!CanEditGameObject)
                {
                    return;
                }

                string next = value ?? string.Empty;
                if (!SetProperty(ref _layerText, next) || _suppressSync)
                {
                    return;
                }

                if (int.TryParse(next.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
                    && parsed is >= 0 and <= 31)
                {
                    _layer = parsed;
                    _layerError = null;
                    OnPropertyChanged(nameof(Layer));
                }
                else
                {
                    _layerError = "Layer must be an integer between 0 and 31.";
                }

                RecalculateState(raiseLivePreview: false);
            }
        }

        public bool LivePreviewEnabled
        {
            get => _livePreviewEnabled;
            set
            {
                if (SetProperty(ref _livePreviewEnabled, value))
                {
                    OnPropertyChanged(nameof(EffectiveLiveIsActive));
                    LivePreviewChanged?.Invoke();
                }
            }
        }

        public Scene3DGizmoMode GizmoMode
        {
            get => _gizmoMode;
            set
            {
                if (SetProperty(ref _gizmoMode, value))
                {
                    OnPropertyChanged(nameof(IsTranslateMode));
                    OnPropertyChanged(nameof(IsRotateMode));
                    OnPropertyChanged(nameof(IsScaleMode));
                    OnPropertyChanged(nameof(SpaceHintText));
                    GizmoStateChanged?.Invoke();
                }
            }
        }

        public bool IsTranslateMode => _gizmoMode == Scene3DGizmoMode.Translate;
        public bool IsRotateMode => _gizmoMode == Scene3DGizmoMode.Rotate;
        public bool IsScaleMode => _gizmoMode == Scene3DGizmoMode.Scale;

        public Scene3DGizmoSpace GizmoSpace
        {
            get => _gizmoSpace;
            set
            {
                if (SetProperty(ref _gizmoSpace, value))
                {
                    // Refresh Global text mirror cleanly from authoritative Local state without mutating or dirtying anything.
                    SyncGlobalTextsFromLocal();
                    _positionError = null;
                    _rotationError = null;

                    OnPropertyChanged(nameof(IsWorldSpace));
                    OnPropertyChanged(nameof(IsGlobalSpace));
                    OnPropertyChanged(nameof(IsLocalSpace));
                    OnPropertyChanged(nameof(GizmoSpaceLabel));
                    OnPropertyChanged(nameof(GizmoSpaceDisplayName));
                    OnPropertyChanged(nameof(PositionSectionTitle));
                    OnPropertyChanged(nameof(RotationSectionTitle));
                    OnPropertyChanged(nameof(SpaceHintText));
                    NotifyActiveSpaceFieldsChanged();
                    UpdateSpaceReadouts();
                    GizmoStateChanged?.Invoke();
                }
            }
        }

        public bool IsWorldSpace => _gizmoSpace == Scene3DGizmoSpace.World;
        public bool IsGlobalSpace => _gizmoSpace == Scene3DGizmoSpace.World;
        public bool IsLocalSpace => _gizmoSpace == Scene3DGizmoSpace.Local;
        public string GizmoSpaceLabel => _gizmoSpace == Scene3DGizmoSpace.World ? "World" : "Local";
        public string GizmoSpaceDisplayName => _gizmoSpace == Scene3DGizmoSpace.World ? "Global" : "Local";
        public string PositionSectionTitle => IsLocalSpace ? "Local Position" : "Global Position";
        public string RotationSectionTitle => IsLocalSpace ? "Local Rotation (deg)" : "Global Rotation (deg)";
        public string ScaleSectionTitle => "Local Scale";
        public string SpaceHintText => IsScaleMode
            ? "Scale handles always use Local axes · Press X to toggle Local / Global"
            : (IsLocalSpace
                ? "Local space (relative to parent & object pivot) · Press X for Global"
                : "Global world space (scene X, Y, Z axes) · Press X for Local");

        public string WorldPositionReadout
        {
            get => _worldPositionReadout;
            private set => SetProperty(ref _worldPositionReadout, value);
        }

        public string SecondarySpaceReadout
        {
            get => _secondarySpaceReadout;
            private set => SetProperty(ref _secondarySpaceReadout, value);
        }

        public RelayCommand SetTranslateModeCommand { get; }
        public RelayCommand SetRotateModeCommand { get; }
        public RelayCommand SetScaleModeCommand { get; }
        public RelayCommand SetLocalSpaceCommand { get; }
        public RelayCommand SetGlobalSpaceCommand { get; }
        public RelayCommand ToggleGizmoSpaceCommand { get; }

        public void ApplyFromGizmo(NumVector3 localPos, NumQuaternion localRot, NumVector3 localScale)
        {
            if (!CanEditTransform)
            {
                return;
            }

            var safePos = SanitizeVector3(localPos, CurrentLocalPosition);
            var safeRot = NormalizeQuaternionSafe(localRot);
            var safeScale = SanitizeVector3(localScale, CurrentLocalScale);
            var euler = QuaternionToEulerDegrees(safeRot);

            _suppressSync = true;
            try
            {
                _positionX = safePos.X;
                _positionY = safePos.Y;
                _positionZ = safePos.Z;
                _positionXText = FormatFloat(_positionX);
                _positionYText = FormatFloat(_positionY);
                _positionZText = FormatFloat(_positionZ);
                _positionError = null;

                _currentLocalRotation = safeRot;
                _rotationX = euler.X;
                _rotationY = euler.Y;
                _rotationZ = euler.Z;
                _rotationXText = FormatFloat(_rotationX);
                _rotationYText = FormatFloat(_rotationY);
                _rotationZText = FormatFloat(_rotationZ);
                _isRotationDirty = !QuaternionsEquivalent(safeRot, _initialLocalRotation);
                _rotationError = null;

                _scaleX = safeScale.X;
                _scaleY = safeScale.Y;
                _scaleZ = safeScale.Z;
                _scaleXText = FormatFloat(_scaleX);
                _scaleYText = FormatFloat(_scaleY);
                _scaleZText = FormatFloat(_scaleZ);
                _scaleError = null;

                SyncGlobalTextsFromLocal();
            }
            finally
            {
                _suppressSync = false;
            }

            OnPropertyChanged(nameof(PositionX));
            OnPropertyChanged(nameof(PositionY));
            OnPropertyChanged(nameof(PositionZ));
            OnPropertyChanged(nameof(PositionXText));
            OnPropertyChanged(nameof(PositionYText));
            OnPropertyChanged(nameof(PositionZText));
            OnPropertyChanged(nameof(CurrentLocalPosition));
            OnPropertyChanged(nameof(RotationX));
            OnPropertyChanged(nameof(RotationY));
            OnPropertyChanged(nameof(RotationZ));
            OnPropertyChanged(nameof(RotationXText));
            OnPropertyChanged(nameof(RotationYText));
            OnPropertyChanged(nameof(RotationZText));
            OnPropertyChanged(nameof(CurrentLocalRotation));
            OnPropertyChanged(nameof(ScaleX));
            OnPropertyChanged(nameof(ScaleY));
            OnPropertyChanged(nameof(ScaleZ));
            OnPropertyChanged(nameof(ScaleXText));
            OnPropertyChanged(nameof(ScaleYText));
            OnPropertyChanged(nameof(ScaleZText));
            OnPropertyChanged(nameof(CurrentLocalScale));
            NotifyActiveSpaceFieldsChanged();
            RecalculateState(raiseLivePreview: true);
        }

        public int PendingChangeCount
        {
            get => _pendingChangeCount;
            private set => SetProperty(ref _pendingChangeCount, value);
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

        public SceneTransformEditorOutcome Outcome { get; private set; } = SceneTransformEditorOutcome.Cancelled;

        public TransformEditSpec? ConfirmedTransformSpec { get; private set; }

        public GameObjectEditSpec? ConfirmedGameObjectSpec { get; private set; }

        public RelayCommand ResetAllCommand { get; }

        public RelayCommand ResetPositionCommand { get; }

        public RelayCommand ResetRotationCommand { get; }

        public RelayCommand ResetScaleCommand { get; }

        public RelayCommand SaveCommand { get; }

        public RelayCommand QueueCommand { get; }

        public RelayCommand CancelCommand { get; }

        public TransformEditSpec? BuildTransformEditSpec()
        {
            if (!CanEditTransform || HasValidationErrors)
            {
                return null;
            }

            UnityVector3? position = IsPositionModified
                ? new UnityVector3(_positionX, _positionY, _positionZ)
                : null;

            UnityQuaternion? rotation = IsRotationModified
                ? new UnityQuaternion(
                    _currentLocalRotation.X,
                    _currentLocalRotation.Y,
                    _currentLocalRotation.Z,
                    _currentLocalRotation.W)
                : null;

            UnityVector3? scale = IsScaleModified
                ? new UnityVector3(_scaleX, _scaleY, _scaleZ)
                : null;

            if (!position.HasValue && !rotation.HasValue && !scale.HasValue)
            {
                return null;
            }

            return new TransformEditSpec
            {
                LocalPosition = position,
                LocalRotation = rotation,
                LocalScale = scale
            };
        }

        public GameObjectEditSpec? BuildGameObjectEditSpec()
        {
            if (!CanEditGameObject || HasValidationErrors)
            {
                return null;
            }

            bool? isActive = _isActive != _initialIsActive ? _isActive : null;
            int? layer = _layer != _initialLayer ? _layer : null;

            if (!isActive.HasValue && !layer.HasValue)
            {
                return null;
            }

            return new GameObjectEditSpec
            {
                IsActive = isActive,
                Layer = layer
            };
        }

        public NumMatrix4x4 ComputeLiveWorldMatrixRH()
        {
            NumVector3 pos = LivePreviewEnabled ? CurrentLocalPosition : _initialLocalPosition;
            NumQuaternion rot = LivePreviewEnabled ? CurrentLocalRotation : _initialLocalRotation;
            NumVector3 scale = LivePreviewEnabled ? CurrentLocalScale : _initialLocalScale;

            var s = NumMatrix4x4.CreateScale(scale);
            var q = NormalizeQuaternionSafe(rot);
            var r = NumMatrix4x4.CreateFromQuaternion(q);
            var t = NumMatrix4x4.CreateTranslation(pos);
            var worldLH = s * r * t * _parentWorldMatrixLH;
            return Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(worldLH);
        }

        /// <summary>
        /// Converts a Unity quaternion into Euler angles in degrees following Unity's ZXY convention
        /// (intrinsic Z, then X, then Y: q = qY * qX * qZ).
        /// </summary>
        public static NumVector3 QuaternionToEulerDegrees(NumQuaternion q)
        {
            NumQuaternion n = NormalizeQuaternionSafe(q);
            NumMatrix4x4 m = NumMatrix4x4.CreateFromQuaternion(n);

            // For row-vector matrix M = Rz * Rx * Ry:
            // M32 = -sin(x), M31 = cos(x)*sin(y), M33 = cos(x)*cos(y),
            // M12 = sin(z)*cos(x), M22 = cos(z)*cos(x).
            float sinX = Math.Clamp(-m.M32, -1f, 1f);
            float xRad = MathF.Asin(sinX);
            float yRad;
            float zRad;

            if (MathF.Abs(sinX) < 0.999999f)
            {
                yRad = MathF.Atan2(m.M31, m.M33);
                zRad = MathF.Atan2(m.M12, m.M22);
            }
            else
            {
                yRad = MathF.Atan2(-m.M13, m.M11);
                zRad = 0f;
            }

            return new NumVector3(
                NormalizeZero(xRad * RadToDeg),
                NormalizeZero(yRad * RadToDeg),
                NormalizeZero(zRad * RadToDeg));
        }

        /// <summary>
        /// Converts Euler angles in degrees into a normalized Unity quaternion following Unity's
        /// ZXY convention (rotate Z, then X, then Y: q = qY * qX * qZ).
        /// </summary>
        public static NumQuaternion EulerDegreesToQuaternion(NumVector3 eulerDegrees) =>
            EulerDegreesToQuaternion(eulerDegrees.X, eulerDegrees.Y, eulerDegrees.Z);

        public static NumQuaternion EulerDegreesToQuaternion(float xDegrees, float yDegrees, float zDegrees)
        {
            float hx = xDegrees * DegToRad * 0.5f;
            float hy = yDegrees * DegToRad * 0.5f;
            float hz = zDegrees * DegToRad * 0.5f;

            var qX = new NumQuaternion(MathF.Sin(hx), 0f, 0f, MathF.Cos(hx));
            var qY = new NumQuaternion(0f, MathF.Sin(hy), 0f, MathF.Cos(hy));
            var qZ = new NumQuaternion(0f, 0f, MathF.Sin(hz), MathF.Cos(hz));

            return NormalizeQuaternionSafe(qY * qX * qZ);
        }

        private bool IsPositionModified =>
            CanEditTransform && !Vector3NearEqual(CurrentLocalPosition, _initialLocalPosition);

        private bool IsRotationModified =>
            CanEditTransform && _isRotationDirty && !QuaternionsEquivalent(_currentLocalRotation, _initialLocalRotation);

        private bool IsScaleModified =>
            CanEditTransform && !Vector3NearEqual(CurrentLocalScale, _initialLocalScale);

        private bool IsActiveModified => CanEditGameObject && _isActive != _initialIsActive;

        private bool IsLayerModified => CanEditGameObject && _layer != _initialLayer;

        private void UpdatePositionComponent(
            ref float backing,
            ref string textBacking,
            float value,
            string valueProp,
            string textProp)
        {
            if (!CanEditTransform || !float.IsFinite(value))
            {
                return;
            }

            if (FloatBitEqual(backing, value) && string.IsNullOrEmpty(_positionError))
            {
                return;
            }

            backing = value;
            _suppressSync = true;
            try
            {
                textBacking = FormatFloat(value);
                SyncGlobalPositionTextsFromLocal();
                RevalidatePositionTexts();
            }
            finally
            {
                _suppressSync = false;
            }

            OnPropertyChanged(valueProp);
            OnPropertyChanged(textProp);
            OnPropertyChanged(nameof(CurrentLocalPosition));
            NotifyActivePositionFieldsChanged();
            RecalculateState(raiseLivePreview: true);
        }

        private void UpdatePositionText(
            ref string textBacking,
            string? value,
            ref float numBacking,
            string textProp,
            string numProp)
        {
            if (!CanEditTransform)
            {
                return;
            }

            string next = value ?? string.Empty;
            if (!SetProperty(ref textBacking, next, textProp) || _suppressSync)
            {
                return;
            }

            bool valid = TryParseFiniteFloat(next, out float parsed);
            if (valid)
            {
                numBacking = parsed;
                SyncGlobalPositionTextsFromLocal();
                OnPropertyChanged(numProp);
                OnPropertyChanged(nameof(CurrentLocalPosition));
            }

            OnPropertyChanged(nameof(ActivePositionXText));
            OnPropertyChanged(nameof(ActivePositionYText));
            OnPropertyChanged(nameof(ActivePositionZText));
            RevalidatePositionTexts();
            RecalculateState(raiseLivePreview: valid);
        }

        private void UpdateGlobalPositionText(ref string globalTextBacking, string? value, int axisIndex)
        {
            if (!CanEditTransform)
            {
                return;
            }

            string next = value ?? string.Empty;
            if (string.Equals(globalTextBacking, next, StringComparison.Ordinal) || _suppressSync)
            {
                return;
            }

            globalTextBacking = next;
            OnPropertyChanged(axisIndex switch
            {
                0 => nameof(ActivePositionXText),
                1 => nameof(ActivePositionYText),
                _ => nameof(ActivePositionZText)
            });

            bool validX = TryParseFiniteFloat(_globalPositionXText, out float gx);
            bool validY = TryParseFiniteFloat(_globalPositionYText, out float gy);
            bool validZ = TryParseFiniteFloat(_globalPositionZText, out float gz);

            if (!validX)
            {
                _positionError = "Global Position X must be a finite number.";
            }
            else if (!validY)
            {
                _positionError = "Global Position Y must be a finite number.";
            }
            else if (!validZ)
            {
                _positionError = "Global Position Z must be a finite number.";
            }
            else
            {
                _positionError = null;
                var local = Scene3DGizmoMath.WorldPositionLHToLocalPositionLH(
                    new NumVector3(gx, gy, gz),
                    _parentWorldMatrixLH);
                _suppressSync = true;
                try
                {
                    _positionX = local.X;
                    _positionY = local.Y;
                    _positionZ = local.Z;
                    _positionXText = FormatFloat(_positionX);
                    _positionYText = FormatFloat(_positionY);
                    _positionZText = FormatFloat(_positionZ);
                }
                finally
                {
                    _suppressSync = false;
                }

                OnPropertyChanged(nameof(PositionX));
                OnPropertyChanged(nameof(PositionY));
                OnPropertyChanged(nameof(PositionZ));
                OnPropertyChanged(nameof(PositionXText));
                OnPropertyChanged(nameof(PositionYText));
                OnPropertyChanged(nameof(PositionZText));
                OnPropertyChanged(nameof(CurrentLocalPosition));
                OnPropertyChanged(nameof(CurrentGlobalPosition));
            }

            RecalculateState(raiseLivePreview: validX && validY && validZ);
        }

        private void UpdateRotationComponent(
            ref float backing,
            ref string textBacking,
            float value,
            string valueProp,
            string textProp)
        {
            if (!CanEditTransform || !float.IsFinite(value))
            {
                return;
            }

            if (FloatBitEqual(backing, value) && string.IsNullOrEmpty(_rotationError))
            {
                return;
            }

            backing = value;
            _suppressSync = true;
            try
            {
                textBacking = FormatFloat(value);
                RevalidateRotationTexts();
            }
            finally
            {
                _suppressSync = false;
            }

            SyncQuaternionFromEuler();
            SyncGlobalRotationTextsFromLocal();
            OnPropertyChanged(valueProp);
            OnPropertyChanged(textProp);
            OnPropertyChanged(nameof(CurrentLocalRotation));
            NotifyActiveRotationFieldsChanged();
            RecalculateState(raiseLivePreview: true);
        }

        private void UpdateRotationText(
            ref string textBacking,
            string? value,
            ref float numBacking,
            string textProp,
            string numProp)
        {
            if (!CanEditTransform)
            {
                return;
            }

            string next = value ?? string.Empty;
            if (!SetProperty(ref textBacking, next, textProp) || _suppressSync)
            {
                return;
            }

            bool valid = TryParseFiniteFloat(next, out float parsed);
            if (valid)
            {
                numBacking = parsed;
                SyncQuaternionFromEuler();
                SyncGlobalRotationTextsFromLocal();
                OnPropertyChanged(numProp);
                OnPropertyChanged(nameof(CurrentLocalRotation));
            }

            OnPropertyChanged(nameof(ActiveRotationXText));
            OnPropertyChanged(nameof(ActiveRotationYText));
            OnPropertyChanged(nameof(ActiveRotationZText));
            RevalidateRotationTexts();
            RecalculateState(raiseLivePreview: valid);
        }

        private void UpdateGlobalRotationText(ref string globalTextBacking, string? value)
        {
            if (!CanEditTransform)
            {
                return;
            }

            string next = value ?? string.Empty;
            if (string.Equals(globalTextBacking, next, StringComparison.Ordinal) || _suppressSync)
            {
                return;
            }

            globalTextBacking = next;
            OnPropertyChanged(nameof(ActiveRotationXText));
            OnPropertyChanged(nameof(ActiveRotationYText));
            OnPropertyChanged(nameof(ActiveRotationZText));

            bool validX = TryParseFiniteFloat(_globalRotationXText, out float rx);
            bool validY = TryParseFiniteFloat(_globalRotationYText, out float ry);
            bool validZ = TryParseFiniteFloat(_globalRotationZText, out float rz);

            if (!validX)
            {
                _rotationError = "Global Rotation X must be a finite number (degrees).";
            }
            else if (!validY)
            {
                _rotationError = "Global Rotation Y must be a finite number (degrees).";
            }
            else if (!validZ)
            {
                _rotationError = "Global Rotation Z must be a finite number (degrees).";
            }
            else
            {
                _rotationError = null;
                var worldQ = EulerDegreesToQuaternion(rx, ry, rz);
                var localQ = Scene3DGizmoMath.WorldRotationLHToLocalRotationLH(worldQ, _parentWorldMatrixLH);
                var localEuler = QuaternionToEulerDegrees(localQ);

                _suppressSync = true;
                try
                {
                    if (QuaternionsEquivalent(localQ, _initialLocalRotation))
                    {
                        _currentLocalRotation = _initialLocalRotation;
                        _isRotationDirty = false;
                    }
                    else
                    {
                        _currentLocalRotation = localQ;
                        _isRotationDirty = true;
                    }
                    _rotationX = localEuler.X;
                    _rotationY = localEuler.Y;
                    _rotationZ = localEuler.Z;
                    _rotationXText = FormatFloat(_rotationX);
                    _rotationYText = FormatFloat(_rotationY);
                    _rotationZText = FormatFloat(_rotationZ);
                }
                finally
                {
                    _suppressSync = false;
                }

                OnPropertyChanged(nameof(RotationX));
                OnPropertyChanged(nameof(RotationY));
                OnPropertyChanged(nameof(RotationZ));
                OnPropertyChanged(nameof(RotationXText));
                OnPropertyChanged(nameof(RotationYText));
                OnPropertyChanged(nameof(RotationZText));
                OnPropertyChanged(nameof(CurrentLocalRotation));
                OnPropertyChanged(nameof(CurrentGlobalRotation));
                OnPropertyChanged(nameof(CurrentGlobalEulerDegrees));
            }

            RecalculateState(raiseLivePreview: validX && validY && validZ);
        }

        private void SyncGlobalPositionTextsFromLocal()
        {
            var gp = CurrentGlobalPosition;
            _globalPositionXText = FormatFloat(gp.X);
            _globalPositionYText = FormatFloat(gp.Y);
            _globalPositionZText = FormatFloat(gp.Z);
        }

        private void SyncGlobalRotationTextsFromLocal()
        {
            var gr = CurrentGlobalEulerDegrees;
            _globalRotationXText = FormatFloat(gr.X);
            _globalRotationYText = FormatFloat(gr.Y);
            _globalRotationZText = FormatFloat(gr.Z);
        }

        private void SyncGlobalTextsFromLocal()
        {
            SyncGlobalPositionTextsFromLocal();
            SyncGlobalRotationTextsFromLocal();
        }

        private void NotifyActivePositionFieldsChanged()
        {
            OnPropertyChanged(nameof(CurrentGlobalPosition));
            OnPropertyChanged(nameof(ActivePositionXText));
            OnPropertyChanged(nameof(ActivePositionYText));
            OnPropertyChanged(nameof(ActivePositionZText));
        }

        private void NotifyActiveRotationFieldsChanged()
        {
            OnPropertyChanged(nameof(CurrentGlobalRotation));
            OnPropertyChanged(nameof(CurrentGlobalEulerDegrees));
            OnPropertyChanged(nameof(ActiveRotationXText));
            OnPropertyChanged(nameof(ActiveRotationYText));
            OnPropertyChanged(nameof(ActiveRotationZText));
        }

        private void NotifyActiveSpaceFieldsChanged()
        {
            NotifyActivePositionFieldsChanged();
            NotifyActiveRotationFieldsChanged();
        }

        private void UpdateScaleComponent(
            ref float backing,
            ref string textBacking,
            float value,
            string valueProp,
            string textProp)
        {
            if (!CanEditTransform || !float.IsFinite(value))
            {
                return;
            }

            if (FloatBitEqual(backing, value) && string.IsNullOrEmpty(_scaleError))
            {
                return;
            }

            backing = value;
            _suppressSync = true;
            try
            {
                textBacking = FormatFloat(value);
                RevalidateScaleTexts();
            }
            finally
            {
                _suppressSync = false;
            }

            OnPropertyChanged(valueProp);
            OnPropertyChanged(textProp);
            OnPropertyChanged(nameof(CurrentLocalScale));
            RecalculateState(raiseLivePreview: true);
        }

        private void UpdateScaleText(
            ref string textBacking,
            string? value,
            ref float numBacking,
            string textProp,
            string numProp)
        {
            if (!CanEditTransform)
            {
                return;
            }

            string next = value ?? string.Empty;
            if (!SetProperty(ref textBacking, next, textProp) || _suppressSync)
            {
                return;
            }

            bool valid = TryParseFiniteFloat(next, out float parsed);
            if (valid)
            {
                numBacking = parsed;
                OnPropertyChanged(numProp);
                OnPropertyChanged(nameof(CurrentLocalScale));
            }

            RevalidateScaleTexts();
            RecalculateState(raiseLivePreview: valid);
        }

        private void SyncQuaternionFromEuler()
        {
            NumQuaternion candidate = EulerDegreesToQuaternion(_rotationX, _rotationY, _rotationZ);
            if (QuaternionsEquivalent(candidate, _initialLocalRotation))
            {
                _currentLocalRotation = _initialLocalRotation;
                _isRotationDirty = false;
            }
            else
            {
                _currentLocalRotation = candidate;
                _isRotationDirty = true;
            }
        }

        private void RevalidatePositionTexts()
        {
            if (!TryParseFiniteFloat(_positionXText, out _))
            {
                _positionError = "Position X must be a finite number.";
            }
            else if (!TryParseFiniteFloat(_positionYText, out _))
            {
                _positionError = "Position Y must be a finite number.";
            }
            else if (!TryParseFiniteFloat(_positionZText, out _))
            {
                _positionError = "Position Z must be a finite number.";
            }
            else
            {
                _positionError = null;
            }
        }

        private void RevalidateRotationTexts()
        {
            if (!TryParseFiniteFloat(_rotationXText, out _))
            {
                _rotationError = "Rotation X must be a finite number (degrees).";
            }
            else if (!TryParseFiniteFloat(_rotationYText, out _))
            {
                _rotationError = "Rotation Y must be a finite number (degrees).";
            }
            else if (!TryParseFiniteFloat(_rotationZText, out _))
            {
                _rotationError = "Rotation Z must be a finite number (degrees).";
            }
            else
            {
                _rotationError = null;
            }
        }

        private void RevalidateScaleTexts()
        {
            if (!TryParseFiniteFloat(_scaleXText, out _))
            {
                _scaleError = "Scale X must be a finite number.";
            }
            else if (!TryParseFiniteFloat(_scaleYText, out _))
            {
                _scaleError = "Scale Y must be a finite number.";
            }
            else if (!TryParseFiniteFloat(_scaleZText, out _))
            {
                _scaleError = "Scale Z must be a finite number.";
            }
            else
            {
                _scaleError = null;
            }
        }

        private void ResetPosition()
        {
            _suppressSync = true;
            try
            {
                _positionX = _initialLocalPosition.X;
                _positionY = _initialLocalPosition.Y;
                _positionZ = _initialLocalPosition.Z;
                _positionXText = FormatFloat(_positionX);
                _positionYText = FormatFloat(_positionY);
                _positionZText = FormatFloat(_positionZ);
                SyncGlobalPositionTextsFromLocal();
                _positionError = null;
            }
            finally
            {
                _suppressSync = false;
            }

            OnPropertyChanged(nameof(PositionX));
            OnPropertyChanged(nameof(PositionY));
            OnPropertyChanged(nameof(PositionZ));
            OnPropertyChanged(nameof(PositionXText));
            OnPropertyChanged(nameof(PositionYText));
            OnPropertyChanged(nameof(PositionZText));
            OnPropertyChanged(nameof(CurrentLocalPosition));
            NotifyActivePositionFieldsChanged();
            RecalculateState(raiseLivePreview: true);
        }

        private void ResetRotation()
        {
            _suppressSync = true;
            try
            {
                _rotationX = _initialEulerDegrees.X;
                _rotationY = _initialEulerDegrees.Y;
                _rotationZ = _initialEulerDegrees.Z;
                _rotationXText = FormatFloat(_rotationX);
                _rotationYText = FormatFloat(_rotationY);
                _rotationZText = FormatFloat(_rotationZ);
                _currentLocalRotation = _initialLocalRotation;
                _isRotationDirty = false;
                SyncGlobalRotationTextsFromLocal();
                _rotationError = null;
            }
            finally
            {
                _suppressSync = false;
            }

            OnPropertyChanged(nameof(RotationX));
            OnPropertyChanged(nameof(RotationY));
            OnPropertyChanged(nameof(RotationZ));
            OnPropertyChanged(nameof(RotationXText));
            OnPropertyChanged(nameof(RotationYText));
            OnPropertyChanged(nameof(RotationZText));
            OnPropertyChanged(nameof(CurrentLocalRotation));
            NotifyActiveRotationFieldsChanged();
            RecalculateState(raiseLivePreview: true);
        }

        private void ResetScale()
        {
            _suppressSync = true;
            try
            {
                _scaleX = _initialLocalScale.X;
                _scaleY = _initialLocalScale.Y;
                _scaleZ = _initialLocalScale.Z;
                _scaleXText = FormatFloat(_scaleX);
                _scaleYText = FormatFloat(_scaleY);
                _scaleZText = FormatFloat(_scaleZ);
                _scaleError = null;
            }
            finally
            {
                _suppressSync = false;
            }

            OnPropertyChanged(nameof(ScaleX));
            OnPropertyChanged(nameof(ScaleY));
            OnPropertyChanged(nameof(ScaleZ));
            OnPropertyChanged(nameof(ScaleXText));
            OnPropertyChanged(nameof(ScaleYText));
            OnPropertyChanged(nameof(ScaleZText));
            OnPropertyChanged(nameof(CurrentLocalScale));
            RecalculateState(raiseLivePreview: true);
        }

        private void ResetAll()
        {
            _suppressSync = true;
            try
            {
                _positionX = _initialLocalPosition.X;
                _positionY = _initialLocalPosition.Y;
                _positionZ = _initialLocalPosition.Z;
                _positionXText = FormatFloat(_positionX);
                _positionYText = FormatFloat(_positionY);
                _positionZText = FormatFloat(_positionZ);
                _positionError = null;

                _rotationX = _initialEulerDegrees.X;
                _rotationY = _initialEulerDegrees.Y;
                _rotationZ = _initialEulerDegrees.Z;
                _rotationXText = FormatFloat(_rotationX);
                _rotationYText = FormatFloat(_rotationY);
                _rotationZText = FormatFloat(_rotationZ);
                _currentLocalRotation = _initialLocalRotation;
                _isRotationDirty = false;
                _rotationError = null;

                _scaleX = _initialLocalScale.X;
                _scaleY = _initialLocalScale.Y;
                _scaleZ = _initialLocalScale.Z;
                _scaleXText = FormatFloat(_scaleX);
                _scaleYText = FormatFloat(_scaleY);
                _scaleZText = FormatFloat(_scaleZ);
                _scaleError = null;

                _isActive = _initialIsActive;
                _layer = _initialLayer;
                _layerText = _layer.ToString(CultureInfo.InvariantCulture);
                _layerError = null;
                SyncGlobalTextsFromLocal();
            }
            finally
            {
                _suppressSync = false;
            }

            OnPropertyChanged(nameof(PositionX));
            OnPropertyChanged(nameof(PositionY));
            OnPropertyChanged(nameof(PositionZ));
            OnPropertyChanged(nameof(PositionXText));
            OnPropertyChanged(nameof(PositionYText));
            OnPropertyChanged(nameof(PositionZText));
            OnPropertyChanged(nameof(CurrentLocalPosition));
            OnPropertyChanged(nameof(RotationX));
            OnPropertyChanged(nameof(RotationY));
            OnPropertyChanged(nameof(RotationZ));
            OnPropertyChanged(nameof(RotationXText));
            OnPropertyChanged(nameof(RotationYText));
            OnPropertyChanged(nameof(RotationZText));
            OnPropertyChanged(nameof(CurrentLocalRotation));
            OnPropertyChanged(nameof(ScaleX));
            OnPropertyChanged(nameof(ScaleY));
            OnPropertyChanged(nameof(ScaleZ));
            OnPropertyChanged(nameof(ScaleXText));
            OnPropertyChanged(nameof(ScaleYText));
            OnPropertyChanged(nameof(ScaleZText));
            OnPropertyChanged(nameof(CurrentLocalScale));
            NotifyActiveSpaceFieldsChanged();
            OnPropertyChanged(nameof(IsActive));
            OnPropertyChanged(nameof(EffectiveLiveIsActive));
            OnPropertyChanged(nameof(Layer));
            OnPropertyChanged(nameof(LayerText));
            RecalculateState(raiseLivePreview: true);
        }

        private void ExecuteSave()
        {
            if (!CanSave)
            {
                return;
            }

            ConfirmedTransformSpec = BuildTransformEditSpec();
            ConfirmedGameObjectSpec = BuildGameObjectEditSpec();
            Outcome = SceneTransformEditorOutcome.SaveImmediate;
            RequestClose?.Invoke(true);
        }

        private void ExecuteQueue()
        {
            if (!CanSave)
            {
                return;
            }

            ConfirmedTransformSpec = BuildTransformEditSpec();
            ConfirmedGameObjectSpec = BuildGameObjectEditSpec();
            Outcome = SceneTransformEditorOutcome.AddToBatchQueue;
            RequestClose?.Invoke(true);
        }

        private void ExecuteCancel()
        {
            ConfirmedTransformSpec = null;
            ConfirmedGameObjectSpec = null;
            Outcome = SceneTransformEditorOutcome.Cancelled;
            RequestClose?.Invoke(false);
        }

        private void RecalculateState(bool raiseLivePreview)
        {
            var errors = new List<string>(4);
            if (!string.IsNullOrEmpty(_positionError)) errors.Add(_positionError);
            if (!string.IsNullOrEmpty(_rotationError)) errors.Add(_rotationError);
            if (!string.IsNullOrEmpty(_scaleError)) errors.Add(_scaleError);
            if (!string.IsNullOrEmpty(_layerError)) errors.Add(_layerError);

            HasValidationErrors = errors.Count > 0;
            ValidationSummaryText = errors.Count > 0 ? string.Join(" ", errors) : string.Empty;

            var changes = new List<string>(5);
            if (IsPositionModified) changes.Add("Position");
            if (IsRotationModified) changes.Add("Rotation");
            if (IsScaleModified) changes.Add("Scale");
            if (IsActiveModified) changes.Add(_isActive ? "Active=On" : "Active=Off");
            if (IsLayerModified) changes.Add(string.Create(CultureInfo.InvariantCulture, $"Layer={_layer}"));

            PendingChangeCount = changes.Count;
            SummaryText = HasValidationErrors
                ? "Fix validation errors before saving"
                : (changes.Count == 0
                    ? "No pending edits"
                    : string.Create(CultureInfo.InvariantCulture, $"{changes.Count} pending edit(s): {string.Join(", ", changes)}"));

            OnPropertyChanged(nameof(CanSave));
            ResetPositionCommand.NotifyCanExecuteChanged();
            ResetRotationCommand.NotifyCanExecuteChanged();
            ResetScaleCommand.NotifyCanExecuteChanged();
            ResetAllCommand.NotifyCanExecuteChanged();
            SaveCommand.NotifyCanExecuteChanged();
            QueueCommand.NotifyCanExecuteChanged();

            UpdateSpaceReadouts();

            if (raiseLivePreview && !HasValidationErrors)
            {
                LivePreviewChanged?.Invoke();
            }
        }

        private void UpdateSpaceReadouts()
        {
            var wp = CurrentGlobalPosition;
            var wr = CurrentGlobalEulerDegrees;
            WorldPositionReadout = string.Create(
                CultureInfo.InvariantCulture,
                $"World: {FormatFloat(wp.X)}, {FormatFloat(wp.Y)}, {FormatFloat(wp.Z)}");

            SecondarySpaceReadout = IsLocalSpace
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"Global: Pos ({FormatFloat(wp.X)}, {FormatFloat(wp.Y)}, {FormatFloat(wp.Z)}) · Rot ({FormatFloat(wr.X)}°, {FormatFloat(wr.Y)}°, {FormatFloat(wr.Z)}°)")
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"Local: Pos ({FormatFloat(_positionX)}, {FormatFloat(_positionY)}, {FormatFloat(_positionZ)}) · Rot ({FormatFloat(_rotationX)}°, {FormatFloat(_rotationY)}°, {FormatFloat(_rotationZ)}°)");
        }

        private static bool TryParseFiniteFloat(string? text, out float value)
        {
            if (!string.IsNullOrWhiteSpace(text))
            {
                var normalized = text.Trim();
                // Support locale decimal comma (e.g. "1,5") seamlessly alongside invariant dot ("1.5")
                if (normalized.Contains(',') && !normalized.Contains('.'))
                {
                    normalized = normalized.Replace(',', '.');
                }
                if (float.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                    && float.IsFinite(value))
                {
                    return true;
                }
            }

            value = 0f;
            return false;
        }

        private static NumVector3 SanitizeVector3(NumVector3 v, NumVector3 fallback) => new(
            float.IsFinite(v.X) ? v.X : fallback.X,
            float.IsFinite(v.Y) ? v.Y : fallback.Y,
            float.IsFinite(v.Z) ? v.Z : fallback.Z);

        private static NumQuaternion NormalizeQuaternionSafe(NumQuaternion q)
        {
            if (!float.IsFinite(q.X) || !float.IsFinite(q.Y) || !float.IsFinite(q.Z) || !float.IsFinite(q.W))
            {
                return NumQuaternion.Identity;
            }

            float lenSq = q.LengthSquared();
            if (lenSq < 1e-12f)
            {
                return NumQuaternion.Identity;
            }

            return NumQuaternion.Normalize(q);
        }

        private static bool QuaternionsEquivalent(NumQuaternion a, NumQuaternion b) =>
            MathF.Abs(NumQuaternion.Dot(NormalizeQuaternionSafe(a), NormalizeQuaternionSafe(b))) >= 1f - CompareEpsilon;

        private static bool Vector3NearEqual(NumVector3 a, NumVector3 b) =>
            MathF.Abs(a.X - b.X) <= CompareEpsilon
            && MathF.Abs(a.Y - b.Y) <= CompareEpsilon
            && MathF.Abs(a.Z - b.Z) <= CompareEpsilon;

        private static bool FloatBitEqual(float a, float b) =>
            BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);

        private static float NormalizeZero(float v) => MathF.Abs(v) < 1e-5f ? 0f : v;

        private static string FormatFloat(float value) =>
            NormalizeZero(value).ToString("0.####", CultureInfo.InvariantCulture);
    }
}
