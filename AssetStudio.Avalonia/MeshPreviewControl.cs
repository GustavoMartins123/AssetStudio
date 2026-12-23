using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Media;
using Avalonia.OpenGL.Controls;
using AssetStudio.Avalonia.Services;

namespace AssetStudio.Avalonia
{
    using Vector2 = OpenTK.Mathematics.Vector2;
    using Vector3 = OpenTK.Mathematics.Vector3;
    using Vector4 = OpenTK.Mathematics.Vector4;
    using Matrix4 = OpenTK.Mathematics.Matrix4;

    public enum MeshPreviewViewPreset
    {
        Auto,
        Front,
        Back,
        Left,
        Right,
        Top
    }

    public partial class MeshPreviewControl : OpenGlControlBase
    {
        // Skeleton & avatar state
        private int vaoSkeleton;
        private int vboSkeleton;
        private int boneLinesVertexCount;
        private int jointPointsVertexCount;
        private bool isAvatarMode;
        private Vector3[]? pendingSkeletonVertices;
        private readonly object skeletonLock = new object();
        private bool isAnimPlaying;
        private bool animPausedByHiddenTab;
        private int vboPosition;
        private int vboNormal;
        private Vector3[][]? animatedMeshVertices;
        private Vector3[][]? animatedMeshNormals;
        private Vector3[]? pendingMeshVertices;
        private Vector3[]? pendingMeshNormals;
        private readonly Vector3[]?[] dynamicSkinVerticesBuffers = new Vector3[]?[2];
        private readonly Vector3[]?[] dynamicSkinNormalsBuffers = new Vector3[]?[2];
        private int dynamicSkinBufferIndex;
        private Vector3[]?[]? dynamicCompositeMorphPosScratch;
        private Vector3[]?[]? dynamicCompositeMorphNormScratch;
        private Vector3[]? dynamicSingleMorphPosScratch;
        private Vector3[]? dynamicSingleMorphNormScratch;
        private readonly object meshLock = new object();
        private float previewMeshDensityPercent = PreviewMeshSimplifier.DefaultDensityPercent;
        private Mesh? avatarReferenceMeshSource;
        private Vector3[]? avatarReferenceSourceVertices;
        private Vector3[]? avatarReferenceSourceNormals;
        private int[]? avatarReferenceSourceVertexIndices;
        private List<uint>? avatarReferenceSourceIndices;
        private Vector3 avatarReferenceMin;
        private Vector3 avatarReferenceMax;
        private Matrix4[][]? avatarReferenceBoneMatrices;
        private int[]? avatarReferenceParentIndices;
        private Services.Scene3DBlendShapes? avatarReferenceBlendShapes;
        private IReadOnlyList<PreparedAvatarPartRuntime>? avatarCompositeParts;
        private Matrix4[]? avatarStaticSkeletonWorldMatrices;

        // Animation playback state
        private readonly FrameTimelineClock animClock = new();
        private Vector3[][]? animationFrames;
        private int[]? animParentIndices;
        private int animCurrentFrame;
        private int animBoneLinesPerFrame;
        private int animJointPointsPerFrame;
        private float animFps = 30f;
        private bool animLooping = true;
        private double animPlaybackSpeed = 1.0;
        private int materialShaderFrameCount;
        private global::Avalonia.Threading.DispatcherTimer? animTimer;

        // VBO / VAO state
        private int vao;
        private int vaoWireframe;
        private int normalRebindVao;
        private bool normalRebindForcedKeepTextures;
        private Vector3[]? vaoVertexDataRef;
        private int[]? vaoIndiceDataRef;
        private Vector4[]? vaoColorDataRef;
        private Vector2[]? vaoUvDataRef;
        private Vector3[]? vboNormalDataRef;
        private readonly List<int> vbos = new List<int>();

        // Mesh geometry buffers
        private Vector3[]? vertexData;
        private Vector3[]? normalData;
        private Vector3[]? normal2Data;
        private Vector4[]? colorData;
        private Vector2[]? uvData;
        private int[]? indiceData;

