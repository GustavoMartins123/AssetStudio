using System;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.SpirV;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

/// <summary>
/// GPU-driven helper that converts an append buffer's 4-byte GPU atomic counter into a clamped
/// <c>VkDrawIndirectCommand</c> and issues <c>vkCmdDrawIndirect</c> without any CPU stall or readback.
/// </summary>
internal sealed unsafe class VulkanAppendIndirectHelper
{
    private const ulong IndirectCommandBytes = 4UL * sizeof(uint);

    private struct SlotIndirectPool
    {
        public ulong Buffer;
        public VulkanMemoryAllocation Allocation;
        public ulong CapacityBytes;
        public ulong CursorBytes;
        public ulong BatchSequence;
    }

    private SlotIndirectPool[] _slots = Array.Empty<SlotIndirectPool>();
    private delegate* unmanaged<nint, ulong, ulong, uint, uint, void> _cmdDrawIndirect;
    private ulong _shaderModule;
    private ulong _setLayout;
    private ulong _pipelineLayout;
    private ulong _pipeline;
    private bool _usesPushDescriptor;
    private bool _computeInitialized;

    internal bool HasDrawIndirect(VulkanContext context)
    {
        EnsureDrawIndirectProc(context);
        return _cmdDrawIndirect != null;
    }

    internal void PrepareIndirectDrawArgs(
        VulkanContext context,
        VulkanResourceRetirement retirement,
        nint cmd,
        int commandSlot,
        ulong batchSequence,
        VkAppendBufferResource append,
        out ulong indirectBuffer,
        out ulong indirectOffset)
    {
        EnsureDrawIndirectProc(context);
        if (_cmdDrawIndirect == null)
        {
            throw new NotSupportedException("Vulkan device does not expose vkCmdDrawIndirect.");
        }

        ulong stride = VulkanMemoryAllocator.AlignUp(
            IndirectCommandBytes,
            Math.Max(64UL, context.Limits.MinStorageBufferOffsetAlignment));
        ref var slot = ref _slots[commandSlot];
        if (slot.BatchSequence != batchSequence)
        {
            slot.BatchSequence = batchSequence;
            slot.CursorBytes = 0UL;
        }

        if (slot.Buffer == 0 || slot.CursorBytes + stride > slot.CapacityBytes)
        {
            ulong newCapacity = slot.CapacityBytes == 0 ? stride * 8UL : Math.Max(slot.CapacityBytes * 2UL, slot.CursorBytes + stride);
            context.CreateBufferSuballocated(
                newCapacity,
                VK_BUFFER_USAGE_INDIRECT_BUFFER_BIT | VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_DST_BIT,
                VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT,
                out ulong newBuffer,
                out var newAlloc);
            if (slot.Buffer != 0)
            {
                retirement.RetireBuffer(slot.Buffer, slot.Allocation, slot.BatchSequence);
            }
            slot.Buffer = newBuffer;
            slot.Allocation = newAlloc;
            slot.CapacityBytes = newCapacity;
            slot.CursorBytes = 0UL;
        }

        indirectBuffer = slot.Buffer;
        indirectOffset = slot.CursorBytes;
        slot.CursorBytes += stride;

        if (!context.Capabilities.SupportsCompute)
        {
            throw new NotSupportedException("GPU indirect append draw requires Vulkan compute support.");
        }

        EnsureComputeClampPipeline(context);

        context.EmitBufferBarrier2(
            cmd,
            append.CounterBuffer,
            0UL,
            sizeof(uint),
            VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_2_ALL_TRANSFER_BIT,
            VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT | VK_ACCESS_2_TRANSFER_WRITE_BIT,
            VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT,
            VK_ACCESS_2_SHADER_STORAGE_READ_BIT);

        var dev = context.Api;
        dev.CmdBindPipeline(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, _pipeline);

        var counterInfo = new VkDescriptorBufferInfo
        {
            Buffer = append.CounterBuffer,
            Offset = 0UL,
            Range = sizeof(uint)
        };
        var argsInfo = new VkDescriptorBufferInfo
        {
            Buffer = indirectBuffer,
            Offset = indirectOffset,
            Range = IndirectCommandBytes
        };

        VkWriteDescriptorSet* writes = stackalloc VkWriteDescriptorSet[2];
        writes[0] = new VkWriteDescriptorSet
        {
            SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
            DstBinding = 0u,
            DescriptorCount = 1u,
            DescriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
            PBufferInfo = &counterInfo
        };
        writes[1] = new VkWriteDescriptorSet
        {
            SType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET,
            DstBinding = 1u,
            DescriptorCount = 1u,
            DescriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
            PBufferInfo = &argsInfo
        };

        if (_usesPushDescriptor && dev.CmdPushDescriptorSet != null)
        {
            dev.CmdPushDescriptorSet(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, _pipelineLayout, 0u, 2u, writes);
        }
        else
        {
            ulong set = context.AllocateTransientDescriptorSet(
                _setLayout,
                new VulkanDescriptorCounts(0u, 0u, 0u, 0u, StorageBuffers: 2u, 0u));
            writes[0].DstSet = set;
            writes[1].DstSet = set;
            dev.UpdateDescriptorSets(context.Device, 2u, writes, 0u, null);
            dev.CmdBindDescriptorSets(cmd, VK_PIPELINE_BIND_POINT_COMPUTE, _pipelineLayout, 0u, 1u, &set, 0u, null);
        }

        uint capacity = (uint)Math.Max(0, append.Capacity);
        dev.CmdPushConstants(cmd, _pipelineLayout, VK_SHADER_STAGE_COMPUTE_BIT, 0u, sizeof(uint), &capacity);
        dev.CmdDispatch(cmd, 1u, 1u, 1u);

        context.EmitBufferBarrier2(
            cmd,
            indirectBuffer,
            indirectOffset,
            IndirectCommandBytes,
            VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT,
            VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT,
            VK_PIPELINE_STAGE_2_DRAW_INDIRECT_BIT,
            VK_ACCESS_2_INDIRECT_COMMAND_READ_BIT);

        context.EmitBufferBarrier2(
            cmd,
            append.DataBuffer,
            0UL,
            VK_WHOLE_SIZE,
            VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT | VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT | VK_PIPELINE_STAGE_2_ALL_TRANSFER_BIT,
            VK_ACCESS_2_SHADER_STORAGE_WRITE_BIT | VK_ACCESS_2_TRANSFER_WRITE_BIT,
            VK_PIPELINE_STAGE_2_VERTEX_SHADER_BIT | VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT,
            VK_ACCESS_2_SHADER_STORAGE_READ_BIT);
    }

