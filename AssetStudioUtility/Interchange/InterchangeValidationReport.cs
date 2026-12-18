using System;
using System.Collections.Generic;

namespace AssetStudio.Interchange
{
    public enum InterchangeLossSeverity
    {
        Info = 0,
        Warning = 1,
        Loss = 2
    }

    public enum InterchangeLossCategory
    {
        ShaderProperty = 0,
        UvChannel = 1,
        VertexAttribute = 2,
        Material = 3,
        Animation = 4,
        Skinning = 5,
        BlendShape = 6,
        Hierarchy = 7,
        CameraOrLight = 8,
        CoordinateConvention = 9,
        FormatLimit = 10
    }

    public sealed class InterchangeLossEntry
    {
        public InterchangeLossCategory Category { get; init; }
        public InterchangeLossSeverity Severity { get; init; }
        public string Subject { get; init; } = string.Empty;
        public string Message { get; init; } = string.Empty;
        public string? FormatLimit { get; init; }
    }

    public sealed class InterchangeAssetSummary
    {
        public int FrameCount { get; init; }
        public int MeshCount { get; init; }
        public int SubmeshCount { get; init; }
        public int VertexCount { get; init; }
        public int TriangleCount { get; init; }
        public int MaxUvChannels { get; init; }
        public bool HasNormals { get; init; }
        public bool HasTangents { get; init; }
        public bool HasVertexColors { get; init; }
        public int MaterialCount { get; init; }
        public int TextureCount { get; init; }
        public int SkinCount { get; init; }
        public int BoneCount { get; init; }
        public int BlendShapeCount { get; init; }
        public int BlendShapeChannelCount { get; init; }
        public int AnimationClipCount { get; init; }
        public int CameraCount { get; init; }
        public int LightCount { get; init; }
    }

    public sealed class FbxValidationResult
    {
        public bool IsValid => Errors.Count == 0;
        public List<string> Errors { get; } = new();
        public List<string> Warnings { get; } = new();
        public bool IsBinary { get; internal set; }
        public int Version { get; internal set; }
        public int NodeCount { get; internal set; }
        public int ModelCount { get; internal set; }
        public int GeometryCount { get; internal set; }
        public int MaterialCount { get; internal set; }
        public int TextureCount { get; internal set; }
        public int SkinCount { get; internal set; }
        public int ClusterCount { get; internal set; }
        public int BlendShapeCount { get; internal set; }
        public int BlendShapeChannelCount { get; internal set; }
        public int AnimStackCount { get; internal set; }
        public int AnimLayerCount { get; internal set; }
        public int AnimCurveNodeCount { get; internal set; }
        public int AnimCurveCount { get; internal set; }
        public int UvLayerCount { get; internal set; }
        public int NormalLayerCount { get; internal set; }
        public int TangentLayerCount { get; internal set; }
        public int BinormalLayerCount { get; internal set; }
        public int ColorLayerCount { get; internal set; }
        public int ConnectionCount { get; internal set; }
        public int UpAxis { get; internal set; } = -1;
        public int UpAxisSign { get; internal set; }
        public double UnitScaleFactor { get; internal set; }
        public bool HasBindPose { get; internal set; }
        public bool HasTakes { get; internal set; }
        public bool HasFooter { get; internal set; }
    }

    public sealed class InterchangeExportReport
    {
        public string ProfileName { get; init; } = string.Empty;
        public ModelExportFormat Format { get; init; }
        public string OutputPath { get; init; } = string.Empty;
        public long OutputBytes { get; init; }
        public string Sha256Hex { get; init; } = string.Empty;
        public ExportCoordinateConvention CoordinateConvention { get; init; } = ExportCoordinateConvention.GltfRightHandedYUpMeters;
        public InterchangeAssetSummary SourceSummary { get; init; } = new();
        public InterchangeAssetSummary ExportedSummary { get; init; } = new();
        public IReadOnlyList<InterchangeLossEntry> Losses { get; init; } = Array.Empty<InterchangeLossEntry>();
        public GltfExportStatistics? GltfStats { get; init; }
        public GltfValidationResult? GltfValidation { get; init; }
        public FbxValidationResult? FbxValidation { get; init; }
        public UsdValidationResult? UsdValidation { get; init; }
        public UsdCapabilityAssessment? UsdAssessment { get; init; }

        public bool IsValid =>
            (GltfValidation == null || GltfValidation.IsValid)
            && (FbxValidation == null || FbxValidation.IsValid)
            && (UsdValidation == null || UsdValidation.IsValid);

        public bool HasFormatLosses
        {
            get
            {
                for (int i = 0; i < Losses.Count; i++)
                {
                    if (Losses[i].Severity == InterchangeLossSeverity.Loss)
                    {
                        return true;
                    }
                }
                return false;
            }
        }
    }
}
