using System;
using System.Collections.Generic;
using System.IO;
using BitOperations = System.Numerics.BitOperations;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using Mat4 = System.Numerics.Matrix4x4;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        // Cached DiffusionProfile tables (16 slots for ShaderVariablesGlobal CB patching + deferred cb1)
        private readonly Vec4[] _hdrpDpShapeParams = new Vec4[HdrpRenderPipelineProvider.MaxDiffusionProfiles];
        private readonly Vec4[] _hdrpDpTransmissionTints = new Vec4[HdrpRenderPipelineProvider.MaxDiffusionProfiles];
        private readonly Vec4[] _hdrpDpWorldScales = new Vec4[HdrpRenderPipelineProvider.MaxDiffusionProfiles];
        private readonly Vec4[] _hdrpDpDualLobe = new Vec4[HdrpRenderPipelineProvider.MaxDiffusionProfiles];
        private readonly Vec4[] _hdrpDpBorders = new Vec4[HdrpRenderPipelineProvider.MaxDiffusionProfiles];
        private readonly uint[] _hdrpDpHashTable = new uint[HdrpRenderPipelineProvider.MaxDiffusionProfiles];
        private readonly Vec4[] _hdrpDpCbScratch = new Vec4[HdrpDeferredLighting.DiffusionProfileConstantVectorCount];
        private int _hdrpDpCount = 1;
        private uint _hdrpDpTexturingModeFlags;
        private uint _hdrpDpTransmissionFlags;
        private IReadOnlyList<Scene3DHdrpDiffusionProfile>? _hdrpDpCachedSource;
        private bool _hdrpDpInitialized;
        private GpuBufferHandle _hdrpDiffusionProfilesCb;

        private void UpdateHdrpDiffusionProfiles(
            IReadOnlyList<Scene3DHdrpDiffusionProfile>? profiles,
            SceneFrameContext frameCtx)
        {
            if (!_hdrpDpInitialized || !ReferenceEquals(_hdrpDpCachedSource, profiles))
            {
                _hdrpDpCount = HdrpRenderPipelineProvider.PackDiffusionProfiles(
                    profiles,
                    _hdrpDpShapeParams,
                    _hdrpDpTransmissionTints,
                    _hdrpDpWorldScales,
                    _hdrpDpDualLobe,
                    _hdrpDpHashTable,
                    out _hdrpDpTexturingModeFlags,
                    out _hdrpDpTransmissionFlags);
                HdrpRenderPipelineProvider.PackDiffusionProfileBorders(profiles, _hdrpDpBorders);
                _hdrpDpCachedSource = profiles;
                _hdrpLitProfileVersion++;
                _hdrpDpInitialized = true;

                _hdrpDpShapeParams.CopyTo(_hdrpDpCbScratch, 0);
                _hdrpDpTransmissionTints.CopyTo(_hdrpDpCbScratch, 16);
                _hdrpDpWorldScales.CopyTo(_hdrpDpCbScratch, 32);
                _hdrpDpDualLobe.CopyTo(_hdrpDpCbScratch, 48);
                _hdrpDpBorders.CopyTo(_hdrpDpCbScratch, 64);
                if (!_hdrpDiffusionProfilesCb.IsValid)
                {
                    _hdrpDiffusionProfilesCb = _device.CreateBuffer<Vec4>(_hdrpDpCbScratch, PreviewBufferKind.Constant, mutable: true);
                }
                else
                {
                    _device.UpdateBuffer<Vec4>(_hdrpDiffusionProfilesCb, _hdrpDpCbScratch);
                }
            }

            frameCtx.HdrpDpShapeParams = _hdrpDpShapeParams;
            frameCtx.HdrpDpTransmissionTints = _hdrpDpTransmissionTints;
            frameCtx.HdrpDpWorldScales = _hdrpDpWorldScales;
            frameCtx.HdrpDpDualLobe = _hdrpDpDualLobe;
            frameCtx.HdrpDpHashTable = _hdrpDpHashTable;
            frameCtx.HdrpDpCount = (uint)_hdrpDpCount;
            frameCtx.HdrpDpTexturingModeFlags = _hdrpDpTexturingModeFlags;
            frameCtx.HdrpDpTransmissionFlags = _hdrpDpTransmissionFlags;
        }
    }
}