        // Matrices & camera framing state
        private Matrix4 modelMatrixData = Matrix4.Identity;
        private Matrix4 viewMatrixData = CreateUnityAutoViewMatrix();
        private Matrix4 projMatrixData = Matrix4.Identity;
        private Matrix4 initialViewMatrix = CreateUnityAutoViewMatrix();
        private Matrix4 initialModelMatrix = Matrix4.Identity;
        private Matrix4 automaticViewMatrix = CreateUnityAutoViewMatrix();
        private MeshPreviewViewPreset viewPreset = MeshPreviewViewPreset.Auto;
        private float assetCameraFovDegrees = 50f;
        private volatile bool _suspendedForHiddenTab;
        private float boneScale = 1.0f;
        private Vector3[]? staticBonePositions;
        private int[]? staticParentIndices;

        // Mode flags & material state
        private int wireFrameMode;
        private int shadeMode;
        private int normalMode;
        private bool showMesh = true;
        private bool useTextures = true;
        private bool showSkeleton = true;
        private bool skeletonXRay = true;
        private bool previewMaterialMode;
        private int previewTextureId;
        private Vector4[]? materialTintOverrides;
        private bool keepExistingTextures;

        // Thread-safe texture loading state
        private readonly object textureLock = new object();
        private byte[]? pendingTextureData;
        private int pendingTextureWidth;
        private int pendingTextureHeight;
        private bool pendingTextureIsBgra;
        private bool hasPendingTexture;
        private List<byte[]?>? pendingSubMeshTextures;
        private List<int>? pendingSubMeshTexWidths;
        private List<int>? pendingSubMeshTexHeights;
        private int[]? pendingSubMeshTextureMap;
        private bool hasPendingSubMeshTextures;
        private int[]? previewTextureIds;
        private int[]? previewSubMeshTextureMap;

        // Source mesh & mesh-group references for density rebuilds
        private Mesh? meshPreviewSource;
        private Vector2[]? meshPreviewSourceUvs;
        private List<byte[]?>? meshPreviewSourceSubMeshTextures;
        private List<int>? meshPreviewSourceSubMeshTexWidths;
        private List<int>? meshPreviewSourceSubMeshTexHeights;
        private int[]? meshPreviewSourceSubMeshTextureMap;
        private IReadOnlyList<Mesh>? meshGroupPreviewSources;
        private IReadOnlyList<Vector2[]?>? meshGroupPreviewSourceUvs;
        private IReadOnlyList<float[]?>? meshGroupPreviewSourceTransforms;
        private List<byte[]?>? meshGroupPreviewSourceSubMeshTextures;
        private List<int>? meshGroupPreviewSourceSubMeshTexWidths;
        private List<int>? meshGroupPreviewSourceSubMeshTexHeights;
        private int[]? meshGroupPreviewSourceSubMeshTextureMap;
        private int[]? previewSubMeshIndexCounts;
        private int meshLoadCounter;

        // Viewport / OpenGL profile state
        private double lastWidth;
        private double lastHeight;
        private bool isGles;

        public event Action<string>? GpuErrorOccurred;
        public event Action<int, int>? AnimationFrameChanged;
        public event Action<bool>? AnimationPlaybackStateChanged;
        public event Action? DisplayOptionsChanged;
        internal event Action<bool>? MeshGeometryLoaded;

        internal Func<Mesh, float, MeshPreviewGeometryCache?>? LoadMeshPreviewGeometryCache { get; set; }
        internal Action<Mesh, float, MeshPreviewGeometryCache>? SaveMeshPreviewGeometryCache { get; set; }

        public MeshPreviewControl()
        {
            ClipToBounds = true;
            Focusable = true;
            LostFocus += (_, _) =>
            {
                ReleaseWalkMouseLookLock(pauseHover: false);
                StopSceneFlyTimer();
            };
        }

        public bool IsScene3DMode => isScene3DMode;

        public bool IsSuspendedForHiddenTab => _suspendedForHiddenTab;

        public int FocusedSubMeshIndex => isUnifiedAssetPreviewMode ? scene3DSelectedItemIndex : -1;

        public float BoneScale
        {
            get => boneScale;
            set
            {
                boneScale = value;
                UpdateSkeletonVertices();
                RequestNextFrameRendering();
            }
        }

        public float PreviewMeshDensityPercent
        {
            get => previewMeshDensityPercent;
            set
            {
                var clamped = Math.Clamp(value, PreviewMeshSimplifier.MinDensityPercent, PreviewMeshSimplifier.MaxDensityPercent);
                if (Math.Abs(previewMeshDensityPercent - clamped) < 0.01f)
                {
                    return;
                }

                previewMeshDensityPercent = clamped;
                RebuildPreviewMeshGeometry();
            }
        }

