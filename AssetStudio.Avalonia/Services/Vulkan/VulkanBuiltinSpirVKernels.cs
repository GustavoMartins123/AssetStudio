using System;
using AssetStudio.Avalonia.Services.SpirV;

namespace AssetStudio.Avalonia.Services.Vulkan;

/// <summary>
/// Hand-authored standalone SPIR-V compute kernels used by Vulkan GPU-driven rendering passes.
/// </summary>
internal static class VulkanBuiltinSpirVKernels
{
    internal const VulkanShaderOrigin Origin = VulkanShaderOrigin.EngineSpirV;

    /// <summary>
    /// Builds the SPIR-V 1.0 compute shader (<c>LocalSize(64, 1, 1)</c>) that compacts GPU-culled
    /// indirect draw commands:
    /// Set 0 Binding 0 (UBO): <c>uint params[8] = { startDraw, drawCount, expectedVisState, outBaseCmdOffset, counterWordOffset, compactMode, pad0, pad1 }</c>;
    /// Set 0 Binding 1 (SSBO, NonWritable): <c>uint templateCmds[]</c> (5 uints per <c>VkDrawIndexedIndirectCommand</c>);
    /// Set 0 Binding 2 (SSBO, NonWritable): <c>uint visState[]</c>;
    /// Set 0 Binding 3 (SSBO): <c>uint outCmds[]</c>;
    /// Set 0 Binding 4 (SSBO): <c>uint drawCounts[]</c>.
    /// </summary>
    internal static byte[] BuildCompactVisibleIndirectDrawsSpirV() =>
        BuildCompactVisibleIndirectDrawsSpirVCore(usePushConstants: false);

    /// <summary>
    /// Builds the SPIR-V 1.0 compute shader (<c>LocalSize(64, 1, 1)</c>) that compacts GPU-culled
    /// indirect draw commands using a 32-byte push constant block:
    /// PushConstant offset 0 (32 B): <c>uint params[8] = { startDraw, drawCount, expectedVisState, outBaseCmdOffset, counterWordOffset, compactMode, pad0, pad1 }</c>;
    /// Set 0 Binding 0 (SSBO, NonWritable): <c>uint templateCmds[]</c>;
    /// Set 0 Binding 1 (SSBO, NonWritable): <c>uint visState[]</c>;
    /// Set 0 Binding 2 (SSBO): <c>uint outCmds[]</c>;
    /// Set 0 Binding 3 (SSBO): <c>uint drawCounts[]</c>.
    /// </summary>
    internal static byte[] BuildCompactVisibleIndirectDrawsPushConstantSpirV() =>
        BuildCompactVisibleIndirectDrawsSpirVCore(usePushConstants: true);

