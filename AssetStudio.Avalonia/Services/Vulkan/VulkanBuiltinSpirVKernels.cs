using System;
using AssetStudio.Avalonia.Services.SpirV;

namespace AssetStudio.Avalonia.Services.Vulkan;

/// <summary>
/// Hand-authored standalone SPIR-V compute kernels used by Vulkan GPU-driven rendering passes.
/// </summary>
internal static class VulkanBuiltinSpirVKernels
{
    /// <summary>
    /// Builds the SPIR-V 1.0 compute shader (<c>LocalSize(64, 1, 1)</c>) that compacts GPU-culled
    /// indirect draw commands:
    /// Set 0 Binding 0 (UBO): <c>uint params[8] = { startDraw, drawCount, expectedVisState, outBaseCmdOffset, counterWordOffset, compactMode, pad0, pad1 }</c>;
    /// Set 0 Binding 1 (SSBO, NonWritable): <c>uint templateCmds[]</c> (5 uints per <c>VkDrawIndexedIndirectCommand</c>);
    /// Set 0 Binding 2 (SSBO, NonWritable): <c>uint visState[]</c>;
    /// Set 0 Binding 3 (SSBO): <c>uint outCmds[]</c>;
    /// Set 0 Binding 4 (SSBO): <c>uint drawCounts[]</c>.
    /// </summary>
    internal static byte[] BuildCompactVisibleIndirectDrawsSpirV()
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
        uint tInt = builder.GetIntType();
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

        uint tPtrInUvec3 = builder.GetPointerType(SpirVStorageClass.Input, tUvec3);
        uint tPtrUnifUvec4 = builder.GetPointerType(SpirVStorageClass.Uniform, tUvec4);
        uint tPtrUnifUint = builder.GetPointerType(SpirVStorageClass.Uniform, tUint);

        uint vGlobalId = builder.AllocId();
        SpirVModuleBuilder.Emit(typ, SpirVOp.Variable, tPtrInUvec3, vGlobalId, SpirVStorageClass.Input);
        builder.Decorate(vGlobalId, SpirVDecoration.BuiltIn, SpirVBuiltIn.GlobalInvocationId);

        // UBO binding 0: struct { uvec4 p0; uvec4 p1; }
        uint tUbo = builder.AllocId();
        SpirVModuleBuilder.Emit(typ, SpirVOp.TypeStruct, tUbo, tUvec4, tUvec4);
        builder.Decorate(tUbo, SpirVDecoration.Block);
        builder.MemberDecorate(tUbo, 0u, SpirVDecoration.Offset, 0u);
        builder.MemberDecorate(tUbo, 1u, SpirVDecoration.Offset, 16u);
        uint tPtrUbo = builder.GetPointerType(SpirVStorageClass.Uniform, tUbo);
        uint vUbo = builder.AllocId();
        SpirVModuleBuilder.Emit(typ, SpirVOp.Variable, tPtrUbo, vUbo, SpirVStorageClass.Uniform);
        builder.Decorate(vUbo, SpirVDecoration.DescriptorSet, 0u);
        builder.Decorate(vUbo, SpirVDecoration.Binding, 0u);

        uint DeclareSsbo(uint binding, bool nonWritable)
        {
            uint rtArr = builder.AllocId();
            SpirVModuleBuilder.Emit(typ, SpirVOp.TypeRuntimeArray, rtArr, tUint);
            builder.Decorate(rtArr, SpirVDecoration.ArrayStride, 4u);
            uint st = builder.AllocId();
            SpirVModuleBuilder.Emit(typ, SpirVOp.TypeStruct, st, rtArr);
            builder.Decorate(st, SpirVDecoration.BufferBlock);
            builder.MemberDecorate(st, 0u, SpirVDecoration.Offset, 0u);
            if (nonWritable)
            {
                builder.MemberDecorate(st, 0u, SpirVDecoration.NonWritable);
            }
            uint ptrSt = builder.GetPointerType(SpirVStorageClass.Uniform, st);
            uint v = builder.AllocId();
            SpirVModuleBuilder.Emit(typ, SpirVOp.Variable, ptrSt, v, SpirVStorageClass.Uniform);
            builder.Decorate(v, SpirVDecoration.DescriptorSet, 0u);
            builder.Decorate(v, SpirVDecoration.Binding, binding);
            return v;
        }

        uint vTemplate = DeclareSsbo(1u, nonWritable: true);
        uint vVisState = DeclareSsbo(2u, nonWritable: true);
        uint vOutCmds = DeclareSsbo(3u, nonWritable: false);
        uint vDrawCounts = DeclareSsbo(4u, nonWritable: false);

        uint mainFn = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.Function, tVoid, mainFn, SpirVFunctionControl.None, tFn);
        uint lblEntry = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.Label, lblEntry);

        uint gid3 = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.Load, tUvec3, gid3, vGlobalId);
        uint idx = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.CompositeExtract, tUint, idx, gid3, 0u);

        uint p0Ptr = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.AccessChain, tPtrUnifUvec4, p0Ptr, vUbo, cInt0);
        uint p0 = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.Load, tUvec4, p0, p0Ptr);
        uint p1Ptr = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.AccessChain, tPtrUnifUvec4, p1Ptr, vUbo, cInt1);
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
        SpirVModuleBuilder.Emit(fn, SpirVOp.AccessChain, tPtrUnifUint, visPtr, vVisState, cInt0, srcIdx);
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
            SpirVModuleBuilder.Emit(fn, SpirVOp.AccessChain, tPtrUnifUint, cntPtr, vDrawCounts, cInt0, counterWord);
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
                SpirVModuleBuilder.Emit(fn, SpirVOp.AccessChain, tPtrUnifUint, sp, vTemplate, cInt0, sAddr);
                uint v = builder.AllocId();
                SpirVModuleBuilder.Emit(fn, SpirVOp.Load, tUint, v, sp);
                uint dp = builder.AllocId();
                SpirVModuleBuilder.Emit(fn, SpirVOp.AccessChain, tPtrUnifUint, dp, vOutCmds, cInt0, dAddr);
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
                SpirVModuleBuilder.Emit(fn, SpirVOp.AccessChain, tPtrUnifUint, sp, vTemplate, cInt0, sAddr);
                uint v = builder.AllocId();
                SpirVModuleBuilder.Emit(fn, SpirVOp.Load, tUint, v, sp);
                if (c == 1)
                {
                    uint sel = builder.AllocId();
                    SpirVModuleBuilder.Emit(fn, SpirVOp.Select, tUint, sel, isVis, v, cUint0);
                    v = sel;
                }
                uint dp = builder.AllocId();
                SpirVModuleBuilder.Emit(fn, SpirVOp.AccessChain, tPtrUnifUint, dp, vOutCmds, cInt0, dAddr);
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