    internal void RecordDrawIndirect(nint cmd, ulong indirectBuffer, ulong indirectOffset)
    {
        _cmdDrawIndirect(cmd, indirectBuffer, indirectOffset, 1u, (uint)IndirectCommandBytes);
    }

    internal void Release(VulkanContext context)
    {
        var dev = context.Api;
        nint device = context.Device;
        if (device != 0)
        {
            if (_pipeline != 0)
            {
                dev.DestroyPipeline(device, _pipeline, null);
                _pipeline = 0;
            }
            if (_pipelineLayout != 0)
            {
                dev.DestroyPipelineLayout(device, _pipelineLayout, null);
                _pipelineLayout = 0;
            }
            if (_setLayout != 0)
            {
                dev.DestroyDescriptorSetLayout(device, _setLayout, null);
                _setLayout = 0;
            }
            if (_shaderModule != 0)
            {
                dev.DestroyShaderModule(device, _shaderModule, null);
                _shaderModule = 0;
            }
            for (int i = 0; i < _slots.Length; i++)
            {
                if (_slots[i].Buffer != 0)
                {
                    dev.DestroyBuffer(device, _slots[i].Buffer, null);
                    _slots[i].Buffer = 0;
                }
                if (_slots[i].Allocation.IsValid)
                {
                    context.FreeSuballocation(_slots[i].Allocation);
                    _slots[i].Allocation = default;
                }
                _slots[i].CapacityBytes = 0;
                _slots[i].CursorBytes = 0;
                _slots[i].BatchSequence = 0;
            }
        }
        _computeInitialized = false;
        _usesPushDescriptor = false;
        _cmdDrawIndirect = null;
    }

    private void EnsureDrawIndirectProc(VulkanContext context)
    {
        if (_cmdDrawIndirect != null)
        {
            return;
        }
        nint proc = GetDeviceProc(context.InstanceApi.GetDeviceProcAddr, context.Device, "vkCmdDrawIndirect");
        if (proc != 0) _slots = new SlotIndirectPool[context.CommandSlotCount];
        _cmdDrawIndirect = (delegate* unmanaged<nint, ulong, ulong, uint, uint, void>)proc;
    }

