#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private const uint SynthesizedOpDclConstantBuffer = DxbcOpcode.DclConstantBuffer;
        private const uint SynthesizedOpDclInput = DxbcOpcode.DclInput;
        private const uint SynthesizedOpDclInputSgv = DxbcOpcode.DclInputSgv;
        private const uint SynthesizedOpDclInputSiv = DxbcOpcode.DclInputSiv;
        private const uint SynthesizedOpDclInputPs = DxbcOpcode.DclInputPs;
        private const uint SynthesizedOpDclInputPsSgv = DxbcOpcode.DclInputPsSgv;
        private const uint SynthesizedOpDclInputPsSiv = DxbcOpcode.DclInputPsSiv;
        private const uint SynthesizedOpDclOutput = DxbcOpcode.DclOutput;
        private const uint SynthesizedOpDclOutputSgv = DxbcOpcode.DclOutputSgv;
        private const uint SynthesizedOpDclOutputSiv = DxbcOpcode.DclOutputSiv;
        private const uint SynthesizedOpDclTemps = DxbcOpcode.DclTemps;
        private const uint SynthesizedOpCustomData = DxbcOpcode.CustomData;
        private const uint SynthesizedOpIMul = DxbcOpcode.IMul;
        private const uint SynthesizedOpMov = DxbcOpcode.Mov;
        private const uint SynthesizedOpInterfaceCall = DxbcOpcode.InterfaceCall;
        private const uint SynthesizedCustomDataIcb = 3u;
        private const uint SynthesizedSystemValueInstanceId = 8u;
        private const int D3D11MaxConstantBufferSlots = 14;
        private const int D3D11MaxConstantBufferVec4s = 4096;
        private const int D3D11MaxTempRegisters = 4096;

        private sealed class SynthesizedPassCacheEntry
        {
            private readonly object _sync = new();
            private readonly Dictionary<int, LegacyShaderPreviewPass?> _results = new(2);

            public bool TryGet(int flags, out LegacyShaderPreviewPass? result)
            {
                lock (_sync)
                {
                    return _results.TryGetValue(flags, out result);
                }
            }

            public void Set(int flags, LegacyShaderPreviewPass? result)
            {
                lock (_sync)
                {
                    _results[flags] = result;
                }
            }
        }

        private static readonly ConditionalWeakTable<LegacyShaderPreviewPass, SynthesizedPassCacheEntry> SynthesizedInstancedPassCache = new();

        private readonly record struct SynthesizableParamSpec(
            int BufferIndex,
            int CbSlot,
            int ParamIndex,
            ShaderPreviewParameter Param,
            string CanonicalName,
            string ArrayMemberName,
            int StartVec4,
            int Vec4Count,
            bool IsTransformMatrix,
            InstancedFieldKind FieldKind);

        private readonly record struct PromotedFieldLayout(
            SynthesizableParamSpec Spec,
            int DestBaseVec4,
            int RelativeOffsetBytes);

        private readonly record struct DxbcChunkEntry(uint FourCc, byte[] Payload);

        private readonly record struct DxbcContainerInfo(
            List<DxbcChunkEntry> Chunks,
            int ShaderChunkIndex,
            bool IsShex,
            int IsgnChunkIndex,
            int OsgnChunkIndex,
            bool HasUnsupportedSignature);

        private readonly record struct CbSlotReflectionInfo(
            int BufferIndex,
            int CbSlot,
            int AlignedSize,
            int DeclaredVec4Count,
            ShaderPreviewParameter[] Parameters,
            HashSet<int> PromotedParamIndices);

        internal readonly record struct Vec4Interval(int Min, int Max);

        internal sealed class StageCbReadInfo(
            Dictionary<int, List<Vec4Interval>> readIntervalsBySlot,
            HashSet<int> unboundedDynamicSlots,
            uint declaredSlots)
        {
            public bool IsSlotDeclared(int cbSlot) =>
                (uint)cbSlot < D3D11MaxConstantBufferSlots && (declaredSlots & (1u << cbSlot)) != 0;

            public bool IsSlotPotentiallyUnbounded(int cbSlot) => unboundedDynamicSlots.Contains(cbSlot);

            public bool IsRangeRead(int cbSlot, int firstVec4, int lastVec4)
            {
                if (unboundedDynamicSlots.Contains(cbSlot))
                {
                    return true;
                }
                if (!readIntervalsBySlot.TryGetValue(cbSlot, out var intervals))
                {
                    return false;
                }
                for (int i = 0; i < intervals.Count; i++)
                {
                    var iv = intervals[i];
                    if (firstVec4 <= iv.Max && iv.Min <= lastVec4)
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        private readonly record struct UintInterval(uint Min, uint Max, bool IsBounded)
        {
            public static readonly UintInterval Unbounded = new(0u, uint.MaxValue, false);
            public static UintInterval Const(uint value) => new(value, value, true);
            public static UintInterval Range(uint min, uint max) => min <= max
                ? new(min, max, max < uint.MaxValue)
                : Unbounded;
            public static UintInterval Join(UintInterval a, UintInterval b) =>
                a.IsBounded && b.IsBounded
                    ? Range(Math.Min(a.Min, b.Min), Math.Max(a.Max, b.Max))
                    : Unbounded;
        }

        private enum CmpFactKind : byte
        {
            None = 0,
            ULt,
            UGe,
            ILt,
            IGe,
            IEq,
            INe
        }

        private readonly record struct CmpFact(int LhsReg, int LhsComp, CmpFactKind Kind, uint ConstRhs, bool RhsIsLightDataY = false);

        private readonly record struct UnityLightBoundsInfo(int LightDataVec4, int LightIndicesFirstVec4, int LightIndicesLastVec4);

        private readonly record struct DynamicCbClampTarget(
            int RelOpStartWord,
            int RelOpEndWord,
            int RelReg,
            int RelComp,
            int MaxOffset);

        private readonly record struct DynamicCbOperandWordPos(
            int InstStartWord,
            int ExecInstIndex,
            int RelOpStartWord,
            int RelOpEndWord,
            int CbSlot,
            uint BaseImmediate,
            int RelReg,
            int RelComp);

        private sealed class DxbcRangeState
        {
            public Dictionary<(int Reg, int Comp), UintInterval> Ranges { get; }
            public Dictionary<(int Reg, int Comp), CmpFact> Preds { get; }
            public HashSet<(int Reg, int Comp)> LightDataYBounded { get; }
            public bool Unreachable { get; set; }

            public DxbcRangeState()
            {
                Ranges = new Dictionary<(int Reg, int Comp), UintInterval>(16);
                Preds = new Dictionary<(int Reg, int Comp), CmpFact>(8);
                LightDataYBounded = new HashSet<(int Reg, int Comp)>(8);
            }

            private DxbcRangeState(DxbcRangeState other)
            {
                Ranges = new Dictionary<(int Reg, int Comp), UintInterval>(other.Ranges);
                Preds = new Dictionary<(int Reg, int Comp), CmpFact>(other.Preds);
                LightDataYBounded = new HashSet<(int Reg, int Comp)>(other.LightDataYBounded);
                Unreachable = other.Unreachable;
            }

            public DxbcRangeState Clone() => new(this);

            public UintInterval GetRange(int reg, int comp) =>
                Ranges.TryGetValue((reg, comp), out var r) ? r : UintInterval.Unbounded;

            public bool IsLightDataYBounded(int reg, int comp) =>
                LightDataYBounded.Contains((reg, comp));

            public void SetLightDataYBounded(int reg, int comp, bool bounded)
            {
                if (bounded) LightDataYBounded.Add((reg, comp));
                else LightDataYBounded.Remove((reg, comp));
            }

            public void SetRange(int reg, int comp, UintInterval range, bool lightDataYBounded = false)
            {
                InvalidatePredsReferencing(reg, comp);
                if (range.IsBounded)
                {
                    Ranges[(reg, comp)] = range;
                }
                else
                {
                    Ranges.Remove((reg, comp));
                }
                SetLightDataYBounded(reg, comp, lightDataYBounded);
            }

            public void SetPred(int reg, int comp, CmpFact fact)
            {
                InvalidatePredsReferencing(reg, comp);
                Ranges.Remove((reg, comp));
                LightDataYBounded.Remove((reg, comp));
                if (fact.Kind != CmpFactKind.None)
                {
                    Preds[(reg, comp)] = fact;
                }
                else
                {
                    Preds.Remove((reg, comp));
                }
            }

            public void SetUnbounded(int reg, int comp)
            {
                InvalidatePredsReferencing(reg, comp);
                Ranges.Remove((reg, comp));
                LightDataYBounded.Remove((reg, comp));
            }

            public void ClearWritten(HashSet<(int Reg, int Comp)> written)
            {
                foreach (var key in written)
                {
                    Ranges.Remove(key);
                    Preds.Remove(key);
                    LightDataYBounded.Remove(key);
                }
                if (Preds.Count > 0)
                {
                    List<(int Reg, int Comp)>? stale = null;
                    foreach (var kvp in Preds)
                    {
                        if (written.Contains((kvp.Value.LhsReg, kvp.Value.LhsComp)))
                        {
                            (stale ??= new List<(int, int)>(4)).Add(kvp.Key);
                        }
                    }
                    if (stale != null)
                    {
                        for (int i = 0; i < stale.Count; i++)
                        {
                            Preds.Remove(stale[i]);
                        }
                    }
                }
            }

            private void InvalidatePredsReferencing(int reg, int comp)
            {
                Preds.Remove((reg, comp));
                if (Preds.Count == 0)
                {
                    return;
                }
                List<(int Reg, int Comp)>? stale = null;
                foreach (var kvp in Preds)
                {
                    if (kvp.Value.LhsReg == reg && kvp.Value.LhsComp == comp)
                    {
                        (stale ??= new List<(int, int)>(4)).Add(kvp.Key);
                    }
                }
                if (stale != null)
                {
                    for (int i = 0; i < stale.Count; i++)
                    {
                        Preds.Remove(stale[i]);
                    }
                }
            }

            public void ApplyGuard(CmpFact fact, bool negate)
            {
                if (fact.Kind == CmpFactKind.None || Unreachable)
                {
                    return;
                }
                var kind = negate ? NegateCmpKind(fact.Kind) : fact.Kind;
                if (fact.RhsIsLightDataY)
                {
                    if (kind is CmpFactKind.ULt or CmpFactKind.ILt)
                    {
                        LightDataYBounded.Add((fact.LhsReg, fact.LhsComp));
                    }
                    return;
                }
                var cur = GetRange(fact.LhsReg, fact.LhsComp);
                uint min = cur.Min;
                uint max = cur.Max;
                uint c = fact.ConstRhs;
                switch (kind)
                {
                    case CmpFactKind.ULt:
                        if (c == 0u) { Unreachable = true; return; }
                        max = Math.Min(max, c - 1u);
                        break;
                    case CmpFactKind.UGe:
                        min = Math.Max(min, c);
                        break;
                    case CmpFactKind.IEq:
                        min = Math.Max(min, c);
                        max = Math.Min(max, c);
                        break;
                    case CmpFactKind.INe:
                        if (min == c && max == c) { Unreachable = true; return; }
                        if (min == c) min++;
                        else if (max == c) max--;
                        break;
                    case CmpFactKind.IGe:
                    {
                        int sc = unchecked((int)c);
                        if (sc >= 0)
                        {
                            min = Math.Max(min, (uint)sc);
                            max = Math.Min(max, (uint)int.MaxValue);
                        }
                        break;
                    }
                    case CmpFactKind.ILt:
                    {
                        int sc = unchecked((int)c);
                        if (sc >= 0 && max <= (uint)int.MaxValue)
                        {
                            if (sc == 0) { Unreachable = true; return; }
                            max = Math.Min(max, (uint)(sc - 1));
                        }
                        break;
                    }
                }
                if (min > max)
                {
                    Unreachable = true;
                    return;
                }
                var refined = UintInterval.Range(min, max);
                if (refined.IsBounded)
                {
                    Ranges[(fact.LhsReg, fact.LhsComp)] = refined;
                }
            }

            public static DxbcRangeState Join(DxbcRangeState a, DxbcRangeState b)
            {
                if (a.Unreachable) return b.Clone();
                if (b.Unreachable) return a.Clone();
                var result = new DxbcRangeState();
                foreach (var kvp in a.Ranges)
                {
                    if (b.Ranges.TryGetValue(kvp.Key, out var bRange))
                    {
                        var joined = UintInterval.Join(kvp.Value, bRange);
                        if (joined.IsBounded)
                        {
                            result.Ranges[kvp.Key] = joined;
                        }
                    }
                }
                foreach (var kvp in a.Preds)
                {
                    if (b.Preds.TryGetValue(kvp.Key, out var bFact) && kvp.Value == bFact)
                    {
                        result.Preds[kvp.Key] = kvp.Value;
                    }
                }
                foreach (var key in a.LightDataYBounded)
                {
                    if (b.LightDataYBounded.Contains(key))
                    {
                        result.LightDataYBounded.Add(key);
                    }
                }
                return result;
            }

            private static CmpFactKind NegateCmpKind(CmpFactKind kind) => kind switch
            {
                CmpFactKind.ULt => CmpFactKind.UGe,
                CmpFactKind.UGe => CmpFactKind.ULt,
                CmpFactKind.ILt => CmpFactKind.IGe,
                CmpFactKind.IGe => CmpFactKind.ILt,
                CmpFactKind.IEq => CmpFactKind.INe,
                CmpFactKind.INe => CmpFactKind.IEq,
                _ => CmpFactKind.None
            };
        }

        private readonly record struct DynamicCbAccessRecord(
            int ExecInstIndex,
            int CbSlot,
            uint BaseImmediate,
            bool HasImmediateBase,
            int RelReg,
            int RelComp,
            ulong MinAbsVec4,
            ulong MaxAbsVec4,
            bool IsProvenBounded,
            bool IsLightDataYBounded);

        private sealed class IfControlFrame(DxbcRangeState preState, CmpFact guard, bool testNonZero)
        {
            public DxbcRangeState PreState { get; } = preState;
            public DxbcRangeState? TrueEndState { get; set; }
            public CmpFact Guard { get; } = guard;
            public bool TestNonZero { get; } = testNonZero;
            public bool HasElse { get; set; }
        }

        private sealed class LoopControlFrame(DxbcRangeState preState)
        {
            public DxbcRangeState PreState { get; } = preState;
        }

        private sealed class SwitchControlFrame(DxbcRangeState preState)
        {
            public DxbcRangeState PreState { get; } = preState;
        }

        private static bool TryComputeParameterByteRange(
            ShaderPreviewParameter param,
            int alignedBufferSize,
            out int majorVec4Count,
            out long byteLen)
        {
            majorVec4Count = 0;
            byteLen = 0;
            if (param.ArraySize < 1 || param.Offset < 0 || param.Rows is < 1 or > 4 || param.Columns is < 1 or > 4)
            {
                return false;
            }

            if (param.IsMatrix)
            {
                bool hasExplicitStride = param.ElementStrideBytes > 0;
                bool columnMajor = !param.IsRowMajor;
                int majorDim;
                int minorDim;
                long elemStride;
                if (hasExplicitStride)
                {
                    bool columnPacked = columnMajor
                        && param.Rows != param.Columns
                        && param.ElementStrideBytes >= (param.Columns - 1) * 16 + param.Rows * 4;
                    majorDim = columnPacked ? param.Columns : param.Rows;
                    minorDim = columnPacked ? param.Rows : param.Columns;
                    long minElemBytes = (majorDim - 1) * 16L + minorDim * 4L;
                    if (param.ElementStrideBytes < minElemBytes)
                    {
                        return false;
                    }
                    elemStride = param.ElementStrideBytes;
                    majorVec4Count = Math.Max(majorDim, (int)((elemStride + 15L) >> 4));
                }
                else
                {
                    majorDim = columnMajor ? param.Columns : param.Rows;
                    minorDim = columnMajor ? param.Rows : param.Columns;
                    elemStride = majorDim * 16L;
                    majorVec4Count = majorDim;
                }

                long lastElemBytes = (majorDim - 1) * 16L + minorDim * 4L;
                byteLen = elemStride * (param.ArraySize - 1L) + lastElemBytes;
                return byteLen > 0 && param.Offset + byteLen <= alignedBufferSize;
            }

            long arrayElemStride = param.ElementStrideBytes > 0 ? param.ElementStrideBytes : param.Rows * 16L;
            long arrayLastElemBytes = (param.Rows - 1) * 16L + param.Columns * 4L;
            if (param.ElementStrideBytes > 0 && param.ElementStrideBytes < arrayLastElemBytes)
            {
                return false;
            }
            byteLen = arrayElemStride * (param.ArraySize - 1L) + arrayLastElemBytes;
            majorVec4Count = param.ElementStrideBytes > 0
                ? Math.Max(param.Rows, (int)((arrayElemStride + 15L) >> 4))
                : param.Rows;
            return byteLen > 0 && param.Offset + byteLen <= alignedBufferSize;
        }

        private static bool TryComputeParameterVec4Span(
            ShaderPreviewParameter param,
            int alignedBufferSize,
            out int firstVec4,
            out int lastVec4)
        {
            firstVec4 = 0;
            lastVec4 = -1;
            if (!TryComputeParameterByteRange(param, alignedBufferSize, out _, out long byteLen) || byteLen <= 0)
            {
                return false;
            }
            firstVec4 = param.Offset >> 4;
            lastVec4 = (int)((param.Offset + byteLen - 1L) >> 4);
            return firstVec4 <= lastVec4;
        }

        private readonly record struct OperandReplacement(
            int OpStartWord,
            int OpEndWord,
            uint OrigToken,
            int ExtModStartWord,
            int ExtModCount,
            int CbSlot,
            int CbVec4Reg,
            int DestVec4Offset);

        private sealed class ParsedStageForSynthesis
        {
            public required DxbcContainerInfo Container { get; init; }
            public required uint VersionToken { get; init; }
            public required int MajorVersion { get; init; }
            public required int MinorVersion { get; init; }
            public required uint[] Words { get; init; }
            public required int LastDeclEndWord { get; init; }
            public required bool HasDclTemps { get; init; }
            public required int OldTempCount { get; init; }
            public required HashSet<int> UsedCbSlots { get; init; }
            public required HashSet<int> DynamicIndexedCbSlots { get; init; }
            public required HashSet<int> UsedInputRegs { get; init; }
            public required HashSet<int> UsedOutputRegs { get; init; }
            public required bool HasInstanceIdInput { get; init; }
            public required Dictionary<(int CbSlot, int Vec4Reg), SynthesizableParamSpec> RegToSpec { get; init; }
            public required HashSet<SynthesizableParamSpec> ReferencedSpecs { get; init; }
            public required Dictionary<(int BufferIndex, int ParamIndex), SynthesizableParamSpec> DeadMatrixSpecs { get; init; }
            public required List<SynthesizableParamSpec> AllCandidates { get; init; }
            public required List<(int InstStartWord, int InstEndWord, bool IsDeclOrCustomData, List<OperandReplacement>? Replacements)> Instructions { get; init; }
            public required int MaxDistinctReplacementsInInst { get; init; }
            public Dictionary<int, List<DynamicCbClampTarget>>? ClampedDynamicCbOperands { get; init; }
            public int MaxDistinctClampsInInst { get; init; }
        }

        private readonly record struct ParsedSignatureEntry(
            uint NameOffset,
            uint SemanticIndex,
            uint SystemValue,
            uint ComponentType,
            uint Register,
            byte Mask,
            byte ReadWriteMask,
            byte Stream,
            byte MinPrecision);

        internal static bool TrySynthesizeInstancedPass(
            LegacyShaderPreviewPass basePass,
            bool isSrp,
            bool isForwardBase,
            bool isForwardAdd,
            bool allowSoft,
            out LegacyShaderPreviewPass synthesizedPass)
        {
            synthesizedPass = null!;
            if (basePass.Hull != null || basePass.Domain != null || basePass.Geometry != null)
            {
                return false;
            }

            if (basePass.Vertex?.Bytecode is not { Length: >= 32 } || basePass.Fragment?.Bytecode is not { Length: >= 32 })
            {
                return false;
            }

            int cacheFlags = (isSrp ? 1 : 0) | (isForwardBase ? 2 : 0) | (isForwardAdd ? 4 : 0) | (allowSoft ? 8 : 0);
            var cacheEntry = SynthesizedInstancedPassCache.GetOrCreateValue(basePass);
            if (cacheEntry.TryGet(cacheFlags, out var cached))
            {
                if (cached != null)
                {
                    synthesizedPass = cached;
                    return true;
                }
                return false;
            }

            var built = BuildSynthesizedInstancedPass(basePass, isSrp, isForwardBase, isForwardAdd, allowSoft);
            cacheEntry.Set(cacheFlags, built);
            if (built != null)
            {
                synthesizedPass = built;
                return true;
            }
            return false;
        }

        private static LegacyShaderPreviewPass? BuildSynthesizedInstancedPass(
            LegacyShaderPreviewPass basePass,
            bool isSrp,
            bool isForwardBase,
            bool isForwardAdd,
            bool allowSoft)
        {
            for (int i = 0; i < basePass.Keywords.Count; i++)
            {
                if (basePass.Keywords[i] is "DOTS_INSTANCING_ON" or "PROCEDURAL_INSTANCING_ON"
                    or "STEREO_INSTANCING_ON" or "STEREO_MULTIVIEW_ON" or "UNITY_SINGLE_PASS_STEREO"
                    or "INSTANCING_ON")
                {
                    return null;
                }
            }

            if (StageHasAnyInstancedArrays(basePass.Vertex) || StageHasAnyInstancedArrays(basePass.Fragment))
            {
                return null;
            }

            var vsParsed = TryAnalyzeStageForSynthesis(basePass.Vertex, isVertex: true, isSrp, isForwardBase, isForwardAdd, allowSoft);
            if (vsParsed == null || vsParsed.HasInstanceIdInput || vsParsed.Container.IsgnChunkIndex < 0)
            {
                return null;
            }

            var psParsed = TryAnalyzeStageForSynthesis(basePass.Fragment, isVertex: false, isSrp, isForwardBase, isForwardAdd, allowSoft);
            if (psParsed == null)
            {
                return null;
            }

            bool vsHasTransform = false;
            foreach (var spec in vsParsed.ReferencedSpecs)
            {
                if (spec.IsTransformMatrix)
                {
                    vsHasTransform = true;
                    break;
                }
            }
            if (!vsHasTransform)
            {
                return null;
            }

            bool psNeedsInstancing = psParsed.ReferencedSpecs.Count > 0;
            if (!TryComputePromotedLayout(vsParsed.ReferencedSpecs, out var vsLayout, out int vsStrideVec4, out int vsMaxInstances))
            {
                return null;
            }

            List<PromotedFieldLayout>? psLayout = null;
            int psStrideVec4 = 0;
            int psMaxInstances = int.MaxValue;
            if (psNeedsInstancing)
            {
                if (vsParsed.Container.OsgnChunkIndex < 0 || psParsed.Container.IsgnChunkIndex < 0)
                {
                    return null;
                }
                if (!TryComputePromotedLayout(psParsed.ReferencedSpecs, out psLayout, out psStrideVec4, out psMaxInstances))
                {
                    return null;
                }
            }

            int sharedMaxInstances = Math.Min(vsMaxInstances, psMaxInstances);
            if (sharedMaxInstances < 2)
            {
                return null;
            }

            int vsCbSlot = FindLowestFreeCbSlot(vsParsed.UsedCbSlots);
            if (vsCbSlot < 0)
            {
                return null;
            }

            int psCbSlot = -1;
            if (psNeedsInstancing)
            {
                psCbSlot = FindLowestFreeCbSlot(psParsed.UsedCbSlots);
                if (psCbSlot < 0)
                {
                    return null;
                }
            }

            int maxVsInputs = vsParsed.MajorVersion >= 5 ? 32 : 16;
            int vsInstanceIdReg = FindLowestFreeRegister(vsParsed.UsedInputRegs, maxVsInputs);
            if (vsInstanceIdReg < 0)
            {
                return null;
            }

            int varyingReg = -1;
            uint varyingTexCoordIndex = 0u;
            if (psNeedsInstancing)
            {
                var vsOsgn = vsParsed.Container.Chunks[vsParsed.Container.OsgnChunkIndex].Payload;
                var psIsgn = psParsed.Container.Chunks[psParsed.Container.IsgnChunkIndex].Payload;
                if (!TryParseSignatureEntries(vsOsgn, out var vsOutEntries, out _)
                    || !TryParseSignatureEntries(psIsgn, out var psInEntries, out _))
                {
                    return null;
                }

                int maxVaryings = Math.Min(vsParsed.MajorVersion >= 5 ? 32 : 16, psParsed.MajorVersion >= 5 ? 32 : 16);
                var usedVaryingRegs = new HashSet<int>(vsParsed.UsedOutputRegs);
                usedVaryingRegs.UnionWith(psParsed.UsedInputRegs);
                varyingReg = FindLowestFreeRegister(usedVaryingRegs, maxVaryings);
                if (varyingReg < 0)
                {
                    return null;
                }

                varyingTexCoordIndex = FindLowestUnusedTexCoordIndex(vsOsgn, vsOutEntries, psIsgn, psInEntries);
            }

            var newVsStage = RebuildSynthesizedStage(
                basePass.Vertex,
                vsParsed,
                isVertex: true,
                newCbSlot: vsCbSlot,
                layout: vsLayout,
                strideVec4: vsStrideVec4,
                maxInstances: sharedMaxInstances,
                instanceIdInputReg: vsInstanceIdReg,
                varyingReg: varyingReg,
                varyingTexCoordIndex: varyingTexCoordIndex);
            if (newVsStage == null)
            {
                return null;
            }

            ShaderPreviewStage newPsStage;
            if (psNeedsInstancing)
            {
                var rebuiltPs = RebuildSynthesizedStage(
                    basePass.Fragment,
                    psParsed,
                    isVertex: false,
                    newCbSlot: psCbSlot,
                    layout: psLayout!,
                    strideVec4: psStrideVec4,
                    maxInstances: sharedMaxInstances,
                    instanceIdInputReg: -1,
                    varyingReg: varyingReg,
                    varyingTexCoordIndex: varyingTexCoordIndex);
                if (rebuiltPs == null)
                {
                    return null;
                }
                newPsStage = rebuiltPs;
            }
            else if (psParsed.DeadMatrixSpecs.Count > 0)
            {
                newPsStage = StripDeadParamsFromStage(basePass.Fragment, psParsed.DeadMatrixSpecs);
            }
            else
            {
                newPsStage = basePass.Fragment;
            }

            return basePass with
            {
                Vertex = newVsStage,
                Fragment = newPsStage
            };
        }

        private static bool StageHasAnyInstancedArrays(ShaderPreviewStage stage)
        {
            var buffers = stage.Buffers;
            for (int i = 0; i < buffers.Length; i++)
            {
                if (buffers[i].InstancedArrays is { Length: > 0 })
                {
                    return true;
                }
            }
            return false;
        }

        private static bool TryComputePromotedLayout(
            HashSet<SynthesizableParamSpec> referenced,
            out List<PromotedFieldLayout> layout,
            out int strideVec4,
            out int maxInstances)
        {
            layout = new List<PromotedFieldLayout>(referenced.Count);
            strideVec4 = 0;
            maxInstances = 0;

            var ordered = new List<SynthesizableParamSpec>(referenced);
            ordered.Sort(static (a, b) =>
            {
                int cmp = a.CbSlot.CompareTo(b.CbSlot);
                if (cmp != 0) return cmp;
                return a.StartVec4.CompareTo(b.StartVec4);
            });

            int offsetVec4 = 0;
            for (int i = 0; i < ordered.Count; i++)
            {
                var spec = ordered[i];
                layout.Add(new PromotedFieldLayout(spec, offsetVec4, offsetVec4 * 16));
                offsetVec4 += spec.Vec4Count;
            }

            if (offsetVec4 <= 0 || offsetVec4 > D3D11MaxConstantBufferVec4s)
            {
                return false;
            }

            int strideBytes = offsetVec4 * 16;
            int maxByHw = D3D11MaxConstantBufferVec4s / offsetVec4;
            int maxByRing = CbRingMaxSliceBytes / strideBytes;
            maxInstances = Math.Min(maxByHw, maxByRing);
            if (maxInstances < 2)
            {
                return false;
            }

            strideVec4 = offsetVec4;
            return true;
        }

        private static int FindLowestFreeCbSlot(HashSet<int> usedSlots)
        {
            for (int slot = 0; slot < D3D11MaxConstantBufferSlots; slot++)
            {
                if (!usedSlots.Contains(slot))
                {
                    return slot;
                }
            }
            return -1;
        }

        private static int FindLowestFreeRegister(HashSet<int> usedRegs, int maxRegs)
        {
            for (int reg = 0; reg < maxRegs; reg++)
            {
                if (!usedRegs.Contains(reg))
                {
                    return reg;
                }
            }
            return -1;
        }

        private static uint FindLowestUnusedTexCoordIndex(
            byte[] vsOsgn,
            List<ParsedSignatureEntry> vsOutEntries,
            byte[] psIsgn,
            List<ParsedSignatureEntry> psInEntries)
        {
            var used = new HashSet<uint>();
            CollectTexCoordIndices(vsOsgn, vsOutEntries, used);
            CollectTexCoordIndices(psIsgn, psInEntries, used);
            uint idx = 0u;
            while (used.Contains(idx))
            {
                idx++;
            }
            return idx;
        }

        private static void CollectTexCoordIndices(byte[] chunk, List<ParsedSignatureEntry> entries, HashSet<uint> used)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                string name = ReadAsciiZ(chunk, (int)entries[i].NameOffset);
                if (name.Equals("TEXCOORD", StringComparison.OrdinalIgnoreCase))
                {
                    used.Add(entries[i].SemanticIndex);
                }
            }
        }

        private static bool TryClassifyPromotableParam(
            ShaderPreviewParameter param,
            int alignedBufferSize,
            bool isSrp,
            bool allowSoft,
            out string canonicalName,
            out string memberName,
            out int startVec4,
            out int vec4Count,
            out bool isTransformMatrix,
            out InstancedFieldKind fieldKind)
        {
            canonicalName = string.Empty;
            memberName = string.Empty;
            startVec4 = 0;
            vec4Count = 0;
            isTransformMatrix = false;
            fieldKind = default;

            if (param.ArraySize != 1 || param.Offset < 0 || (param.Offset & 15) != 0)
            {
                return false;
            }

            ShaderPreviewService.TryUnwrapInstancedParameterName(param.Name, out string canonical, out bool isElement0);
            if (!isElement0)
            {
                return false;
            }

            if (param.IsMatrix)
            {
                if (param.Type is not (0 or 3) || param.Rows is < 1 or > 4 || param.Columns is < 1 or > 4)
                {
                    return false;
                }
                if (!allowSoft && (param.Rows != 4 || param.Columns != 4))
                {
                    return false;
                }

                switch (canonical)
                {
                    case "_Object2World":
                    case "unity_ObjectToWorld":
                        fieldKind = InstancedFieldKind.ObjectToWorld;
                        memberName = "unity_ObjectToWorldArray";
                        break;
                    case "_World2Object":
                    case "unity_WorldToObject":
                        fieldKind = InstancedFieldKind.WorldToObject;
                        memberName = "unity_WorldToObjectArray";
                        break;
                    case "unity_MatrixPreviousM":
                        fieldKind = InstancedFieldKind.PreviousModel;
                        memberName = "unity_MatrixPreviousMArray";
                        break;
                    case "unity_MatrixPreviousMI":
                        fieldKind = InstancedFieldKind.PreviousInverseModel;
                        memberName = "unity_MatrixPreviousMIArray";
                        break;
                    case "glstate_matrix_modelview0":
                    case "unity_MatrixMV":
                        fieldKind = InstancedFieldKind.ModelView;
                        memberName = "unity_MatrixMVArray";
                        break;
                    case "glstate_matrix_transpose_modelview0":
                    case "unity_MatrixT_MV":
                        fieldKind = InstancedFieldKind.TransposeModelView;
                        memberName = "unity_MatrixT_MVArray";
                        break;
                    case "glstate_matrix_mvp":
                    case "unity_MatrixMVP":
                        fieldKind = InstancedFieldKind.ModelViewProjection;
                        memberName = "unity_MatrixMVPArray";
                        break;
                    case "glstate_matrix_invtrans_modelview0":
                    case "unity_MatrixITMV":
                        fieldKind = InstancedFieldKind.InverseTransposeModelView;
                        memberName = "unity_MatrixITMVArray";
                        break;
                    default:
                        return false;
                }

                if (param.Rows != param.Columns && !param.IsRowMajor)
                {
                    return false;
                }

                if (!TryComputeParameterByteRange(param, alignedBufferSize, out int matVec4Count, out _))
                {
                    return false;
                }
                if (matVec4Count != param.Rows)
                {
                    return false;
                }

                canonicalName = canonical;
                startVec4 = param.Offset >> 4;
                vec4Count = matVec4Count;
                isTransformMatrix = true;
                return true;
            }

            if (param.Rows != 1 || param.Columns is < 1 or > 4)
            {
                return false;
            }

            if (param.Offset + param.Columns * 4 > alignedBufferSize)
            {
                return false;
            }

            bool isRenderingLayer = canonical == "unity_RenderingLayer";
            if (param.Type is not (0 or 3) && !(isRenderingLayer && isSrp && param.Type is 1 or 5))
            {
                return false;
            }

            switch (canonical)
            {
                case "unity_WorldTransformParams":
                    fieldKind = InstancedFieldKind.WorldTransformParams;
                    memberName = "unity_WorldTransformParamsArray";
                    break;
                case "unity_RenderingLayer" when isSrp:
                    fieldKind = InstancedFieldKind.RenderingLayer;
                    memberName = "unity_RenderingLayerArray";
                    break;
                case "unity_LightmapST":
                    fieldKind = InstancedFieldKind.LightmapST;
                    memberName = "unity_LightmapSTArray";
                    break;
                case "unity_DynamicLightmapST":
                    fieldKind = InstancedFieldKind.DynamicLightmapST;
                    memberName = "unity_DynamicLightmapSTArray";
                    break;
                case "unity_SHAr":
                    fieldKind = InstancedFieldKind.ShAr;
                    memberName = "unity_SHArArray";
                    break;
                case "unity_SHAg":
                    fieldKind = InstancedFieldKind.ShAg;
                    memberName = "unity_SHAgArray";
                    break;
                case "unity_SHAb":
                    fieldKind = InstancedFieldKind.ShAb;
                    memberName = "unity_SHAbArray";
                    break;
                case "unity_SHBr":
                    fieldKind = InstancedFieldKind.ShBr;
                    memberName = "unity_SHBrArray";
                    break;
                case "unity_SHBg":
                    fieldKind = InstancedFieldKind.ShBg;
                    memberName = "unity_SHBgArray";
                    break;
                case "unity_SHBb":
                    fieldKind = InstancedFieldKind.ShBb;
                    memberName = "unity_SHBbArray";
                    break;
                case "unity_SHC":
                    fieldKind = InstancedFieldKind.ShC;
                    memberName = "unity_SHCArray";
                    break;
                case "unity_ProbesOcclusion":
                    fieldKind = InstancedFieldKind.ProbesOcclusion;
                    memberName = "unity_ProbesOcclusionArray";
                    break;
                default:
                    return false;
            }

            canonicalName = canonical;
            startVec4 = param.Offset >> 4;
            vec4Count = 1;
            isTransformMatrix = false;
            return true;
        }

        private static ParsedStageForSynthesis? TryAnalyzeStageForSynthesis(
            ShaderPreviewStage stage,
            bool isVertex,
            bool isSrp,
            bool isForwardBase,
            bool isForwardAdd,
            bool allowSoft)
        {
            if (stage.StructuredBuffers.Length != 0 && !isSrp)
            {
                return null;
            }

            if (!TryParseDxbcContainer(stage.Bytecode, out var container) || container.HasUnsupportedSignature)
            {
                return null;
            }

            var usedCbSlots = new HashSet<int>();
            var regToSpec = new Dictionary<(int CbSlot, int Vec4Reg), SynthesizableParamSpec>();
            var allCandidates = new List<SynthesizableParamSpec>();
            var promotedCbSlots = new HashSet<int>();
            var cbSlotToInfo = new Dictionary<int, CbSlotReflectionInfo>();

            var stageBuffers = GetRdefEnrichedBuffers(stage);
            for (int bi = 0; bi < stageBuffers.Length; bi++)
            {
                var buf = stageBuffers[bi];
                if (buf.Slot < 0 || buf.Slot >= D3D11MaxConstantBufferSlots)
                {
                    return null;
                }
                usedCbSlots.Add(buf.Slot);
                int alignedSize = (buf.Size + 15) & ~15;
                var parameters = buf.Parameters;
                var claimedVec4s = new Dictionary<int, int>();
                var promotedParamIndices = new HashSet<int>();

                for (int pi = 0; pi < parameters.Length; pi++)
                {
                    var param = parameters[pi];
                    if (TryClassifyPerDrawMatrix(param, alignedSize, allowSoft, isForwardAdd, out var matKind)
                        && matKind != PerDrawMatrixKind.WorldToLight)
                    {
                        if (!TryClassifyPromotableParam(param, alignedSize, isSrp, allowSoft,
                                out string canon, out string memberName, out int startVec, out int vecCount, out bool isMat, out var fieldKind))
                        {
                            return null;
                        }

                        var spec = new SynthesizableParamSpec(bi, buf.Slot, pi, param, canon, memberName, startVec, vecCount, isMat, fieldKind);
                        allCandidates.Add(spec);
                        promotedCbSlots.Add(buf.Slot);
                        promotedParamIndices.Add(pi);
                        for (int r = 0; r < vecCount; r++)
                        {
                            if (!regToSpec.TryAdd((buf.Slot, startVec + r), spec))
                            {
                                return null;
                            }
                            claimedVec4s[startVec + r] = pi;
                        }
                    }
                    else if (TryClassifyPromotableParam(param, alignedSize, isSrp, allowSoft,
                                 out string canon, out string memberName, out int startVec, out int vecCount, out bool isMat, out var fieldKind))
                    {
                        var spec = new SynthesizableParamSpec(bi, buf.Slot, pi, param, canon, memberName, startVec, vecCount, isMat, fieldKind);
                        allCandidates.Add(spec);
                        promotedCbSlots.Add(buf.Slot);
                        promotedParamIndices.Add(pi);
                        for (int r = 0; r < vecCount; r++)
                        {
                            if (!regToSpec.TryAdd((buf.Slot, startVec + r), spec))
                            {
                                return null;
                            }
                            claimedVec4s[startVec + r] = pi;
                        }
                    }
                }

                // Ensure no non-promoted parameter shares a 16-byte vector register with a promoted parameter.
                if (claimedVec4s.Count > 0)
                {
                    for (int pi = 0; pi < parameters.Length; pi++)
                    {
                        var param = parameters[pi];
                        if (!TryComputeParameterVec4Span(param, alignedSize, out int firstVec, out int lastVec))
                        {
                            return null;
                        }
                        for (int v = firstVec; v <= lastVec; v++)
                        {
                            if (claimedVec4s.TryGetValue(v, out int ownerPi) && ownerPi != pi)
                            {
                                return null;
                            }
                        }
                    }
                }

                var slotInfo = new CbSlotReflectionInfo(bi, buf.Slot, alignedSize, alignedSize >> 4, parameters, promotedParamIndices);
                if (!cbSlotToInfo.TryAdd(buf.Slot, slotInfo))
                {
                    if (claimedVec4s.Count > 0 || promotedCbSlots.Contains(buf.Slot))
                    {
                        return null;
                    }
                }

                // Keep parameter classification aligned with BuildInstancedBufferBindingPlan.
                _ = isForwardBase;
            }

            var shaderPayload = container.Chunks[container.ShaderChunkIndex].Payload;
            if (shaderPayload.Length < 8 || (shaderPayload.Length & 3) != 0)
            {
                return null;
            }

            int wordCount = shaderPayload.Length >> 2;
            var words = new uint[wordCount];
            for (int i = 0; i < wordCount; i++)
            {
                words[i] = BinaryPrimitives.ReadUInt32LittleEndian(shaderPayload.AsSpan(i << 2, 4));
            }

            uint versionToken = words[0];
            int majorVersion = (int)((versionToken >> 4) & 0xFu);
            int minorVersion = (int)(versionToken & 0xFu);
            if (majorVersion != 4 && !(majorVersion == 5 && minorVersion == 0))
            {
                return null;
            }
            if (words[1] != (uint)wordCount)
            {
                return null;
            }

            uint expectedStage = isVertex ? 1u : 0u;
            if ((versionToken >> 16) != expectedStage)
            {
                return null;
            }

            var usedInputRegs = new HashSet<int>();
            var usedOutputRegs = new HashSet<int>();
            bool hasInstanceIdInput = false;

            if (container.IsgnChunkIndex >= 0)
            {
                var isgn = container.Chunks[container.IsgnChunkIndex].Payload;
                if (!TryParseSignatureEntries(isgn, out var entries, out _))
                {
                    return null;
                }
                for (int i = 0; i < entries.Count; i++)
                {
                    usedInputRegs.Add((int)entries[i].Register);
                    if (isVertex && (entries[i].SystemValue == SynthesizedSystemValueInstanceId
                        || ReadAsciiZ(isgn, (int)entries[i].NameOffset).Equals("SV_InstanceID", StringComparison.OrdinalIgnoreCase)))
                    {
                        hasInstanceIdInput = true;
                    }
                }
            }

            if (container.OsgnChunkIndex >= 0)
            {
                var osgn = container.Chunks[container.OsgnChunkIndex].Payload;
                if (!TryParseSignatureEntries(osgn, out var entries, out _))
                {
                    return null;
                }
                for (int i = 0; i < entries.Count; i++)
                {
                    usedOutputRegs.Add((int)entries[i].Register);
                }
            }

            var dynamicIndexedCbSlots = new HashSet<int>();
            var declaredCbVec4Counts = new Dictionary<int, int>();
            var dynamicCbPositions = new List<DynamicCbOperandWordPos>();
            var referencedSpecs = new HashSet<SynthesizableParamSpec>();
            var instructions = new List<(int InstStartWord, int InstEndWord, bool IsDeclOrCustomData, List<OperandReplacement>? Replacements)>(64);
            bool hasDclTemps = false;
            int oldTempCount = 0;
            int lastDeclEndWord = 2;
            bool seenExecutable = false;
            int execInstIndex = 0;
            int maxDistinctReplacements = 0;

            int pos = 2;
            while (pos < wordCount)
            {
                uint token = words[pos];
                uint opcode = token & 0x7FFu;

                if (opcode == SynthesizedOpCustomData)
                {
                    if (pos + 2 > wordCount)
                    {
                        return null;
                    }
                    uint customClass = (token >> 11) & 0x1FFFFFu;
                    uint customLen = words[pos + 1];
                    if (customLen < 2 || pos + customLen > wordCount)
                    {
                        return null;
                    }
                    int end = pos + (int)customLen;
                    if (!seenExecutable && customClass == SynthesizedCustomDataIcb)
                    {
                        lastDeclEndWord = end;
                    }
                    instructions.Add((pos, end, IsDeclOrCustomData: true, Replacements: null));
                    pos = end;
                    continue;
                }

                int instLen = (int)((token >> 24) & 0x7Fu);
                if (instLen <= 0 || pos + instLen > wordCount)
                {
                    return null;
                }

                int instEnd = pos + instLen;
                int cursor = pos + 1;
                uint prev = token;
                while ((prev & 0x80000000u) != 0)
                {
                    if (cursor >= instEnd)
                    {
                        return null;
                    }
                    prev = words[cursor++];
                }

                if (DxbcOpcode.IsDeclaration(opcode))
                {
                    if (seenExecutable)
                    {
                        return null;
                    }

                    if (opcode == SynthesizedOpDclTemps && cursor < instEnd)
                    {
                        hasDclTemps = true;
                        oldTempCount = Math.Max(oldTempCount, (int)words[cursor]);
                    }
                    else if (opcode == SynthesizedOpDclConstantBuffer)
                    {
                        if (!TryDecodeConstantBufferDecl(words, cursor, instEnd, out int cbSlot, out int declaredVec4s))
                        {
                            return null;
                        }
                        usedCbSlots.Add(cbSlot);
                        declaredCbVec4Counts[cbSlot] = declaredVec4s;
                        if (((token >> 11) & 1u) != 0)
                        {
                            dynamicIndexedCbSlots.Add(cbSlot);
                        }
                    }
                    else if (opcode is SynthesizedOpDclInput or SynthesizedOpDclInputSgv or SynthesizedOpDclInputSiv
                             or SynthesizedOpDclInputPs or SynthesizedOpDclInputPsSgv or SynthesizedOpDclInputPsSiv)
                    {
                        if (!TryDecodeSimpleRegDecl(words, cursor, instEnd, out uint opType, out int reg, out uint dim))
                        {
                            return null;
                        }
                        if (opType == 1u)
                        {
                            if (dim != 1u)
                            {
                                return null;
                            }
                            usedInputRegs.Add(reg);
                        }
                        if (isVertex && opcode is SynthesizedOpDclInputSgv or SynthesizedOpDclInputSiv
                            && cursor + 2 < instEnd && words[instEnd - 1] == SynthesizedSystemValueInstanceId)
                        {
                            hasInstanceIdInput = true;
                        }
                    }
                    else if (opcode is SynthesizedOpDclOutput or SynthesizedOpDclOutputSgv or SynthesizedOpDclOutputSiv)
                    {
                        if (!TryDecodeSimpleRegDecl(words, cursor, instEnd, out uint opType, out int reg, out uint dim))
                        {
                            return null;
                        }
                        if (opType == 2u)
                        {
                            if (dim != 1u)
                            {
                                return null;
                            }
                            usedOutputRegs.Add(reg);
                        }
                    }

                    lastDeclEndWord = instEnd;
                    instructions.Add((pos, instEnd, IsDeclOrCustomData: true, Replacements: null));
                    pos = instEnd;
                    continue;
                }

                if (opcode == SynthesizedOpInterfaceCall)
                {
                    return null;
                }

                seenExecutable = true;
                List<OperandReplacement>? replacements = null;
                int opIndex = 0;
                while (cursor < instEnd)
                {
                    int opStart = cursor;
                    if (!TryScanOperandForSynthesis(
                            words,
                            ref cursor,
                            instEnd,
                            isNestedRelative: false,
                            promotedCbSlots,
                            cbSlotToInfo,
                            dynamicIndexedCbSlots,
                            regToSpec,
                            referencedSpecs,
                            out var replacement,
                            out bool bailOut,
                            pos,
                            execInstIndex,
                            dynamicCbPositions))
                    {
                        if (bailOut)
                        {
                            return null;
                        }
                    }
                    else if (replacement is { } rep)
                    {
                        if (opIndex == 0 && opcode != DxbcOpcode.RetC && opcode != DxbcOpcode.If && opcode != DxbcOpcode.Switch
                            && opcode != DxbcOpcode.BreakC && opcode != DxbcOpcode.ContinueC && opcode != DxbcOpcode.Discard
                            && opcode != DxbcOpcode.CallC)
                        {
                            return null;
                        }
                        replacements ??= new List<OperandReplacement>(2);
                        replacements.Add(rep with { OpStartWord = opStart, OpEndWord = cursor });
                    }
                    opIndex++;
                }

                if (replacements != null)
                {
                    var distinct = new HashSet<(int, int)>();
                    for (int r = 0; r < replacements.Count; r++)
                    {
                        distinct.Add((replacements[r].CbSlot, replacements[r].CbVec4Reg));
                    }
                    if (distinct.Count > maxDistinctReplacements)
                    {
                        maxDistinctReplacements = distinct.Count;
                    }
                }

                instructions.Add((pos, instEnd, IsDeclOrCustomData: false, Replacements: replacements));
                execInstIndex++;
                pos = instEnd;
            }

            if (!seenExecutable)
            {
                return null;
            }

            Dictionary<int, List<DynamicCbClampTarget>>? clampedOperands = null;
            int maxDistinctClamps = 0;
            if (dynamicIndexedCbSlots.Count > 0 && promotedCbSlots.Count > 0)
            {
                bool anyPromotedDynamic = false;
                foreach (int slot in dynamicIndexedCbSlots)
                {
                    if (promotedCbSlots.Contains(slot))
                    {
                        anyPromotedDynamic = true;
                        break;
                    }
                }
                if (anyPromotedDynamic
                    && !ProveDynamicCbOperandsSafe(
                        stage.Bytecode,
                        promotedCbSlots,
                        cbSlotToInfo,
                        declaredCbVec4Counts,
                        regToSpec,
                        dynamicCbPositions,
                        out clampedOperands,
                        out maxDistinctClamps))
                {
                    return null;
                }
            }

            var deadMatrixSpecs = new Dictionary<(int BufferIndex, int ParamIndex), SynthesizableParamSpec>();
            for (int i = 0; i < allCandidates.Count; i++)
            {
                var spec = allCandidates[i];
                if (!referencedSpecs.Contains(spec))
                {
                    deadMatrixSpecs[(spec.BufferIndex, spec.ParamIndex)] = spec;
                }
            }

            return new ParsedStageForSynthesis
            {
                Container = container,
                VersionToken = versionToken,
                MajorVersion = majorVersion,
                MinorVersion = minorVersion,
                Words = words,
                LastDeclEndWord = lastDeclEndWord,
                HasDclTemps = hasDclTemps,
                OldTempCount = oldTempCount,
                UsedCbSlots = usedCbSlots,
                DynamicIndexedCbSlots = dynamicIndexedCbSlots,
                UsedInputRegs = usedInputRegs,
                UsedOutputRegs = usedOutputRegs,
                HasInstanceIdInput = hasInstanceIdInput,
                RegToSpec = regToSpec,
                ReferencedSpecs = referencedSpecs,
                DeadMatrixSpecs = deadMatrixSpecs,
                AllCandidates = allCandidates,
                Instructions = instructions,
                MaxDistinctReplacementsInInst = maxDistinctReplacements,
                ClampedDynamicCbOperands = clampedOperands,
                MaxDistinctClampsInInst = maxDistinctClamps
            };
        }

        private static bool TryDecodeConstantBufferDecl(uint[] words, int cursor, int instEnd, out int slot, out int vec4Count)
        {
            slot = 0;
            vec4Count = 0;
            if (cursor + 3 > instEnd)
            {
                return false;
            }
            uint operand = words[cursor++];
            bool extended = (operand & 0x80000000u) != 0;
            uint opType = (operand >> 12) & 0xFFu;
            uint indexDim = (operand >> 20) & 0x3u;
            uint idx0Rep = (operand >> 22) & 0x7u;
            uint idx1Rep = (operand >> 25) & 0x7u;
            if (extended || opType != 8u || indexDim != 2u || idx0Rep != 0u || idx1Rep != 0u)
            {
                return false;
            }
            slot = unchecked((int)words[cursor++]);
            vec4Count = unchecked((int)words[cursor]);
            return slot >= 0;
        }

        private static bool TryDecodeSimpleRegDecl(uint[] words, int cursor, int instEnd, out uint opType, out int reg, out uint dim)
        {
            opType = 0u;
            reg = 0;
            dim = 0u;
            if (cursor >= instEnd)
            {
                return false;
            }
            uint operand = words[cursor++];
            if ((operand & 0x80000000u) != 0)
            {
                return false;
            }
            opType = (operand >> 12) & 0xFFu;
            dim = (operand >> 20) & 0x3u;
            if (opType is not (1u or 2u))
            {
                return true;
            }
            if (dim != 1u || ((operand >> 22) & 0x7u) != 0u || cursor >= instEnd)
            {
                return false;
            }
            reg = unchecked((int)words[cursor]);
            return reg >= 0;
        }

        private static bool IsSafeDynamicIndexedCbOperand(
            int cbSlot,
            bool rel1HasImmediateBase,
            uint imm1,
            uint imm1High,
            Dictionary<int, CbSlotReflectionInfo> cbSlotToInfo,
            Dictionary<(int CbSlot, int Vec4Reg), SynthesizableParamSpec> regToSpec)
        {
            if (!rel1HasImmediateBase || imm1High != 0u || imm1 >= (uint)D3D11MaxConstantBufferVec4s)
            {
                return false;
            }

            if (!cbSlotToInfo.TryGetValue(cbSlot, out var cbInfo))
            {
                return false;
            }

            int baseReg = (int)imm1;
            long baseByte = (long)baseReg * 16L;
            if (baseReg < 0 || baseByte >= cbInfo.AlignedSize || regToSpec.ContainsKey((cbSlot, baseReg)))
            {
                return false;
            }

            int matchedCount = 0;
            var parameters = cbInfo.Parameters;
            for (int pi = 0; pi < parameters.Length; pi++)
            {
                var param = parameters[pi];
                if (!TryComputeParameterVec4Span(param, cbInfo.AlignedSize, out int firstVec, out int lastVec))
                {
                    return false;
                }
                if (baseReg < firstVec || baseReg > lastVec)
                {
                    continue;
                }

                if (cbInfo.PromotedParamIndices.Contains(pi))
                {
                    return false;
                }
                if (param.ArraySize <= 1 && !param.IsMatrix && param.Rows <= 1)
                {
                    return false;
                }
                for (int v = firstVec; v <= lastVec; v++)
                {
                    if (regToSpec.ContainsKey((cbSlot, v)))
                    {
                        return false;
                    }
                }
                matchedCount++;
            }

            return matchedCount > 0;
        }

        private static Dictionary<int, UnityLightBoundsInfo>? BuildUnityLightBoundsBySlot(
            HashSet<int> promotedCbSlots,
            Dictionary<int, CbSlotReflectionInfo> cbSlotToInfo)
        {
            Dictionary<int, UnityLightBoundsInfo>? result = null;
            foreach (int slot in promotedCbSlots)
            {
                if (!cbSlotToInfo.TryGetValue(slot, out var cbInfo)) continue;
                int lightDataVec = -1;
                int lightIdxFirst = -1;
                int lightIdxLast = -1;
                var parameters = cbInfo.Parameters;
                for (int pi = 0; pi < parameters.Length; pi++)
                {
                    if (cbInfo.PromotedParamIndices.Contains(pi)) continue;
                    var p = parameters[pi];
                    ShaderPreviewService.TryUnwrapInstancedParameterName(p.Name, out string canon, out _);
                    if (canon == "unity_LightData" && !p.IsMatrix && p.Rows == 1 && p.Columns >= 2
                        && TryComputeParameterVec4Span(p, cbInfo.AlignedSize, out int ldF, out int ldL) && ldF == ldL)
                    {
                        lightDataVec = ldF;
                    }
                    else if (canon == "unity_LightIndices" && !p.IsMatrix && p.ArraySize >= 2
                             && TryComputeParameterVec4Span(p, cbInfo.AlignedSize, out int liF, out int liL) && liL > liF)
                    {
                        lightIdxFirst = liF;
                        lightIdxLast = liL;
                    }
                }
                if (lightDataVec >= 0 && lightIdxFirst >= 0)
                {
                    (result ??= new Dictionary<int, UnityLightBoundsInfo>(2))[slot] =
                        new UnityLightBoundsInfo(lightDataVec, lightIdxFirst, lightIdxLast);
                }
            }
            return result;
        }

        private static bool ProveDynamicCbOperandsSafe(
            byte[] bytecode,
            HashSet<int> promotedCbSlots,
            Dictionary<int, CbSlotReflectionInfo> cbSlotToInfo,
            Dictionary<int, int> declaredCbVec4Counts,
            Dictionary<(int CbSlot, int Vec4Reg), SynthesizableParamSpec> regToSpec,
            List<DynamicCbOperandWordPos> dynamicCbPositions,
            out Dictionary<int, List<DynamicCbClampTarget>>? clampedOperands,
            out int maxDistinctClamps)
        {
            clampedOperands = null;
            maxDistinctClamps = 0;
            var lightBoundsBySlot = BuildUnityLightBoundsBySlot(promotedCbSlots, cbSlotToInfo);
            if (!TryAnalyzeDxbcConstantBufferAccesses(bytecode, lightBoundsBySlot, out _, out var dynamicAccesses, out _))
            {
                return false;
            }

            for (int i = 0; i < dynamicAccesses.Count; i++)
            {
                var access = dynamicAccesses[i];
                if (!promotedCbSlots.Contains(access.CbSlot))
                {
                    continue;
                }
                if (!access.HasImmediateBase)
                {
                    return false;
                }
                if (!cbSlotToInfo.TryGetValue(access.CbSlot, out var cbInfo))
                {
                    return false;
                }

                ulong maxAllowedVec4Exclusive = (ulong)Math.Min(D3D11MaxConstantBufferVec4s, cbInfo.DeclaredVec4Count);
                if (declaredCbVec4Counts.TryGetValue(access.CbSlot, out int declVec4s) && declVec4s > 0)
                {
                    maxAllowedVec4Exclusive = Math.Min(maxAllowedVec4Exclusive, (ulong)declVec4s);
                }

                int minReg;
                int maxReg;
                bool needsClamp = false;
                if (access.IsProvenBounded && access.MinAbsVec4 <= access.MaxAbsVec4 && access.MaxAbsVec4 < maxAllowedVec4Exclusive)
                {
                    minReg = (int)access.MinAbsVec4;
                    maxReg = (int)access.MaxAbsVec4;
                }
                else if (access.IsLightDataYBounded
                         && access.RelReg >= 0
                         && lightBoundsBySlot != null
                         && lightBoundsBySlot.TryGetValue(access.CbSlot, out var lb)
                         && access.BaseImmediate == (uint)lb.LightIndicesFirstVec4
                         && (ulong)lb.LightIndicesLastVec4 < maxAllowedVec4Exclusive)
                {
                    minReg = lb.LightIndicesFirstVec4;
                    maxReg = lb.LightIndicesLastVec4;
                    needsClamp = true;
                }
                else
                {
                    return false;
                }

                foreach (var kvp in regToSpec)
                {
                    if (kvp.Key.CbSlot == access.CbSlot && kvp.Key.Vec4Reg >= minReg && kvp.Key.Vec4Reg <= maxReg)
                    {
                        return false;
                    }
                }

                bool covered = true;
                for (int reg = minReg; reg <= maxReg; reg++)
                {
                    bool regCoveredByNonPromoted = false;
                    var parameters = cbInfo.Parameters;
                    for (int pi = 0; pi < parameters.Length; pi++)
                    {
                        if (cbInfo.PromotedParamIndices.Contains(pi))
                        {
                            continue;
                        }
                        var param = parameters[pi];
                        if (param.ArraySize <= 1 && !param.IsMatrix && param.Rows <= 1)
                        {
                            continue;
                        }
                        if (TryComputeParameterVec4Span(param, cbInfo.AlignedSize, out int firstVec, out int lastVec)
                            && reg >= firstVec && reg <= lastVec)
                        {
                            regCoveredByNonPromoted = true;
                            break;
                        }
                    }
                    if (!regCoveredByNonPromoted)
                    {
                        covered = false;
                        break;
                    }
                }
                if (!covered)
                {
                    return false;
                }

                if (needsClamp)
                {
                    int maxOffset = maxReg - minReg;
                    bool matchedAny = false;
                    for (int p = 0; p < dynamicCbPositions.Count; p++)
                    {
                        var pos = dynamicCbPositions[p];
                        if (pos.ExecInstIndex == access.ExecInstIndex
                            && pos.CbSlot == access.CbSlot
                            && pos.BaseImmediate == access.BaseImmediate
                            && pos.RelReg == access.RelReg
                            && pos.RelComp == access.RelComp)
                        {
                            clampedOperands ??= new Dictionary<int, List<DynamicCbClampTarget>>(4);
                            if (!clampedOperands.TryGetValue(pos.InstStartWord, out var targets))
                            {
                                targets = new List<DynamicCbClampTarget>(2);
                                clampedOperands[pos.InstStartWord] = targets;
                            }
                            targets.Add(new DynamicCbClampTarget(pos.RelOpStartWord, pos.RelOpEndWord, pos.RelReg, pos.RelComp, maxOffset));
                            matchedAny = true;
                        }
                    }
                    if (!matchedAny)
                    {
                        return false;
                    }
                }
            }

            if (clampedOperands != null)
            {
                var distinct = new HashSet<(int, int, int)>();
                foreach (var kvp in clampedOperands)
                {
                    distinct.Clear();
                    var list = kvp.Value;
                    for (int i = 0; i < list.Count; i++)
                    {
                        distinct.Add((list[i].RelReg, list[i].RelComp, list[i].MaxOffset));
                    }
                    if (distinct.Count > maxDistinctClamps)
                    {
                        maxDistinctClamps = distinct.Count;
                    }
                }
            }

            return true;
        }

        internal static bool TryCollectStageCbReadInfo(byte[] bytecode, out StageCbReadInfo readInfo)
        {
            readInfo = null!;
            if (!TryAnalyzeDxbcConstantBufferAccesses(bytecode, lightBoundsBySlot: null, out var staticReads, out var dynamicAccesses, out uint declaredSlots))
            {
                return false;
            }

            var intervals = new Dictionary<int, List<Vec4Interval>>(staticReads.Count + 2);
            var unboundedSlots = new HashSet<int>();

            foreach (var kvp in staticReads)
            {
                if (!intervals.TryGetValue(kvp.Key, out var list))
                {
                    list = new List<Vec4Interval>(kvp.Value.Count);
                    intervals[kvp.Key] = list;
                }
                foreach (int reg in kvp.Value)
                {
                    list.Add(new Vec4Interval(reg, reg));
                }
            }

            for (int i = 0; i < dynamicAccesses.Count; i++)
            {
                var acc = dynamicAccesses[i];
                if (!acc.IsProvenBounded || acc.MaxAbsVec4 >= (ulong)D3D11MaxConstantBufferVec4s)
                {
                    unboundedSlots.Add(acc.CbSlot);
                    continue;
                }
                if (!intervals.TryGetValue(acc.CbSlot, out var list))
                {
                    list = new List<Vec4Interval>(2);
                    intervals[acc.CbSlot] = list;
                }
                list.Add(new Vec4Interval((int)acc.MinAbsVec4, (int)acc.MaxAbsVec4));
            }

            readInfo = new StageCbReadInfo(intervals, unboundedSlots, declaredSlots);
            return true;
        }

        private static bool TryAnalyzeDxbcConstantBufferAccesses(
            byte[] bytecode,
            Dictionary<int, UnityLightBoundsInfo>? lightBoundsBySlot,
            out Dictionary<int, HashSet<int>> staticReads,
            out List<DynamicCbAccessRecord> dynamicAccesses,
            out uint declaredSlots)
        {
            declaredSlots = 0;
            staticReads = new Dictionary<int, HashSet<int>>();
            dynamicAccesses = new List<DynamicCbAccessRecord>();
            if (bytecode is not { Length: >= 32 } || BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(0, 4)) != 0x43425844u)
            {
                return false;
            }

            DxbcProgram program;
            try
            {
                program = DxbcParser.Parse(bytecode);
            }
            catch
            {
                return false;
            }

            if (program.MajorVersion is not (4 or 5) || (program.MajorVersion == 5 && program.MinorVersion != 0))
            {
                return false;
            }

            for (int i = 0; i < program.ConstantBuffers.Count; i++)
            {
                int slot = program.ConstantBuffers[i].Slot;
                if ((uint)slot < D3D11MaxConstantBufferSlots)
                    declaredSlots |= 1u << slot;
            }

            var instructions = program.Instructions;
            var state = new DxbcRangeState();
            var ifStack = new Stack<IfControlFrame>();
            var loopStack = new Stack<LoopControlFrame>();
            var switchStack = new Stack<SwitchControlFrame>();
            int loopDepth = 0;
            bool inSwitch = false;
            int switchDepth = 0;
            int execInstIndex = 0;

            for (int idx = 0; idx < instructions.Count; idx++)
            {
                var inst = instructions[idx];
                uint op = inst.Opcode;
                if (DxbcOpcode.IsDeclaration(op) || op == DxbcOpcode.CustomData)
                {
                    continue;
                }
                if (op is DxbcOpcode.Call or DxbcOpcode.CallC or DxbcOpcode.Label or DxbcOpcode.InterfaceCall)
                {
                    return false;
                }

                int curExecIdx = execInstIndex++;

                // Collect CB accesses on all operands (including nested relatives).
                if (!state.Unreachable)
                {
                    for (int oi = 0; oi < inst.Operands.Length; oi++)
                    {
                        if (!CollectCbAccessesInOperand(inst.Operands[oi], curExecIdx, state, staticReads, dynamicAccesses))
                        {
                            return false;
                        }
                    }
                }

                switch (op)
                {
                    case DxbcOpcode.If:
                    {
                        var fact = TryExtractPredFact(inst.Operands[0], state);
                        var pre = state.Clone();
                        ifStack.Push(new IfControlFrame(pre, fact, inst.TestNonZero));
                        if (fact.Kind != CmpFactKind.None)
                        {
                            state.ApplyGuard(fact, negate: !inst.TestNonZero);
                        }
                        continue;
                    }
                    case DxbcOpcode.Else:
                    {
                        if (ifStack.Count == 0) return false;
                        var frame = ifStack.Peek();
                        frame.TrueEndState = state.Clone();
                        frame.HasElse = true;
                        state = frame.PreState.Clone();
                        if (frame.Guard.Kind != CmpFactKind.None)
                        {
                            state.ApplyGuard(frame.Guard, negate: frame.TestNonZero);
                        }
                        continue;
                    }
                    case DxbcOpcode.EndIf:
                    {
                        if (ifStack.Count == 0) return false;
                        var frame = ifStack.Pop();
                        if (frame.HasElse)
                        {
                            state = DxbcRangeState.Join(frame.TrueEndState!, state);
                        }
                        else
                        {
                            var falseEnd = frame.PreState.Clone();
                            if (frame.Guard.Kind != CmpFactKind.None)
                            {
                                falseEnd.ApplyGuard(frame.Guard, negate: frame.TestNonZero);
                            }
                            state = DxbcRangeState.Join(state, falseEnd);
                        }
                        continue;
                    }
                    case DxbcOpcode.Loop:
                    {
                        var written = CollectWrittenTempComponentsInBlock(instructions, idx, DxbcOpcode.Loop, DxbcOpcode.EndLoop);
                        state.ClearWritten(written);
                        loopStack.Push(new LoopControlFrame(state.Clone()));
                        loopDepth++;
                        continue;
                    }
                    case DxbcOpcode.EndLoop:
                    {
                        if (loopStack.Count == 0) return false;
                        var frame = loopStack.Pop();
                        state = frame.PreState.Clone();
                        state.Unreachable = false;
                        loopDepth--;
                        continue;
                    }
                    case DxbcOpcode.Switch:
                    {
                        var written = CollectWrittenTempComponentsInBlock(instructions, idx, DxbcOpcode.Switch, DxbcOpcode.EndSwitch);
                        state.ClearWritten(written);
                        switchStack.Push(new SwitchControlFrame(state.Clone()));
                        switchDepth++;
                        inSwitch = true;
                        continue;
                    }
                    case DxbcOpcode.Case:
                    case DxbcOpcode.Default:
                    {
                        if (switchStack.Count == 0) return false;
                        state = switchStack.Peek().PreState.Clone();
                        state.Unreachable = false;
                        continue;
                    }
                    case DxbcOpcode.EndSwitch:
                    {
                        if (switchStack.Count == 0) return false;
                        state = switchStack.Pop().PreState.Clone();
                        state.Unreachable = false;
                        switchDepth--;
                        inSwitch = switchDepth > 0;
                        continue;
                    }
                    case DxbcOpcode.BreakC:
                    case DxbcOpcode.ContinueC:
                    case DxbcOpcode.RetC:
                    {
                        if (!state.Unreachable && inst.Operands.Length >= 1)
                        {
                            var fact = TryExtractPredFact(inst.Operands[0], state);
                            if (fact.Kind != CmpFactKind.None)
                            {
                                state.ApplyGuard(fact, negate: inst.TestNonZero);
                            }
                        }
                        continue;
                    }
                    case DxbcOpcode.Break:
                    case DxbcOpcode.Continue:
                    case DxbcOpcode.Ret:
                    {
                        if (!inSwitch && (op == DxbcOpcode.Ret || loopDepth > 0))
                        {
                            state.Unreachable = true;
                        }
                        continue;
                    }
                }

                if (state.Unreachable)
                {
                    continue;
                }

                UpdateRangeStateForInstruction(inst, state, lightBoundsBySlot);
            }

            return true;
        }

        private static HashSet<(int Reg, int Comp)> CollectWrittenTempComponentsInBlock(
            IReadOnlyList<DxbcInstruction> instructions,
            int startIdx,
            uint openOpcode,
            uint closeOpcode)
        {
            var written = new HashSet<(int Reg, int Comp)>();
            int depth = 1;
            for (int i = startIdx + 1; i < instructions.Count && depth > 0; i++)
            {
                var inst = instructions[i];
                if (inst.Opcode == openOpcode) depth++;
                else if (inst.Opcode == closeOpcode)
                {
                    depth--;
                    if (depth == 0) break;
                }
                int destCount = inst.Opcode is DxbcOpcode.IMul or DxbcOpcode.UMul or DxbcOpcode.UDiv or DxbcOpcode.UAddC or DxbcOpcode.USubB or DxbcOpcode.SinCos or DxbcOpcode.SwapC ? 2 : 1;
                for (int d = 0; d < destCount && d < inst.Operands.Length; d++)
                {
                    var dst = inst.Operands[d];
                    if (dst.Type != DxbcOperandType.Temp || dst.Indices.Length != 1 || dst.Indices[0].IsRelative)
                    {
                        continue;
                    }
                    int reg = unchecked((int)dst.Indices[0].Immediate);
                    byte mask = dst.WriteMask;
                    for (int c = 0; c < 4; c++)
                    {
                        if ((mask & (1 << c)) != 0)
                        {
                            written.Add((reg, c));
                        }
                    }
                }
            }
            return written;
        }

        private static bool CollectCbAccessesInOperand(
            DxbcOperand op,
            int execInstIndex,
            DxbcRangeState state,
            Dictionary<int, HashSet<int>> staticReads,
            List<DynamicCbAccessRecord> dynamicAccesses)
        {
            if (op.Type == DxbcOperandType.ConstantBuffer)
            {
                if (op.Indices.Length != 2 || op.Indices[0].IsRelative)
                {
                    return false;
                }
                int cbSlot = unchecked((int)op.Indices[0].Immediate);
                var idx1 = op.Indices[1];
                if (!idx1.IsRelative)
                {
                    if (!staticReads.TryGetValue(cbSlot, out var set))
                    {
                        set = new HashSet<int>();
                        staticReads[cbSlot] = set;
                    }
                    set.Add(unchecked((int)idx1.Immediate));
                }
                else
                {
                    bool hasImmBase = idx1.Immediate != 0u || HasImmediatePlusRelative(op);
                    if (TryExtractSingleTempComponent(idx1.Relative, out int idxReg, out int idxComp))
                    {
                        var range = state.GetRange(idxReg, idxComp);
                        bool ldBounded = state.IsLightDataYBounded(idxReg, idxComp);
                        if (range.IsBounded)
                        {
                            ulong minAbs = (ulong)idx1.Immediate + range.Min;
                            ulong maxAbs = (ulong)idx1.Immediate + range.Max;
                            dynamicAccesses.Add(new DynamicCbAccessRecord(execInstIndex, cbSlot, idx1.Immediate, hasImmBase, idxReg, idxComp, minAbs, maxAbs, IsProvenBounded: true, ldBounded));
                        }
                        else
                        {
                            dynamicAccesses.Add(new DynamicCbAccessRecord(execInstIndex, cbSlot, idx1.Immediate, hasImmBase, idxReg, idxComp, 0UL, uint.MaxValue, IsProvenBounded: false, ldBounded));
                        }
                    }
                    else
                    {
                        dynamicAccesses.Add(new DynamicCbAccessRecord(execInstIndex, cbSlot, idx1.Immediate, hasImmBase, -1, -1, 0UL, uint.MaxValue, IsProvenBounded: false, IsLightDataYBounded: false));
                    }
                }
            }

            for (int d = 0; d < op.Indices.Length; d++)
            {
                if (op.Indices[d].Relative is { } rel
                    && !CollectCbAccessesInOperand(rel, execInstIndex, state, staticReads, dynamicAccesses))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool HasImmediatePlusRelative(DxbcOperand op) =>
            op.Indices.Length == 2 && op.Indices[1].IsRelative && op.Indices[1].Relative != null && op.Indices[1].Immediate != 0u;

        private static bool TryExtractSingleTempComponent(DxbcOperand? op, out int reg, out int comp)
        {
            reg = 0;
            comp = 0;
            if (op == null || op.Type != DxbcOperandType.Temp || op.Indices.Length != 1 || op.Indices[0].IsRelative || op.Negate || op.Absolute)
            {
                return false;
            }
            reg = unchecked((int)op.Indices[0].Immediate);
            if (op.SelectionMode == DxbcOperandSelectionMode.Select1)
            {
                comp = op.SwizzleX;
                return comp is >= 0 and < 4;
            }
            if (op.SelectionMode == DxbcOperandSelectionMode.Swizzle && op.SwizzleX == op.SwizzleY && op.SwizzleX == op.SwizzleZ && op.SwizzleX == op.SwizzleW)
            {
                comp = op.SwizzleX;
                return comp is >= 0 and < 4;
            }
            if (op.ComponentCount == 1)
            {
                comp = 0;
                return true;
            }
            return false;
        }

        private static CmpFact TryExtractPredFact(DxbcOperand op, DxbcRangeState state)
        {
            if (TryExtractSingleTempComponent(op, out int reg, out int comp) && state.Preds.TryGetValue((reg, comp), out var fact))
            {
                return fact;
            }
            return default;
        }

        private static UintInterval EvalOperandComponentRange(DxbcOperand op, int comp, DxbcRangeState state)
        {
            if (op.Type == DxbcOperandType.Immediate32)
            {
                if (op.ImmediateValues.Length == 1)
                {
                    return UintInterval.Const(op.ImmediateValues[0]);
                }
                if (comp >= 0 && comp < op.ImmediateValues.Length)
                {
                    return UintInterval.Const(op.ImmediateValues[comp]);
                }
                return UintInterval.Unbounded;
            }
            if (op.Type == DxbcOperandType.Temp && op.Indices.Length == 1 && !op.Indices[0].IsRelative && !op.Negate && !op.Absolute)
            {
                int srcComp = comp switch
                {
                    0 => op.SwizzleX,
                    1 => op.SwizzleY,
                    2 => op.SwizzleZ,
                    _ => op.SwizzleW
                };
                return state.GetRange(unchecked((int)op.Indices[0].Immediate), srcComp);
            }
            return UintInterval.Unbounded;
        }

        private static bool IsLightDataYOperand(
            DxbcOperand op,
            int comp,
            DxbcRangeState state,
            Dictionary<int, UnityLightBoundsInfo>? lightBoundsBySlot)
        {
            if (op.Type == DxbcOperandType.Temp && op.Indices.Length == 1 && !op.Indices[0].IsRelative && !op.Negate && !op.Absolute)
            {
                int srcComp = comp switch { 0 => op.SwizzleX, 1 => op.SwizzleY, 2 => op.SwizzleZ, _ => op.SwizzleW };
                return state.IsLightDataYBounded(unchecked((int)op.Indices[0].Immediate), srcComp);
            }
            if (lightBoundsBySlot != null
                && op.Type == DxbcOperandType.ConstantBuffer
                && op.Indices.Length == 2
                && !op.Indices[0].IsRelative
                && !op.Indices[1].IsRelative
                && !op.Negate
                && !op.Absolute)
            {
                int cbSlot = unchecked((int)op.Indices[0].Immediate);
                int vecReg = unchecked((int)op.Indices[1].Immediate);
                int srcComp = comp switch { 0 => op.SwizzleX, 1 => op.SwizzleY, 2 => op.SwizzleZ, _ => op.SwizzleW };
                if (srcComp == 1 && lightBoundsBySlot.TryGetValue(cbSlot, out var lb) && lb.LightDataVec4 == vecReg)
                {
                    return true;
                }
            }
            return false;
        }

        private static void UpdateRangeStateForInstruction(
            DxbcInstruction inst,
            DxbcRangeState state,
            Dictionary<int, UnityLightBoundsInfo>? lightBoundsBySlot)
        {
            var ops = inst.Operands;
            if (ops.Length == 0)
            {
                return;
            }

            uint opcode = inst.Opcode;
            int destCount = opcode is DxbcOpcode.IMul or DxbcOpcode.UMul or DxbcOpcode.UDiv or DxbcOpcode.UAddC or DxbcOpcode.USubB or DxbcOpcode.SinCos or DxbcOpcode.SwapC ? 2 : 1;

            if (opcode is DxbcOpcode.ULt or DxbcOpcode.UGe or DxbcOpcode.ILt or DxbcOpcode.IGe or DxbcOpcode.IEq or DxbcOpcode.INe
                && ops.Length >= 3 && ops[0].Type == DxbcOperandType.Temp && ops[0].Indices.Length == 1 && !ops[0].Indices[0].IsRelative)
            {
                int dstReg = unchecked((int)ops[0].Indices[0].Immediate);
                Span<CmpFact> facts = stackalloc CmpFact[4];
                byte mask = ops[0].WriteMask;
                for (int c = 0; c < 4; c++)
                {
                    if ((mask & (1 << c)) == 0) continue;
                    facts[c] = BuildCmpFact(opcode, ops[1], ops[2], c, state, lightBoundsBySlot);
                }
                for (int c = 0; c < 4; c++)
                {
                    if ((mask & (1 << c)) != 0)
                    {
                        state.SetPred(dstReg, c, facts[c]);
                    }
                }
                return;
            }

            if (opcode is DxbcOpcode.IMul or DxbcOpcode.UMul && ops.Length >= 4)
            {
                if (ops[0].Type == DxbcOperandType.Temp && ops[0].Indices.Length == 1 && !ops[0].Indices[0].IsRelative)
                {
                    int hiReg = unchecked((int)ops[0].Indices[0].Immediate);
                    for (int c = 0; c < 4; c++)
                    {
                        if ((ops[0].WriteMask & (1 << c)) != 0) state.SetUnbounded(hiReg, c);
                    }
                }
                if (ops[1].Type == DxbcOperandType.Temp && ops[1].Indices.Length == 1 && !ops[1].Indices[0].IsRelative)
                {
                    int loReg = unchecked((int)ops[1].Indices[0].Immediate);
                    Span<UintInterval> results = stackalloc UintInterval[4];
                    byte mask = ops[1].WriteMask;
                    for (int c = 0; c < 4; c++)
                    {
                        if ((mask & (1 << c)) == 0) continue;
                        var a = EvalOperandComponentRange(ops[2], c, state);
                        var b = EvalOperandComponentRange(ops[3], c, state);
                        results[c] = (a.IsBounded && b.IsBounded && (ulong)a.Max * b.Max <= uint.MaxValue)
                            ? UintInterval.Range(a.Min * b.Min, a.Max * b.Max)
                            : UintInterval.Unbounded;
                    }
                    for (int c = 0; c < 4; c++)
                    {
                        if ((mask & (1 << c)) != 0) state.SetRange(loReg, c, results[c]);
                    }
                }
                return;
            }

            if (ops[0].Type != DxbcOperandType.Temp || ops[0].Indices.Length != 1 || ops[0].Indices[0].IsRelative)
            {
                for (int d = 0; d < destCount && d < ops.Length; d++)
                {
                    var dst = ops[d];
                    if (dst.Type == DxbcOperandType.Temp && dst.Indices.Length == 1 && !dst.Indices[0].IsRelative)
                    {
                        int r = unchecked((int)dst.Indices[0].Immediate);
                        for (int c = 0; c < 4; c++)
                        {
                            if ((dst.WriteMask & (1 << c)) != 0) state.SetUnbounded(r, c);
                        }
                    }
                }
                return;
            }

            int targetReg = unchecked((int)ops[0].Indices[0].Immediate);
            byte writeMask = ops[0].WriteMask;
            Span<UintInterval> newRanges = stackalloc UintInterval[4];
            Span<bool> newLightDataY = stackalloc bool[4];
            Span<CmpFact> newPreds = stackalloc CmpFact[4];
            bool copyPred = opcode == DxbcOpcode.Mov && ops.Length >= 2;

            for (int c = 0; c < 4; c++)
            {
                if ((writeMask & (1 << c)) == 0) continue;
                newRanges[c] = opcode switch
                {
                    DxbcOpcode.Mov when ops.Length >= 2 => EvalOperandComponentRange(ops[1], c, state),
                    DxbcOpcode.And when ops.Length >= 3 => EvalAndRange(EvalOperandComponentRange(ops[1], c, state), EvalOperandComponentRange(ops[2], c, state)),
                    DxbcOpcode.UMin when ops.Length >= 3 => UintInterval.Range(
                        Math.Min(EvalOperandComponentRange(ops[1], c, state).Min, EvalOperandComponentRange(ops[2], c, state).Min),
                        Math.Min(EvalOperandComponentRange(ops[1], c, state).Max, EvalOperandComponentRange(ops[2], c, state).Max)),
                    DxbcOpcode.UMax when ops.Length >= 3 => EvalUMaxRange(EvalOperandComponentRange(ops[1], c, state), EvalOperandComponentRange(ops[2], c, state)),
                    DxbcOpcode.UShr when ops.Length >= 3 => EvalUShrRange(EvalOperandComponentRange(ops[1], c, state), EvalOperandComponentRange(ops[2], c, state)),
                    DxbcOpcode.IShl when ops.Length >= 3 => EvalIShlRange(EvalOperandComponentRange(ops[1], c, state), EvalOperandComponentRange(ops[2], c, state)),
                    DxbcOpcode.IAdd when ops.Length >= 3 => EvalIAddRange(EvalOperandComponentRange(ops[1], c, state), EvalOperandComponentRange(ops[2], c, state)),
                    DxbcOpcode.IMad or DxbcOpcode.UMad when ops.Length >= 4 => EvalIMadRange(
                        EvalOperandComponentRange(ops[1], c, state),
                        EvalOperandComponentRange(ops[2], c, state),
                        EvalOperandComponentRange(ops[3], c, state)),
                    DxbcOpcode.UBfe when ops.Length >= 4 => EvalUBfeRange(EvalOperandComponentRange(ops[1], c, state)),
                    DxbcOpcode.MovC when ops.Length >= 4 => EvalMovCRange(ops[1], ops[2], ops[3], c, state),
                    _ => UintInterval.Unbounded
                };
                newLightDataY[c] = opcode switch
                {
                    DxbcOpcode.Mov or DxbcOpcode.FtoI or DxbcOpcode.FtoU when ops.Length >= 2
                        => IsLightDataYOperand(ops[1], c, state, lightBoundsBySlot),
                    DxbcOpcode.Min or DxbcOpcode.UMin or DxbcOpcode.And when ops.Length >= 3
                        => IsLightDataYOperand(ops[1], c, state, lightBoundsBySlot) || IsLightDataYOperand(ops[2], c, state, lightBoundsBySlot),
                    DxbcOpcode.UShr when ops.Length >= 3
                        => IsLightDataYOperand(ops[1], c, state, lightBoundsBySlot),
                    _ => false
                };
                if (copyPred && ops[1].Type == DxbcOperandType.Temp && ops[1].Indices.Length == 1 && !ops[1].Indices[0].IsRelative && !ops[1].Negate && !ops[1].Absolute)
                {
                    int srcComp = c switch { 0 => ops[1].SwizzleX, 1 => ops[1].SwizzleY, 2 => ops[1].SwizzleZ, _ => ops[1].SwizzleW };
                    state.Preds.TryGetValue((unchecked((int)ops[1].Indices[0].Immediate), srcComp), out newPreds[c]);
                }
            }

            for (int c = 0; c < 4; c++)
            {
                if ((writeMask & (1 << c)) == 0) continue;
                if (newPreds[c].Kind != CmpFactKind.None)
                {
                    state.SetPred(targetReg, c, newPreds[c]);
                }
                else
                {
                    state.SetRange(targetReg, c, newRanges[c], newLightDataY[c]);
                }
            }
        }

        private static CmpFact BuildCmpFact(
            uint opcode,
            DxbcOperand lhs,
            DxbcOperand rhs,
            int comp,
            DxbcRangeState state,
            Dictionary<int, UnityLightBoundsInfo>? lightBoundsBySlot)
        {
            var rRange = EvalOperandComponentRange(rhs, comp, state);
            if (rRange.IsBounded && rRange.Min == rRange.Max && TryExtractComponentForCmp(lhs, comp, out int lReg, out int lComp))
            {
                var kind = opcode switch
                {
                    DxbcOpcode.ULt => CmpFactKind.ULt,
                    DxbcOpcode.UGe => CmpFactKind.UGe,
                    DxbcOpcode.ILt => CmpFactKind.ILt,
                    DxbcOpcode.IGe => CmpFactKind.IGe,
                    DxbcOpcode.IEq => CmpFactKind.IEq,
                    DxbcOpcode.INe => CmpFactKind.INe,
                    _ => CmpFactKind.None
                };
                return kind != CmpFactKind.None ? new CmpFact(lReg, lComp, kind, rRange.Min) : default;
            }
            if (IsLightDataYOperand(rhs, comp, state, lightBoundsBySlot) && TryExtractComponentForCmp(lhs, comp, out int ldLReg, out int ldLComp))
            {
                var kind = opcode switch
                {
                    DxbcOpcode.ULt => CmpFactKind.ULt,
                    DxbcOpcode.UGe => CmpFactKind.UGe,
                    DxbcOpcode.ILt => CmpFactKind.ILt,
                    DxbcOpcode.IGe => CmpFactKind.IGe,
                    _ => CmpFactKind.None
                };
                return kind != CmpFactKind.None ? new CmpFact(ldLReg, ldLComp, kind, 0u, RhsIsLightDataY: true) : default;
            }
            var lRange = EvalOperandComponentRange(lhs, comp, state);
            if (lRange.IsBounded && lRange.Min == lRange.Max && TryExtractComponentForCmp(rhs, comp, out int rReg, out int rComp))
            {
                uint c = lRange.Min;
                return opcode switch
                {
                    DxbcOpcode.ULt => c < uint.MaxValue ? new CmpFact(rReg, rComp, CmpFactKind.UGe, c + 1u) : default,
                    DxbcOpcode.UGe => c > 0u ? new CmpFact(rReg, rComp, CmpFactKind.ULt, c) : default,
                    DxbcOpcode.IEq => new CmpFact(rReg, rComp, CmpFactKind.IEq, c),
                    DxbcOpcode.INe => new CmpFact(rReg, rComp, CmpFactKind.INe, c),
                    _ => default
                };
            }
            return default;
        }

        private static bool TryExtractComponentForCmp(DxbcOperand op, int comp, out int reg, out int srcComp)
        {
            reg = 0;
            srcComp = 0;
            if (op.Type != DxbcOperandType.Temp || op.Indices.Length != 1 || op.Indices[0].IsRelative || op.Negate || op.Absolute)
            {
                return false;
            }
            reg = unchecked((int)op.Indices[0].Immediate);
            srcComp = comp switch { 0 => op.SwizzleX, 1 => op.SwizzleY, 2 => op.SwizzleZ, _ => op.SwizzleW };
            return srcComp is >= 0 and < 4;
        }

        private static UintInterval EvalAndRange(UintInterval a, UintInterval b)
        {
            uint maxA = a.IsBounded ? a.Max : uint.MaxValue;
            uint maxB = b.IsBounded ? b.Max : uint.MaxValue;
            uint max = Math.Min(maxA, maxB);
            return max < uint.MaxValue ? UintInterval.Range(0u, max) : UintInterval.Unbounded;
        }

        private static UintInterval EvalUMaxRange(UintInterval a, UintInterval b) =>
            a.IsBounded && b.IsBounded ? UintInterval.Range(Math.Max(a.Min, b.Min), Math.Max(a.Max, b.Max)) : UintInterval.Unbounded;

        private static UintInterval EvalUShrRange(UintInterval a, UintInterval shift)
        {
            if (!shift.IsBounded || shift.Min != shift.Max) return UintInterval.Unbounded;
            int s = (int)(shift.Min & 31u);
            return UintInterval.Range(a.Min >> s, a.Max >> s);
        }

        private static UintInterval EvalIShlRange(UintInterval a, UintInterval shift)
        {
            if (!a.IsBounded || !shift.IsBounded || shift.Min != shift.Max) return UintInterval.Unbounded;
            int s = (int)(shift.Min & 31u);
            if (((ulong)a.Max << s) > uint.MaxValue) return UintInterval.Unbounded;
            return UintInterval.Range(a.Min << s, a.Max << s);
        }

        private static UintInterval EvalIAddRange(UintInterval a, UintInterval b)
        {
            if (!a.IsBounded || !b.IsBounded)
            {
                if (a.IsBounded && b.Min == b.Max)
                {
                    int delta = unchecked((int)b.Min);
                    if (delta < 0 && a.Min >= (uint)(-(long)delta))
                    {
                        uint sub = (uint)(-(long)delta);
                        return UintInterval.Range(a.Min - sub, a.Max - sub);
                    }
                }
                return UintInterval.Unbounded;
            }
            if ((ulong)a.Max + b.Max <= uint.MaxValue)
            {
                return UintInterval.Range(a.Min + b.Min, a.Max + b.Max);
            }
            if (b.Min == b.Max)
            {
                int delta = unchecked((int)b.Min);
                if (delta < 0 && a.Min >= (uint)(-(long)delta))
                {
                    uint sub = (uint)(-(long)delta);
                    return UintInterval.Range(a.Min - sub, a.Max - sub);
                }
            }
            if (a.Min == a.Max)
            {
                int delta = unchecked((int)a.Min);
                if (delta < 0 && b.Min >= (uint)(-(long)delta))
                {
                    uint sub = (uint)(-(long)delta);
                    return UintInterval.Range(b.Min - sub, b.Max - sub);
                }
            }
            return UintInterval.Unbounded;
        }

        private static UintInterval EvalIMadRange(UintInterval a, UintInterval b, UintInterval c)
        {
            if (!a.IsBounded || !b.IsBounded) return UintInterval.Unbounded;
            ulong prodMax = (ulong)a.Max * b.Max;
            if (prodMax > uint.MaxValue) return UintInterval.Unbounded;
            return EvalIAddRange(UintInterval.Range(a.Min * b.Min, (uint)prodMax), c);
        }

        private static UintInterval EvalUBfeRange(UintInterval width)
        {
            if (!width.IsBounded || width.Min != width.Max) return UintInterval.Unbounded;
            int w = (int)(width.Min & 31u);
            return w == 0 ? UintInterval.Const(0u) : UintInterval.Range(0u, (1u << w) - 1u);
        }

        private static UintInterval EvalMovCRange(DxbcOperand cond, DxbcOperand trueOp, DxbcOperand falseOp, int comp, DxbcRangeState state)
        {
            var trueState = state;
            var falseState = state;
            if (TryExtractComponentForCmp(cond, comp, out int cReg, out int cComp) && state.Preds.TryGetValue((cReg, cComp), out var fact))
            {
                trueState = state.Clone();
                trueState.ApplyGuard(fact, negate: false);
                falseState = state.Clone();
                falseState.ApplyGuard(fact, negate: true);
            }
            var tRange = EvalOperandComponentRange(trueOp, comp, trueState);
            var fRange = EvalOperandComponentRange(falseOp, comp, falseState);
            if (trueState.Unreachable) return fRange;
            if (falseState.Unreachable) return tRange;
            return UintInterval.Join(tRange, fRange);
        }

        private static bool TryScanOperandForSynthesis(
            uint[] words,
            ref int cursor,
            int limit,
            bool isNestedRelative,
            HashSet<int> promotedCbSlots,
            Dictionary<int, CbSlotReflectionInfo> cbSlotToInfo,
            HashSet<int> dynamicIndexedCbSlots,
            Dictionary<(int CbSlot, int Vec4Reg), SynthesizableParamSpec> regToSpec,
            HashSet<SynthesizableParamSpec> referencedSpecs,
            out OperandReplacement? replacement,
            out bool bailOut,
            int instStartWord = 0,
            int execInstIndex = 0,
            List<DynamicCbOperandWordPos>? dynamicCbPositions = null)
        {
            replacement = null;
            bailOut = false;
            if (cursor >= limit)
            {
                bailOut = true;
                return false;
            }

            uint token = words[cursor++];
            uint numCompCode = token & 0x3u;
            int compCount = numCompCode switch
            {
                0 => 0,
                1 => 1,
                2 => 4,
                _ => -1
            };
            if (compCount < 0)
            {
                bailOut = true;
                return false;
            }

            uint opType = (token >> 12) & 0xFFu;
            int indexDim = (int)((token >> 20) & 0x3u);

            int extModStart = cursor;
            int extModCount = 0;
            bool extended = (token & 0x80000000u) != 0;
            while (extended)
            {
                if (cursor >= limit)
                {
                    bailOut = true;
                    return false;
                }
                uint ext = words[cursor++];
                extModCount++;
                extended = (ext & 0x80000000u) != 0;
            }

            if (opType == 4u) // Immediate32
            {
                int immWords = compCount == 4 ? 4 : 1;
                if (cursor + immWords > limit)
                {
                    bailOut = true;
                    return false;
                }
                cursor += immWords;
            }
            else if (opType == 5u) // Immediate64
            {
                int immWords = compCount == 4 ? 8 : 2;
                if (cursor + immWords > limit)
                {
                    bailOut = true;
                    return false;
                }
                cursor += immWords;
            }

            uint imm0 = 0u, imm1 = 0u, imm1High = 0u;
            bool rel0 = false, rel1 = false, rel1HasImmBase = false;
            int rel1StartWord = -1, rel1EndWord = -1;
            for (int dim = 0; dim < indexDim; dim++)
            {
                uint rep = (token >> (22 + dim * 3)) & 0x7u;
                switch (rep)
                {
                    case 0u:
                        if (cursor >= limit)
                        {
                            bailOut = true;
                            return false;
                        }
                        if (dim == 0) imm0 = words[cursor];
                        else if (dim == 1) imm1 = words[cursor];
                        cursor++;
                        break;
                    case 1u:
                        if (cursor + 2 > limit)
                        {
                            bailOut = true;
                            return false;
                        }
                        if (dim == 0) imm0 = words[cursor];
                        else if (dim == 1) { imm1 = words[cursor]; imm1High = words[cursor + 1]; }
                        cursor += 2;
                        break;
                    case 2u:
                        if (dim == 0) rel0 = true;
                        else if (dim == 1) { rel1 = true; rel1HasImmBase = false; rel1StartWord = cursor; }
                        TryScanOperandForSynthesis(words, ref cursor, limit, isNestedRelative: true, promotedCbSlots, cbSlotToInfo, dynamicIndexedCbSlots, regToSpec, referencedSpecs, out _, out bool nestedBail2, instStartWord, execInstIndex, dynamicCbPositions);
                        if (dim == 1) rel1EndWord = cursor;
                        if (nestedBail2)
                        {
                            bailOut = true;
                            return false;
                        }
                        break;
                    case 3u:
                        if (cursor >= limit)
                        {
                            bailOut = true;
                            return false;
                        }
                        if (dim == 0) { imm0 = words[cursor]; rel0 = true; }
                        else if (dim == 1) { imm1 = words[cursor]; imm1High = 0u; rel1 = true; rel1HasImmBase = true; }
                        cursor++;
                        if (dim == 1) rel1StartWord = cursor;
                        TryScanOperandForSynthesis(words, ref cursor, limit, isNestedRelative: true, promotedCbSlots, cbSlotToInfo, dynamicIndexedCbSlots, regToSpec, referencedSpecs, out _, out bool nestedBail3, instStartWord, execInstIndex, dynamicCbPositions);
                        if (dim == 1) rel1EndWord = cursor;
                        if (nestedBail3)
                        {
                            bailOut = true;
                            return false;
                        }
                        break;
                    case 4u:
                        if (cursor + 2 > limit)
                        {
                            bailOut = true;
                            return false;
                        }
                        if (dim == 0) { imm0 = words[cursor]; rel0 = true; }
                        else if (dim == 1) { imm1 = words[cursor]; imm1High = words[cursor + 1]; rel1 = true; rel1HasImmBase = true; }
                        cursor += 2;
                        if (dim == 1) rel1StartWord = cursor;
                        TryScanOperandForSynthesis(words, ref cursor, limit, isNestedRelative: true, promotedCbSlots, cbSlotToInfo, dynamicIndexedCbSlots, regToSpec, referencedSpecs, out _, out bool nestedBail4, instStartWord, execInstIndex, dynamicCbPositions);
                        if (dim == 1) rel1EndWord = cursor;
                        if (nestedBail4)
                        {
                            bailOut = true;
                            return false;
                        }
                        break;
                    default:
                        bailOut = true;
                        return false;
                }
            }

            if (opType == 8u) // ConstantBuffer
            {
                if (indexDim != 2 || rel0)
                {
                    bailOut = true;
                    return false;
                }

                int cbSlot = unchecked((int)imm0);
                if (rel1)
                {
                    dynamicIndexedCbSlots.Add(cbSlot);
                    if (promotedCbSlots.Contains(cbSlot))
                    {
                        if (!IsSafeDynamicIndexedCbOperand(cbSlot, rel1HasImmBase, imm1, imm1High, cbSlotToInfo, regToSpec))
                        {
                            bailOut = true;
                            return false;
                        }
                        if (dynamicCbPositions != null && rel1EndWord - rel1StartWord == 2
                            && (words[rel1StartWord] & 0x80000000u) == 0u
                            && ((words[rel1StartWord] >> 12) & 0xFFu) == 0u
                            && ((words[rel1StartWord] >> 20) & 0x3u) == 1u
                            && ((words[rel1StartWord] >> 22) & 0x7u) == 0u)
                        {
                            uint relTok = words[rel1StartWord];
                            uint selMode = (relTok >> 2) & 0x3u;
                            if (selMode == 2u || (relTok & 0x3u) == 1u)
                            {
                                int relComp = selMode == 2u ? (int)((relTok >> 4) & 0x3u) : 0;
                                dynamicCbPositions.Add(new DynamicCbOperandWordPos(
                                    instStartWord, execInstIndex, rel1StartWord, rel1EndWord,
                                    cbSlot, imm1, unchecked((int)words[rel1StartWord + 1]), relComp));
                            }
                        }
                    }
                    return false;
                }

                int vecReg = unchecked((int)imm1);
                if (regToSpec.TryGetValue((cbSlot, vecReg), out var spec))
                {
                    if (isNestedRelative || numCompCode != 2u)
                    {
                        bailOut = true;
                        return false;
                    }
                    referencedSpecs.Add(spec);
                    replacement = new OperandReplacement(0, 0, token, extModStart, extModCount, cbSlot, vecReg, DestVec4Offset: 0);
                    return true;
                }
            }

            return false;
        }

        private static ShaderPreviewStage StripDeadParamsFromStage(
            ShaderPreviewStage stage,
            Dictionary<(int BufferIndex, int ParamIndex), SynthesizableParamSpec> deadSpecs)
        {
            var newBuffers = (ShaderPreviewBuffer[])stage.Buffers.Clone();
            for (int bi = 0; bi < newBuffers.Length; bi++)
            {
                var origBuf = newBuffers[bi];
                List<ShaderPreviewParameter>? kept = null;
                var parameters = origBuf.Parameters;
                for (int pi = 0; pi < parameters.Length; pi++)
                {
                    if (deadSpecs.ContainsKey((bi, pi)))
                    {
                        if (kept == null)
                        {
                            kept = new List<ShaderPreviewParameter>(parameters.Length - 1);
                            for (int prev = 0; prev < pi; prev++)
                            {
                                kept.Add(parameters[prev]);
                            }
                        }
                        continue;
                    }
                    kept?.Add(parameters[pi]);
                }

                if (kept != null)
                {
                    newBuffers[bi] = origBuf with
                    {
                        Parameters = kept.Count == 0 ? Array.Empty<ShaderPreviewParameter>() : kept.ToArray()
                    };
                }
            }

            return stage with { Buffers = newBuffers };
        }

        private static ShaderPreviewStage? RebuildSynthesizedStage(
            ShaderPreviewStage stage,
            ParsedStageForSynthesis parsed,
            bool isVertex,
            int newCbSlot,
            List<PromotedFieldLayout> layout,
            int strideVec4,
            int maxInstances,
            int instanceIdInputReg,
            int varyingReg,
            uint varyingTexCoordIndex)
        {
            bool forwardToPs = isVertex && varyingReg >= 0;
            int rInstIdx = parsed.OldTempCount;
            int rLoadBase = rInstIdx + 1;
            int rClampBase = rLoadBase + Math.Max(1, parsed.MaxDistinctReplacementsInInst);
            int newTempCount = rClampBase + parsed.MaxDistinctClampsInInst;
            if (newTempCount > D3D11MaxTempRegisters)
            {
                return null;
            }

            var specToDestVec4 = new Dictionary<(int CbSlot, int Vec4Reg), int>(strideVec4);
            var removedParams = new HashSet<(int BufferIndex, int ParamIndex)>();
            foreach (var kvp in parsed.DeadMatrixSpecs)
            {
                removedParams.Add(kvp.Key);
            }
            for (int i = 0; i < layout.Count; i++)
            {
                var entry = layout[i];
                var spec = entry.Spec;
                removedParams.Add((spec.BufferIndex, spec.ParamIndex));
                for (int r = 0; r < spec.Vec4Count; r++)
                {
                    specToDestVec4[(spec.CbSlot, spec.StartVec4 + r)] = entry.DestBaseVec4 + r;
                }
            }

            var origWords = parsed.Words;
            var outWords = new List<uint>(origWords.Length + 64 + parsed.Instructions.Count * 2);
            outWords.Add(parsed.VersionToken);
            outWords.Add(0u); // Placeholder for total word count.

            for (int i = 0; i < parsed.Instructions.Count; i++)
            {
                var inst = parsed.Instructions[i];
                if (!inst.IsDeclOrCustomData)
                {
                    break;
                }
                uint opcode = origWords[inst.InstStartWord] & 0x7FFu;
                if (opcode == SynthesizedOpDclTemps)
                {
                    continue;
                }
                for (int w = inst.InstStartWord; w < inst.InstEndWord; w++)
                {
                    outWords.Add(origWords[w]);
                }
            }

            int totalCbVec4s = maxInstances * strideVec4;
            // dcl_constantbuffer cbK[totalCbVec4s], dynamicIndexed
            outWords.Add(SynthesizedOpDclConstantBuffer | (1u << 11) | (4u << 24));
            outWords.Add(0x00208E46u);
            outWords.Add((uint)newCbSlot);
            outWords.Add((uint)totalCbVec4s);

            if (isVertex)
            {
                // dcl_input_sgv vInstId.x, instance_id
                outWords.Add(SynthesizedOpDclInputSgv | (4u << 24));
                outWords.Add(0x00101012u);
                outWords.Add((uint)instanceIdInputReg);
                outWords.Add(SynthesizedSystemValueInstanceId);

                if (forwardToPs)
                {
                    // dcl_output oVarying.x
                    outWords.Add(SynthesizedOpDclOutput | (3u << 24));
                    outWords.Add(0x00102012u);
                    outWords.Add((uint)varyingReg);
                }
            }
            else
            {
                // dcl_input_ps constant vVarying.x
                outWords.Add(SynthesizedOpDclInputPs | (1u << 11) | (3u << 24));
                outWords.Add(0x00101012u);
                outWords.Add((uint)varyingReg);
            }

            // dcl_temps newTempCount (always emitted last among declarations)
            outWords.Add(SynthesizedOpDclTemps | (2u << 24));
            outWords.Add((uint)newTempCount);

            int instIdSourceReg = isVertex ? instanceIdInputReg : varyingReg;
            // imul null, rInstIdx.x, vIdSrc.x, l(strideVec4)
            outWords.Add(SynthesizedOpIMul | (8u << 24));
            outWords.Add(0x0000D000u);
            outWords.Add(0x00100012u);
            outWords.Add((uint)rInstIdx);
            outWords.Add(0x0010100Au);
            outWords.Add((uint)instIdSourceReg);
            outWords.Add(0x00004001u);
            outWords.Add((uint)strideVec4);

            if (forwardToPs)
            {
                // mov oVarying.x, vInstId.x
                outWords.Add(SynthesizedOpMov | (5u << 24));
                outWords.Add(0x00102012u);
                outWords.Add((uint)varyingReg);
                outWords.Add(0x0010100Au);
                outWords.Add((uint)instanceIdInputReg);
            }

            var loadScratch = new Dictionary<(int CbSlot, int CbVec4Reg), int>(4);
            var clampScratch = new Dictionary<(int RelReg, int RelComp, int MaxOffset), int>(4);
            var clampWordPatches = new Dictionary<int, int>(4);
            var rewrittenInst = new List<uint>(32);

            for (int i = 0; i < parsed.Instructions.Count; i++)
            {
                var inst = parsed.Instructions[i];
                if (inst.IsDeclOrCustomData)
                {
                    if (inst.InstStartWord >= parsed.LastDeclEndWord)
                    {
                        for (int w = inst.InstStartWord; w < inst.InstEndWord; w++)
                        {
                            outWords.Add(origWords[w]);
                        }
                    }
                    continue;
                }

                List<DynamicCbClampTarget>? clampTargets = null;
                parsed.ClampedDynamicCbOperands?.TryGetValue(inst.InstStartWord, out clampTargets);
                var replacements = inst.Replacements;
                if ((replacements == null || replacements.Count == 0) && (clampTargets == null || clampTargets.Count == 0))
                {
                    for (int w = inst.InstStartWord; w < inst.InstEndWord; w++)
                    {
                        outWords.Add(origWords[w]);
                    }
                    continue;
                }

                clampScratch.Clear();
                clampWordPatches.Clear();
                if (clampTargets != null)
                {
                    for (int c = 0; c < clampTargets.Count; c++)
                    {
                        var ct = clampTargets[c];
                        var key = (ct.RelReg, ct.RelComp, ct.MaxOffset);
                        if (!clampScratch.TryGetValue(key, out int clampReg))
                        {
                            clampReg = rClampBase + clampScratch.Count;
                            clampScratch[key] = clampReg;
                            // umin rClamp.x, rOrig.comp, l(maxOffset)
                            outWords.Add(DxbcOpcode.UMin | (7u << 24));
                            outWords.Add(0x00100012u);
                            outWords.Add((uint)clampReg);
                            outWords.Add(0x0010000Au | ((uint)ct.RelComp << 4));
                            outWords.Add((uint)ct.RelReg);
                            outWords.Add(0x00004001u);
                            outWords.Add((uint)ct.MaxOffset);
                        }
                        clampWordPatches[ct.RelOpStartWord] = clampReg;
                    }
                }

                loadScratch.Clear();
                if (replacements != null)
                {
                    for (int r = 0; r < replacements.Count; r++)
                    {
                        var rep = replacements[r];
                        var key = (rep.CbSlot, rep.CbVec4Reg);
                        if (!loadScratch.TryGetValue(key, out int loadReg))
                        {
                            loadReg = rLoadBase + loadScratch.Count;
                            loadScratch[key] = loadReg;
                            int destVec4 = specToDestVec4[key];

                            // mov rLoad.xyzw, cbK[rInstIdx.x + destVec4].xyzw
                            outWords.Add(SynthesizedOpMov | (8u << 24));
                            outWords.Add(0x001000F2u);
                            outWords.Add((uint)loadReg);
                            outWords.Add(0x06208E46u);
                            outWords.Add((uint)newCbSlot);
                            outWords.Add((uint)destVec4);
                            outWords.Add(0x0010000Au);
                            outWords.Add((uint)rInstIdx);
                        }
                    }
                }

                rewrittenInst.Clear();
                int srcCursor = inst.InstStartWord;
                int repIdx = 0;
                while (srcCursor < inst.InstEndWord)
                {
                    if (replacements != null && repIdx < replacements.Count && srcCursor == replacements[repIdx].OpStartWord)
                    {
                        var rep = replacements[repIdx++];
                        int loadReg = loadScratch[(rep.CbSlot, rep.CbVec4Reg)];
                        uint newOpToken = (rep.OrigToken & ~((0xFFu << 12) | (0x3u << 20) | (0x7u << 22) | (0x7u << 25) | (0x7u << 28)))
                            | (1u << 20);
                        rewrittenInst.Add(newOpToken);
                        for (int m = 0; m < rep.ExtModCount; m++)
                        {
                            rewrittenInst.Add(origWords[rep.ExtModStartWord + m]);
                        }
                        rewrittenInst.Add((uint)loadReg);
                        srcCursor = rep.OpEndWord;
                    }
                    else if (clampWordPatches.TryGetValue(srcCursor, out int clampReg))
                    {
                        rewrittenInst.Add(0x0010000Au);
                        rewrittenInst.Add((uint)clampReg);
                        srcCursor += 2;
                    }
                    else
                    {
                        rewrittenInst.Add(origWords[srcCursor++]);
                    }
                }

                if (rewrittenInst.Count is <= 0 or > 127)
                {
                    return null;
                }

                rewrittenInst[0] = (rewrittenInst[0] & ~(0x7Fu << 24)) | ((uint)rewrittenInst.Count << 24);
                outWords.AddRange(rewrittenInst);
            }

            outWords[1] = (uint)outWords.Count;

            var newShaderChunk = new byte[outWords.Count * 4];
            for (int i = 0; i < outWords.Count; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(newShaderChunk.AsSpan(i << 2, 4), outWords[i]);
            }

            var chunks = new List<DxbcChunkEntry>(parsed.Container.Chunks);
            chunks[parsed.Container.ShaderChunkIndex] = new DxbcChunkEntry(
                parsed.Container.IsShex ? 0x58454853u : 0x52444853u,
                newShaderChunk);

            if (isVertex)
            {
                var updatedIsgn = AppendSignatureEntry(
                    chunks[parsed.Container.IsgnChunkIndex].Payload,
                    "SV_InstanceID",
                    semanticIndex: 0u,
                    systemValue: SynthesizedSystemValueInstanceId,
                    componentType: 1u,
                    register: (uint)instanceIdInputReg,
                    mask: 0x1,
                    readWriteMask: 0x1);
                if (updatedIsgn == null)
                {
                    return null;
                }
                chunks[parsed.Container.IsgnChunkIndex] = new DxbcChunkEntry(0x4E475349u, updatedIsgn);

                if (forwardToPs)
                {
                    var updatedOsgn = AppendSignatureEntry(
                        chunks[parsed.Container.OsgnChunkIndex].Payload,
                        "TEXCOORD",
                        semanticIndex: varyingTexCoordIndex,
                        systemValue: 0u,
                        componentType: 1u,
                        register: (uint)varyingReg,
                        mask: 0x1,
                        readWriteMask: 0xE);
                    if (updatedOsgn == null)
                    {
                        return null;
                    }
                    chunks[parsed.Container.OsgnChunkIndex] = new DxbcChunkEntry(0x4E47534Fu, updatedOsgn);
                }
            }
            else
            {
                var updatedIsgn = AppendSignatureEntry(
                    chunks[parsed.Container.IsgnChunkIndex].Payload,
                    "TEXCOORD",
                    semanticIndex: varyingTexCoordIndex,
                    systemValue: 0u,
                    componentType: 1u,
                    register: (uint)varyingReg,
                    mask: 0x1,
                    readWriteMask: 0x1);
                if (updatedIsgn == null)
                {
                    return null;
                }
                chunks[parsed.Container.IsgnChunkIndex] = new DxbcChunkEntry(0x4E475349u, updatedIsgn);
            }

            byte[] patchedBytecode = BuildDxbcContainer(chunks);

            int strideBytes = strideVec4 * 16;
            var newBuffers = new List<ShaderPreviewBuffer>(stage.Buffers.Length + 1);
            for (int bi = 0; bi < stage.Buffers.Length; bi++)
            {
                var origBuf = stage.Buffers[bi];
                List<ShaderPreviewParameter>? kept = null;
                var parameters = origBuf.Parameters;
                for (int pi = 0; pi < parameters.Length; pi++)
                {
                    if (removedParams.Contains((bi, pi)))
                    {
                        if (kept == null)
                        {
                            kept = new List<ShaderPreviewParameter>(parameters.Length);
                            for (int prev = 0; prev < pi; prev++)
                            {
                                kept.Add(parameters[prev]);
                            }
                        }
                        continue;
                    }
                    kept?.Add(parameters[pi]);
                }

                newBuffers.Add(kept != null
                    ? origBuf with { Parameters = kept.Count == 0 ? Array.Empty<ShaderPreviewParameter>() : kept.ToArray() }
                    : origBuf);
            }

            var members = new ShaderPreviewInstancedMember[layout.Count];
            var elem0Params = new ShaderPreviewParameter[layout.Count];
            for (int i = 0; i < layout.Count; i++)
            {
                var item = layout[i];
                var p = item.Spec.Param;
                members[i] = new ShaderPreviewInstancedMember(
                    item.Spec.ArrayMemberName,
                    p.Type,
                    p.Rows,
                    p.Columns,
                    p.IsMatrix,
                    ArraySize: 1,
                    RelativeOffset: item.RelativeOffsetBytes);
                elem0Params[i] = new ShaderPreviewParameter(
                    $"as_InstancedPerDrawArray[0].{item.Spec.ArrayMemberName}",
                    p.Type,
                    p.Rows,
                    p.Columns,
                    p.IsMatrix,
                    ArraySize: 1,
                    Offset: item.RelativeOffsetBytes);
            }

            newBuffers.Add(new ShaderPreviewBuffer(
                "AssetStudio_InstancedPerDraw",
                newCbSlot,
                maxInstances * strideBytes,
                elem0Params)
            {
                InstancedArrays =
                [
                    new ShaderPreviewInstancedArray(
                        "as_InstancedPerDrawArray",
                        BaseOffset: 0,
                        ElementStride: strideBytes,
                        MaxInstances: maxInstances,
                        Members: members)
                ]
            });

            return stage with
            {
                Bytecode = patchedBytecode,
                Buffers = newBuffers.ToArray()
            };
        }

        private static bool TryParseDxbcContainer(byte[] bytecode, out DxbcContainerInfo info)
        {
            info = default;
            if (bytecode.Length < 32 || BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(0, 4)) != 0x43425844u)
            {
                return false;
            }

            uint totalSize = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(24, 4));
            uint chunkCount = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(28, 4));
            if (totalSize != (uint)bytecode.Length || chunkCount == 0 || 32L + (long)chunkCount * 4 > bytecode.Length)
            {
                return false;
            }

            var chunks = new List<DxbcChunkEntry>((int)chunkCount);
            int shaderIdx = -1;
            bool isShex = false;
            int isgnIdx = -1;
            int osgnIdx = -1;
            bool unsupportedSig = false;

            for (uint c = 0; c < chunkCount; c++)
            {
                uint offset = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan((int)(32 + c * 4), 4));
                if ((long)offset + 8 > bytecode.Length)
                {
                    return false;
                }
                uint fourCc = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan((int)offset, 4));
                uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan((int)offset + 4, 4));
                if ((long)offset + 8 + chunkSize > bytecode.Length)
                {
                    return false;
                }

                var payload = new byte[chunkSize];
                Buffer.BlockCopy(bytecode, (int)offset + 8, payload, 0, (int)chunkSize);
                int idx = chunks.Count;
                chunks.Add(new DxbcChunkEntry(fourCc, payload));

                switch (fourCc)
                {
                    case 0x52444853u: // "SHDR"
                        shaderIdx = idx;
                        isShex = false;
                        break;
                    case 0x58454853u: // "SHEX"
                        shaderIdx = idx;
                        isShex = true;
                        break;
                    case 0x4E475349u: // "ISGN"
                        isgnIdx = idx;
                        break;
                    case 0x4E47534Fu: // "OSGN"
                        osgnIdx = idx;
                        break;
                    case 0x31475349u: // "ISG1"
                    case 0x3147534Fu: // "OSG1"
                    case 0x3547534Fu: // "OSG5"
                        unsupportedSig = true;
                        break;
                }
            }

            if (shaderIdx < 0)
            {
                return false;
            }

            info = new DxbcContainerInfo(chunks, shaderIdx, isShex, isgnIdx, osgnIdx, unsupportedSig);
            return true;
        }

        private static bool TryParseSignatureEntries(byte[] chunk, out List<ParsedSignatureEntry> entries, out uint unknownHeader)
        {
            entries = new List<ParsedSignatureEntry>();
            unknownHeader = 8u;
            if (chunk.Length < 8)
            {
                return false;
            }

            uint count = BinaryPrimitives.ReadUInt32LittleEndian(chunk.AsSpan(0, 4));
            unknownHeader = BinaryPrimitives.ReadUInt32LittleEndian(chunk.AsSpan(4, 4));
            long headerEnd = 8L + (long)count * 24L;
            if (headerEnd > chunk.Length)
            {
                return false;
            }

            entries.Capacity = (int)count;
            for (uint i = 0; i < count; i++)
            {
                int off = 8 + (int)i * 24;
                uint nameOff = BinaryPrimitives.ReadUInt32LittleEndian(chunk.AsSpan(off + 0, 4));
                if (nameOff >= (uint)chunk.Length)
                {
                    return false;
                }
                entries.Add(new ParsedSignatureEntry(
                    nameOff,
                    BinaryPrimitives.ReadUInt32LittleEndian(chunk.AsSpan(off + 4, 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(chunk.AsSpan(off + 8, 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(chunk.AsSpan(off + 12, 4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(chunk.AsSpan(off + 16, 4)),
                    chunk[off + 20],
                    chunk[off + 21],
                    chunk[off + 22],
                    chunk[off + 23]));
            }
            return true;
        }

        private static byte[]? AppendSignatureEntry(
            byte[] originalChunk,
            string semanticName,
            uint semanticIndex,
            uint systemValue,
            uint componentType,
            uint register,
            byte mask,
            byte readWriteMask)
        {
            if (!TryParseSignatureEntries(originalChunk, out var entries, out uint unknownHeader))
            {
                return null;
            }

            int oldHeaderEnd = 8 + entries.Count * 24;
            int oldStringsLen = originalChunk.Length - oldHeaderEnd;

            byte[] newNameBytes = Encoding.ASCII.GetBytes(semanticName);
            int newHeaderEnd = 8 + (entries.Count + 1) * 24;
            int newNameOffset = newHeaderEnd + oldStringsLen;
            int unpaddedLen = newNameOffset + newNameBytes.Length + 1;
            int paddedLen = (unpaddedLen + 3) & ~3;

            var result = new byte[paddedLen];
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0, 4), (uint)(entries.Count + 1));
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), unknownHeader);

            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                int off = 8 + i * 24;
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(off + 0, 4), e.NameOffset + 24u);
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(off + 4, 4), e.SemanticIndex);
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(off + 8, 4), e.SystemValue);
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(off + 12, 4), e.ComponentType);
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(off + 16, 4), e.Register);
                result[off + 20] = e.Mask;
                result[off + 21] = e.ReadWriteMask;
                result[off + 22] = e.Stream;
                result[off + 23] = e.MinPrecision;
            }

            int newOff = 8 + entries.Count * 24;
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(newOff + 0, 4), (uint)newNameOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(newOff + 4, 4), semanticIndex);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(newOff + 8, 4), systemValue);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(newOff + 12, 4), componentType);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(newOff + 16, 4), register);
            result[newOff + 20] = mask;
            result[newOff + 21] = readWriteMask;
            result[newOff + 22] = 0;
            result[newOff + 23] = 0;

            if (oldStringsLen > 0)
            {
                Buffer.BlockCopy(originalChunk, oldHeaderEnd, result, newHeaderEnd, oldStringsLen);
            }
            Buffer.BlockCopy(newNameBytes, 0, result, newNameOffset, newNameBytes.Length);
            return result;
        }

        private static string ReadAsciiZ(byte[] bytes, int offset)
        {
            if ((uint)offset >= (uint)bytes.Length)
            {
                return string.Empty;
            }
            int end = offset;
            while (end < bytes.Length && bytes[end] != 0)
            {
                end++;
            }
            return Encoding.ASCII.GetString(bytes, offset, end - offset);
        }

        private static byte[] BuildDxbcContainer(List<DxbcChunkEntry> chunks)
        {
            int headerBytes = 32 + chunks.Count * 4;
            int totalBytes = headerBytes;
            for (int i = 0; i < chunks.Count; i++)
            {
                totalBytes += 8 + chunks[i].Payload.Length;
            }

            var dxbc = new byte[totalBytes];
            BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(0, 4), 0x43425844u); // "DXBC"
            BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(20, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(24, 4), (uint)totalBytes);
            BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(28, 4), (uint)chunks.Count);

            int cursor = headerBytes;
            for (int i = 0; i < chunks.Count; i++)
            {
                var entry = chunks[i];
                BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(32 + i * 4, 4), (uint)cursor);
                BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(cursor, 4), entry.FourCc);
                BinaryPrimitives.WriteUInt32LittleEndian(dxbc.AsSpan(cursor + 4, 4), (uint)entry.Payload.Length);
                if (entry.Payload.Length > 0)
                {
                    Buffer.BlockCopy(entry.Payload, 0, dxbc, cursor + 8, entry.Payload.Length);
                }
                cursor += 8 + entry.Payload.Length;
            }

            UrpRenderPipelineProvider.ComputeDxbcChecksum(dxbc, dxbc.AsSpan(4, 16));
            return dxbc;
        }
    }
}