    private static byte[] BuildCompactVisibleIndirectDrawsSpirVCore(bool usePushConstants)
    {
        var builder = new SpirVModuleBuilder(SpirVConstants.Version10);
        var typ = builder.Types;
        var fn = builder.FunctionBody;

        builder.AddCapability(SpirVCapability.Shader);
        builder.EmitMemoryModel(SpirVAddressingModel.Logical, SpirVMemoryModel.Glsl450);

        uint tVoid = builder.GetVoidType();
        uint tFn = builder.AllocId();
        SpirVModuleBuilder.Emit(typ, SpirVOp.TypeFunction, tFn, tVoid);
        uint tBool = builder.GetBoolType();
        uint tUint = builder.GetUintType();
        uint tUvec3 = builder.GetVectorType(tUint, 3u);
        uint tUvec4 = builder.GetVectorType(tUint, 4u);

        uint cInt0 = builder.ConstS32(0);
        uint cInt1 = builder.ConstS32(1);
        uint cUint0 = builder.ConstU32(0u);
        uint cUint1 = builder.ConstU32(1u);
        uint cUint2 = builder.ConstU32(2u);
        uint cUint3 = builder.ConstU32(3u);
        uint cUint4 = builder.ConstU32(4u);
        uint cUint5 = builder.ConstU32(5u);

        uint paramStorageClass = usePushConstants ? SpirVStorageClass.PushConstant : SpirVStorageClass.Uniform;
        uint ssboStorageClass = SpirVStorageClass.Uniform;
        uint ssboBlockDecoration = SpirVDecoration.BufferBlock;

        uint tPtrInUvec3 = builder.GetPointerType(SpirVStorageClass.Input, tUvec3);
        uint tPtrParamUvec4 = builder.GetPointerType(paramStorageClass, tUvec4);
        uint tPtrSsboUint = builder.GetPointerType(ssboStorageClass, tUint);

        uint vGlobalId = builder.AllocId();
        SpirVModuleBuilder.Emit(typ, SpirVOp.Variable, tPtrInUvec3, vGlobalId, SpirVStorageClass.Input);
        builder.Decorate(vGlobalId, SpirVDecoration.BuiltIn, SpirVBuiltIn.GlobalInvocationId);

        // Params block: struct { uvec4 p0; uvec4 p1; } (32 bytes)
        uint tParams = builder.AllocId();
        SpirVModuleBuilder.Emit(typ, SpirVOp.TypeStruct, tParams, tUvec4, tUvec4);
        builder.Decorate(tParams, SpirVDecoration.Block);
        builder.MemberDecorate(tParams, 0u, SpirVDecoration.Offset, 0u);
        builder.MemberDecorate(tParams, 1u, SpirVDecoration.Offset, 16u);
        uint tPtrParams = builder.GetPointerType(paramStorageClass, tParams);
        uint vParams = builder.AllocId();
        SpirVModuleBuilder.Emit(typ, SpirVOp.Variable, tPtrParams, vParams, paramStorageClass);
        builder.EmitName(vParams, usePushConstants ? "pc_compact_params" : "ubo_compact_params");
        if (!usePushConstants)
        {
            builder.Decorate(vParams, SpirVDecoration.DescriptorSet, 0u);
            builder.Decorate(vParams, SpirVDecoration.Binding, 0u);
        }

        uint DeclareSsbo(uint binding, bool nonWritable)
        {
            uint rtArr = builder.AllocId();
            SpirVModuleBuilder.Emit(typ, SpirVOp.TypeRuntimeArray, rtArr, tUint);
            builder.Decorate(rtArr, SpirVDecoration.ArrayStride, 4u);
            uint st = builder.AllocId();
            SpirVModuleBuilder.Emit(typ, SpirVOp.TypeStruct, st, rtArr);
            builder.Decorate(st, ssboBlockDecoration);
            builder.MemberDecorate(st, 0u, SpirVDecoration.Offset, 0u);
            if (nonWritable)
            {
                builder.MemberDecorate(st, 0u, SpirVDecoration.NonWritable);
            }
            uint ptrSt = builder.GetPointerType(ssboStorageClass, st);
            uint v = builder.AllocId();
            SpirVModuleBuilder.Emit(typ, SpirVOp.Variable, ptrSt, v, ssboStorageClass);
            builder.Decorate(v, SpirVDecoration.DescriptorSet, 0u);
            builder.Decorate(v, SpirVDecoration.Binding, binding);
            return v;
        }

        uint bindingBase = usePushConstants ? 0u : 1u;
        uint vTemplate = DeclareSsbo(bindingBase + 0u, nonWritable: true);
        uint vVisState = DeclareSsbo(bindingBase + 1u, nonWritable: true);
        uint vOutCmds = DeclareSsbo(bindingBase + 2u, nonWritable: false);
        uint vDrawCounts = DeclareSsbo(bindingBase + 3u, nonWritable: false);

        uint mainFn = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.Function, tVoid, mainFn, SpirVFunctionControl.None, tFn);
        uint lblEntry = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.Label, lblEntry);

        uint gid3 = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.Load, tUvec3, gid3, vGlobalId);
        uint idx = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.CompositeExtract, tUint, idx, gid3, 0u);

        uint p0Ptr = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.AccessChain, tPtrParamUvec4, p0Ptr, vParams, cInt0);
        uint p0 = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.Load, tUvec4, p0, p0Ptr);
        uint p1Ptr = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.AccessChain, tPtrParamUvec4, p1Ptr, vParams, cInt1);
        uint p1 = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.Load, tUvec4, p1, p1Ptr);

        uint startDraw = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.CompositeExtract, tUint, startDraw, p0, 0u);
        uint drawCount = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.CompositeExtract, tUint, drawCount, p0, 1u);
        uint expectedVis = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.CompositeExtract, tUint, expectedVis, p0, 2u);
        uint outBaseCmd = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.CompositeExtract, tUint, outBaseCmd, p0, 3u);
        uint counterWord = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.CompositeExtract, tUint, counterWord, p1, 0u);
        uint compactMode = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.CompositeExtract, tUint, compactMode, p1, 1u);

        // if (idx < drawCount)
        uint inRange = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.ULessThan, tBool, inRange, idx, drawCount);
        uint lblInRange = builder.AllocId();
        uint lblExit = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.SelectionMerge, lblExit, SpirVSelectionControl.None);
        SpirVModuleBuilder.Emit(fn, SpirVOp.BranchConditional, inRange, lblInRange, lblExit);
        SpirVModuleBuilder.Emit(fn, SpirVOp.Label, lblInRange);

        uint srcIdx = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.IAdd, tUint, srcIdx, startDraw, idx);
        uint visPtr = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.AccessChain, tPtrSsboUint, visPtr, vVisState, cInt0, srcIdx);
        uint visVal = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.Load, tUint, visVal, visPtr);
        uint isVis = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.IEqual, tBool, isVis, visVal, expectedVis);
        uint srcBase = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.IMul, tUint, srcBase, srcIdx, cUint5);

        uint isCompact = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.INotEqual, tBool, isCompact, compactMode, cUint0);
        uint lblCompact = builder.AllocId();
        uint lblInPlace = builder.AllocId();
        uint lblModeMerge = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.SelectionMerge, lblModeMerge, SpirVSelectionControl.None);
        SpirVModuleBuilder.Emit(fn, SpirVOp.BranchConditional, isCompact, lblCompact, lblInPlace);

        ReadOnlySpan<uint> offs = [cUint0, cUint1, cUint2, cUint3, cUint4];

        // Compact branch: if (isVis) { dstSlot = atomicAdd(drawCounts[counterWord], 1); copy 5 uints }
        SpirVModuleBuilder.Emit(fn, SpirVOp.Label, lblCompact);
        uint lblVisCopy = builder.AllocId();
        uint lblVisMerge = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.SelectionMerge, lblVisMerge, SpirVSelectionControl.None);
        SpirVModuleBuilder.Emit(fn, SpirVOp.BranchConditional, isVis, lblVisCopy, lblVisMerge);
        SpirVModuleBuilder.Emit(fn, SpirVOp.Label, lblVisCopy);
        {
            uint cntPtr = builder.AllocId();
            SpirVModuleBuilder.Emit(fn, SpirVOp.AccessChain, tPtrSsboUint, cntPtr, vDrawCounts, cInt0, counterWord);
            uint dstLocal = builder.AllocId();
            SpirVModuleBuilder.Emit(fn, SpirVOp.AtomicIAdd, tUint, dstLocal, cntPtr, cUint1, cUint0, cUint1);
            uint dstCmd = builder.AllocId();
            SpirVModuleBuilder.Emit(fn, SpirVOp.IAdd, tUint, dstCmd, outBaseCmd, dstLocal);
            uint dstBase = builder.AllocId();
            SpirVModuleBuilder.Emit(fn, SpirVOp.IMul, tUint, dstBase, dstCmd, cUint5);
            for (int c = 0; c < 5; c++)
            {
                uint sAddr = c == 0 ? srcBase : builder.AllocId();
                if (c > 0) SpirVModuleBuilder.Emit(fn, SpirVOp.IAdd, tUint, sAddr, srcBase, offs[c]);
                uint dAddr = c == 0 ? dstBase : builder.AllocId();
                if (c > 0) SpirVModuleBuilder.Emit(fn, SpirVOp.IAdd, tUint, dAddr, dstBase, offs[c]);
                uint sp = builder.AllocId();
                SpirVModuleBuilder.Emit(fn, SpirVOp.AccessChain, tPtrSsboUint, sp, vTemplate, cInt0, sAddr);
                uint v = builder.AllocId();
                SpirVModuleBuilder.Emit(fn, SpirVOp.Load, tUint, v, sp);
                uint dp = builder.AllocId();
                SpirVModuleBuilder.Emit(fn, SpirVOp.AccessChain, tPtrSsboUint, dp, vOutCmds, cInt0, dAddr);
                SpirVModuleBuilder.Emit(fn, SpirVOp.Store, dp, v);
            }
            SpirVModuleBuilder.Emit(fn, SpirVOp.Branch, lblVisMerge);
        }
        SpirVModuleBuilder.Emit(fn, SpirVOp.Label, lblVisMerge);
        SpirVModuleBuilder.Emit(fn, SpirVOp.Branch, lblModeMerge);

        // In-place branch (for !SupportsIndirectCount): copy template, zeroing instanceCount (word 1) if !isVis
        SpirVModuleBuilder.Emit(fn, SpirVOp.Label, lblInPlace);
        {
            uint dstCmd = builder.AllocId();
            SpirVModuleBuilder.Emit(fn, SpirVOp.IAdd, tUint, dstCmd, outBaseCmd, idx);
            uint dstBase = builder.AllocId();
            SpirVModuleBuilder.Emit(fn, SpirVOp.IMul, tUint, dstBase, dstCmd, cUint5);
            for (int c = 0; c < 5; c++)
            {
                uint sAddr = c == 0 ? srcBase : builder.AllocId();
                if (c > 0) SpirVModuleBuilder.Emit(fn, SpirVOp.IAdd, tUint, sAddr, srcBase, offs[c]);
                uint dAddr = c == 0 ? dstBase : builder.AllocId();
                if (c > 0) SpirVModuleBuilder.Emit(fn, SpirVOp.IAdd, tUint, dAddr, dstBase, offs[c]);
                uint sp = builder.AllocId();
                SpirVModuleBuilder.Emit(fn, SpirVOp.AccessChain, tPtrSsboUint, sp, vTemplate, cInt0, sAddr);
                uint v = builder.AllocId();
                SpirVModuleBuilder.Emit(fn, SpirVOp.Load, tUint, v, sp);
                if (c == 1)
                {
                    uint sel = builder.AllocId();
                    SpirVModuleBuilder.Emit(fn, SpirVOp.Select, tUint, sel, isVis, v, cUint0);
                    v = sel;
                }
                uint dp = builder.AllocId();
                SpirVModuleBuilder.Emit(fn, SpirVOp.AccessChain, tPtrSsboUint, dp, vOutCmds, cInt0, dAddr);
                SpirVModuleBuilder.Emit(fn, SpirVOp.Store, dp, v);
            }
            SpirVModuleBuilder.Emit(fn, SpirVOp.Branch, lblModeMerge);
        }

        SpirVModuleBuilder.Emit(fn, SpirVOp.Label, lblModeMerge);
        SpirVModuleBuilder.Emit(fn, SpirVOp.Branch, lblExit);
        SpirVModuleBuilder.Emit(fn, SpirVOp.Label, lblExit);
        SpirVModuleBuilder.Emit(fn, SpirVOp.Return);
        SpirVModuleBuilder.Emit(fn, SpirVOp.FunctionEnd);

        ReadOnlySpan<uint> interfaces = [vGlobalId];
        builder.EmitEntryPoint(SpirVExecutionModel.GLCompute, mainFn, "main", interfaces);
        builder.EmitExecutionMode(mainFn, SpirVExecutionMode.LocalSize, 64u, 1u, 1u);

        return builder.BuildBytes();
    }
}