    private void EnsureComputeClampPipeline(VulkanContext context)
    {
        if (_computeInitialized)
        {
            return;
        }

        var dev = context.Api;
        nint device = context.Device;
        bool usePushDesc = context.Capabilities.SupportsPushDescriptor &&
            dev.CmdPushDescriptorSet != null &&
            context.Capabilities.MaxPushDescriptors >= 2u;

        byte[] spirv = BuildAppendClampComputeSpirV();
        ulong module = 0;
        ulong setLayout = 0;
        ulong pipelineLayout = 0;
        ulong pipeline = 0;
        nint entryNameMem = 0;

        try
        {
            module = context.CreateShaderModule(spirv);

            VkDescriptorSetLayoutBinding* bindings = stackalloc VkDescriptorSetLayoutBinding[2];
            bindings[0] = new VkDescriptorSetLayoutBinding
            {
                Binding = 0u,
                DescriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                DescriptorCount = 1u,
                StageFlags = VK_SHADER_STAGE_COMPUTE_BIT
            };
            bindings[1] = new VkDescriptorSetLayoutBinding
            {
                Binding = 1u,
                DescriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER,
                DescriptorCount = 1u,
                StageFlags = VK_SHADER_STAGE_COMPUTE_BIT
            };

            var setLayoutInfo = new VkDescriptorSetLayoutCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO,
                Flags = usePushDesc ? VK_DESCRIPTOR_SET_LAYOUT_CREATE_PUSH_DESCRIPTOR_BIT : 0u,
                BindingCount = 2u,
                PBindings = bindings
            };
            CheckResult(dev.CreateDescriptorSetLayout(device, &setLayoutInfo, null, &setLayout), "vkCreateDescriptorSetLayout(AppendIndirect)");

            var pushRange = new VkPushConstantRange
            {
                StageFlags = VK_SHADER_STAGE_COMPUTE_BIT,
                Offset = 0u,
                Size = sizeof(uint)
            };
            var pipeLayoutInfo = new VkPipelineLayoutCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO,
                SetLayoutCount = 1u,
                PSetLayouts = &setLayout,
                PushConstantRangeCount = 1u,
                PPushConstantRanges = &pushRange
            };
            CheckResult(dev.CreatePipelineLayout(device, &pipeLayoutInfo, null, &pipelineLayout), "vkCreatePipelineLayout(AppendIndirect)");

            entryNameMem = Marshal.StringToHGlobalAnsi("main");
            var cpInfo = new VkComputePipelineCreateInfo
            {
                SType = VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO,
                Stage = new VkPipelineShaderStageCreateInfo
                {
                    SType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO,
                    Stage = VK_SHADER_STAGE_COMPUTE_BIT,
                    Module = module,
                    PName = (byte*)entryNameMem
                },
                Layout = pipelineLayout,
                BasePipelineIndex = -1
            };
            CheckResult(dev.CreateComputePipelines(device, context.PipelineCache, 1u, &cpInfo, null, &pipeline), "vkCreateComputePipelines(AppendIndirect)");