        public float AvatarReferenceMeshDensityPercent
        {
            get => PreviewMeshDensityPercent;
            set => PreviewMeshDensityPercent = value;
        }

        public int WireframeMode
        {
            get => wireFrameMode;
            set
            {
                wireFrameMode = value % 3;
                RequestNextFrameRendering();
            }
        }

        public int ShadeMode
        {
            get => shadeMode;
            set
            {
                shadeMode = value;
                RequestNextFrameRendering();
            }
        }

        public int NormalMode
        {
            get => normalMode;
            set
            {
                if (normalMode == value)
                {
                    return;
                }

                normalMode = value;
                if (vao != 0)
                {
                    normalRebindVao = vao;
                    if (!keepExistingTextures)
                    {
                        keepExistingTextures = true;
                        normalRebindForcedKeepTextures = true;
                    }
                    vao = 0;
                }
                RequestNextFrameRendering();
            }
        }

        public bool ShowMesh
        {
            get => showMesh;
            set
            {
                if (showMesh == value)
                {
                    return;
                }

                showMesh = value;
                RequestNextFrameRendering();
            }
        }

        public bool UseTextures
        {
            get => useTextures;
            set
            {
                if (useTextures == value)
                {
                    return;
                }

                useTextures = value;
                RequestNextFrameRendering();
            }
        }

        public bool ShowSkeleton
        {
            get => showSkeleton;
            set
            {
                if (showSkeleton == value)
                {
                    return;
                }

                showSkeleton = value;
                RequestNextFrameRendering();
            }
        }

        public bool SkeletonXRay
        {
            get => skeletonXRay;
            set
            {
                if (skeletonXRay == value)
                {
                    return;
                }

                skeletonXRay = value;
                RequestNextFrameRendering();
            }
        }

        public bool HasLoadedTextures => uvData != null && HasPreviewTexture();

        public bool IsPlaying => isAnimPlaying;
        public int AnimCurrentFrame => animCurrentFrame;
        public int AnimTotalFrames => animationFrames?.Length ?? materialShaderFrameCount;
        public float AnimFps => animFps;
        public double AnimCurrentTimeSeconds => animClock.CurrentTimeSeconds;
        public double AnimDurationSeconds => animClock.DurationSeconds;

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));
        }

        private void RebuildPreviewMeshGeometry()
        {
            if (isAvatarMode)
            {
                RebuildAvatarReferenceMeshPreview();
                return;
            }

            if (meshPreviewSource != null)
            {
                SetMesh(
                    meshPreviewSource,
                    meshPreviewSourceUvs,
                    meshPreviewSourceSubMeshTextures,
                    meshPreviewSourceSubMeshTexWidths,
                    meshPreviewSourceSubMeshTexHeights,
                    resetMaterialOverrides: false,
                    subMeshTextureMap: meshPreviewSourceSubMeshTextureMap);
            }
            else if (meshGroupPreviewSources != null && meshGroupPreviewSources.Count > 0)
            {
                SetMeshGroup(
                    meshGroupPreviewSources,
                    meshGroupPreviewSourceUvs,
                    meshGroupPreviewSourceTransforms,
                    meshGroupPreviewSourceSubMeshTextures,
                    meshGroupPreviewSourceSubMeshTexWidths,
                    meshGroupPreviewSourceSubMeshTexHeights,
                    resetMaterialOverrides: false,
                    subMeshTextureMap: meshGroupPreviewSourceSubMeshTextureMap);
            }
        }

        private void ClearMeshPreviewSource()
        {
            meshPreviewSource = null;
            meshPreviewSourceUvs = null;
            meshPreviewSourceSubMeshTextures = null;
            meshPreviewSourceSubMeshTexWidths = null;
            meshPreviewSourceSubMeshTexHeights = null;
            meshPreviewSourceSubMeshTextureMap = null;
            meshGroupPreviewSources = null;
            meshGroupPreviewSourceUvs = null;
            meshGroupPreviewSourceTransforms = null;
            meshGroupPreviewSourceSubMeshTextures = null;
            meshGroupPreviewSourceSubMeshTexWidths = null;
            meshGroupPreviewSourceSubMeshTexHeights = null;
            meshGroupPreviewSourceSubMeshTextureMap = null;
            previewSubMeshIndexCounts = null;
            keepExistingTextures = false;
            normalRebindForcedKeepTextures = false;
            ClearPendingTextureUploads();
        }
    }
}