            _shaderModule = module;
            _setLayout = setLayout;
            _pipelineLayout = pipelineLayout;
            _pipeline = pipeline;
            _usesPushDescriptor = usePushDesc;
            _computeInitialized = true;
        }
        catch
        {
            if (pipeline != 0) dev.DestroyPipeline(device, pipeline, null);
            if (pipelineLayout != 0) dev.DestroyPipelineLayout(device, pipelineLayout, null);
            if (setLayout != 0) dev.DestroyDescriptorSetLayout(device, setLayout, null);
            if (module != 0) dev.DestroyShaderModule(device, module, null);
            throw;
        }
        finally
        {
            if (entryNameMem != 0) Marshal.FreeHGlobal(entryNameMem);
        }
    }

    private static byte[] BuildAppendClampComputeSpirV()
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

        uint cInt0 = builder.ConstS32(0);
        uint cInt1 = builder.ConstS32(1);
        uint cInt2 = builder.ConstS32(2);
        uint cInt3 = builder.ConstS32(3);
        uint cUint0 = builder.ConstU32(0u);
        uint cUint1 = builder.ConstU32(1u);

        uint tPcStruct = builder.AllocId();
        SpirVModuleBuilder.Emit(typ, SpirVOp.TypeStruct, tPcStruct, tUint);
        builder.Decorate(tPcStruct, SpirVDecoration.Block);
        builder.MemberDecorate(tPcStruct, 0u, SpirVDecoration.Offset, 0u);
        uint tPtrPcStruct = builder.GetPointerType(SpirVStorageClass.PushConstant, tPcStruct);
        uint tPtrPcUint = builder.GetPointerType(SpirVStorageClass.PushConstant, tUint);
        uint vPc = builder.AllocId();
        SpirVModuleBuilder.Emit(typ, SpirVOp.Variable, tPtrPcStruct, vPc, SpirVStorageClass.PushConstant);

        uint tRtArr = builder.AllocId();
        SpirVModuleBuilder.Emit(typ, SpirVOp.TypeRuntimeArray, tRtArr, tUint);
        builder.Decorate(tRtArr, SpirVDecoration.ArrayStride, 4u);

        uint tCounterStruct = builder.AllocId();
        SpirVModuleBuilder.Emit(typ, SpirVOp.TypeStruct, tCounterStruct, tRtArr);
        builder.Decorate(tCounterStruct, SpirVDecoration.BufferBlock);
        builder.MemberDecorate(tCounterStruct, 0u, SpirVDecoration.Offset, 0u);
        builder.MemberDecorate(tCounterStruct, 0u, SpirVDecoration.NonWritable);
        uint tPtrCounter = builder.GetPointerType(SpirVStorageClass.Uniform, tCounterStruct);
        uint vCounter = builder.AllocId();
        SpirVModuleBuilder.Emit(typ, SpirVOp.Variable, tPtrCounter, vCounter, SpirVStorageClass.Uniform);
        builder.Decorate(vCounter, SpirVDecoration.DescriptorSet, 0u);
        builder.Decorate(vCounter, SpirVDecoration.Binding, 0u);

        uint tArgsStruct = builder.AllocId();
        SpirVModuleBuilder.Emit(typ, SpirVOp.TypeStruct, tArgsStruct, tRtArr);
        builder.Decorate(tArgsStruct, SpirVDecoration.BufferBlock);
        builder.MemberDecorate(tArgsStruct, 0u, SpirVDecoration.Offset, 0u);
        uint tPtrArgs = builder.GetPointerType(SpirVStorageClass.Uniform, tArgsStruct);
        uint vArgs = builder.AllocId();
        SpirVModuleBuilder.Emit(typ, SpirVOp.Variable, tPtrArgs, vArgs, SpirVStorageClass.Uniform);
        builder.Decorate(vArgs, SpirVDecoration.DescriptorSet, 0u);
        builder.Decorate(vArgs, SpirVDecoration.Binding, 1u);

        uint tPtrUnifUint = builder.GetPointerType(SpirVStorageClass.Uniform, tUint);

        uint mainFn = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.Function, tVoid, mainFn, SpirVFunctionControl.None, tFn);
        uint lblEntry = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.Label, lblEntry);

        uint pCounter0 = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.AccessChain, tPtrUnifUint, pCounter0, vCounter, cInt0, cInt0);
        uint rawCount = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.Load, tUint, rawCount, pCounter0);

        uint pCap = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.AccessChain, tPtrPcUint, pCap, vPc, cInt0);
        uint capacity = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.Load, tUint, capacity, pCap);

        uint isLess = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.ULessThan, tBool, isLess, rawCount, capacity);
        uint clamped = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.Select, tUint, clamped, isLess, rawCount, capacity);

        uint pArg0 = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.AccessChain, tPtrUnifUint, pArg0, vArgs, cInt0, cInt0);
        SpirVModuleBuilder.Emit(fn, SpirVOp.Store, pArg0, clamped);

        uint pArg1 = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.AccessChain, tPtrUnifUint, pArg1, vArgs, cInt0, cInt1);
        SpirVModuleBuilder.Emit(fn, SpirVOp.Store, pArg1, cUint1);

        uint pArg2 = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.AccessChain, tPtrUnifUint, pArg2, vArgs, cInt0, cInt2);
        SpirVModuleBuilder.Emit(fn, SpirVOp.Store, pArg2, cUint0);

        uint pArg3 = builder.AllocId();
        SpirVModuleBuilder.Emit(fn, SpirVOp.AccessChain, tPtrUnifUint, pArg3, vArgs, cInt0, cInt3);
        SpirVModuleBuilder.Emit(fn, SpirVOp.Store, pArg3, cUint0);

        SpirVModuleBuilder.Emit(fn, SpirVOp.Return);
        SpirVModuleBuilder.Emit(fn, SpirVOp.FunctionEnd);

        builder.EmitEntryPoint(SpirVExecutionModel.GLCompute, mainFn, "main", ReadOnlySpan<uint>.Empty);
        builder.EmitExecutionMode(mainFn, SpirVExecutionMode.LocalSize, 1u, 1u, 1u);
        return builder.BuildBytes();
    }
}
