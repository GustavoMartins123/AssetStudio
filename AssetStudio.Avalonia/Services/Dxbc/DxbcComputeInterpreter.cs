using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace AssetStudio.Avalonia.Services.Dxbc;

internal static class DxbcComputeInterpreter
{
    private const int MaxInstructionsPerThread = 2_000_000;

    internal static void Execute(
        byte[] dxbcBytecode,
        uint groupsX,
        uint groupsY,
        uint groupsZ,
        DxbcComputeResourceBindings bindings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dxbcBytecode);
        Execute(DxbcParser.Parse(dxbcBytecode), groupsX, groupsY, groupsZ, bindings, cancellationToken);
    }

    internal static void Execute(
        DxbcProgram program,
        uint groupsX,
        uint groupsY,
        uint groupsZ,
        DxbcComputeResourceBindings bindings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(bindings);

        if (program.Stage != DxbcShaderStage.Compute)
        {
            throw new InvalidDataException($"DxbcComputeInterpreter requires a Compute shader, got {program.Stage}.");
        }

        if (groupsX == 0 || groupsY == 0 || groupsZ == 0)
        {
            return;
        }

        int tx = checked((int)Math.Max(1u, program.ThreadsX));
        int ty = checked((int)Math.Max(1u, program.ThreadsY));
        int tz = checked((int)Math.Max(1u, program.ThreadsZ));
        int groupThreadCount = checked(tx * ty * tz);

        var controlFlow = ControlFlowMap.Build(program.Instructions);
        var resDecls = new Dictionary<int, DxbcResourceDecl>();
        foreach (var r in program.Resources) resDecls[r.Slot] = r;
        var uavDecls = new Dictionary<int, DxbcUavDecl>();
        foreach (var u in program.UnorderedAccessViews) uavDecls[u.Slot] = u;
        var tgsmDecls = new Dictionary<int, DxbcTgsmDecl>();
        foreach (var g in program.ThreadGroupSharedMemories) tgsmDecls[g.Slot] = g;

        var threads = new ThreadState[groupThreadCount];
        for (int i = 0; i < groupThreadCount; i++)
        {
            threads[i] = new ThreadState(program.TempRegisterCount, program.IndexableTemps);
        }

        var tgsmMemory = new Dictionary<int, uint[]>();
        foreach (var g in program.ThreadGroupSharedMemories)
        {
            uint words = Math.Max(1u, g.IsStructured ? (g.Stride / 4u) * g.Count : g.Count);
            tgsmMemory[g.Slot] = new uint[words];
        }

        var context = new ExecutionContext(program, bindings, resDecls, uavDecls, tgsmDecls, tgsmMemory, controlFlow);
        for (int i = 0; i < groupThreadCount; i++)
        {
            threads[i].Context = context;
        }

        for (uint gz = 0; gz < groupsZ; gz++)
        {
            for (uint gy = 0; gy < groupsY; gy++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (uint gx = 0; gx < groupsX; gx++)
                {
                    foreach (var mem in tgsmMemory.Values)
                    {
                        Array.Clear(mem);
                    }

                    int tidFlat = 0;
                    for (uint lz = 0; lz < tz; lz++)
                    {
                        for (uint ly = 0; ly < ty; ly++)
                        {
                            for (uint lx = 0; lx < tx; lx++)
                            {
                                threads[tidFlat].Reset(
                                    groupId: (gx, gy, gz),
                                    localId: (lx, ly, lz),
                                    globalId: (gx * (uint)tx + lx, gy * (uint)ty + ly, gz * (uint)tz + lz),
                                    flattenedId: (uint)tidFlat);
                                tidFlat++;
                            }
                        }
                    }

                    // Cooperative wave loop to faithfully support GroupMemoryBarrierWithGroupSync (sync)
                    while (true)
                    {
                        bool anyWaitingOnBarrier = false;
                        for (int t = 0; t < groupThreadCount; t++)
                        {
                            var state = threads[t];
                            if (state.Terminated) continue;
                            state.AtBarrier = false;
                            RunThreadUntilBarrierOrEnd(context, state);
                            if (!state.Terminated && state.AtBarrier)
                            {
                                anyWaitingOnBarrier = true;
                            }
                        }

                        if (!anyWaitingOnBarrier)
                        {
                            break;
                        }
                    }
                }
            }
        }
    }

    private static void RunThreadUntilBarrierOrEnd(ExecutionContext ctx, ThreadState state)
    {
        var instructions = ctx.Program.Instructions;
        int count = instructions.Count;

        while (state.Pc < count)
        {
            if (++state.Steps > MaxInstructionsPerThread)
            {
                throw new InvalidOperationException("DXBC compute interpreter exceeded the instruction safety limit (possible infinite loop).");
            }

            var inst = instructions[state.Pc];
            var ops = inst.Operands;

            switch (inst.Opcode)
            {
                case DxbcOpcode.Nop:
                    state.Pc++;
                    break;

                case DxbcOpcode.Ret:
                    state.Terminated = true;
                    return;

                case DxbcOpcode.RetC:
                    if (EvalCondition(ctx, state, ops[0], inst.TestNonZero))
                    {
                        state.Terminated = true;
                        return;
                    }
                    state.Pc++;
                    break;

                case DxbcOpcode.Sync:
                    state.Pc++;
                    if ((inst.Controls & 1u) != 0) // sync_t (threadgroup sync)
                    {
                        state.AtBarrier = true;
                        return;
                    }
                    break;

                case DxbcOpcode.If:
                    if (EvalCondition(ctx, state, ops[0], inst.TestNonZero))
                    {
                        state.Pc++;
                    }
                    else
                    {
                        state.Pc = ctx.ControlFlow.IfFalseTarget[state.Pc];
                    }
                    break;

                case DxbcOpcode.Else:
                    state.Pc = ctx.ControlFlow.ElseEndIfTarget[state.Pc];
                    break;

                case DxbcOpcode.EndIf:
                    state.Pc++;
                    break;

                case DxbcOpcode.Loop:
                    state.Pc++;
                    break;

                case DxbcOpcode.EndLoop:
                    state.Pc = ctx.ControlFlow.EndLoopStartTarget[state.Pc];
                    break;

                case DxbcOpcode.Break:
                    state.Pc = ctx.ControlFlow.BreakTarget[state.Pc];
                    break;

                case DxbcOpcode.BreakC:
                    state.Pc = EvalCondition(ctx, state, ops[0], inst.TestNonZero)
                        ? ctx.ControlFlow.BreakTarget[state.Pc]
                        : state.Pc + 1;
                    break;

                case DxbcOpcode.Continue:
                    state.Pc = ctx.ControlFlow.ContinueTarget[state.Pc];
                    break;

                case DxbcOpcode.ContinueC:
                    state.Pc = EvalCondition(ctx, state, ops[0], inst.TestNonZero)
                        ? ctx.ControlFlow.ContinueTarget[state.Pc]
                        : state.Pc + 1;
                    break;

                case DxbcOpcode.Switch:
                {
                    int key = ReadInt4(ctx, state, ops[0]).X;
                    var sw = ctx.ControlFlow.SwitchTargets[state.Pc];
                    state.Pc = sw.Cases.TryGetValue(key, out int target) ? target : sw.DefaultTarget;
                    break;
                }

                case DxbcOpcode.Case:
                case DxbcOpcode.Default:
                case DxbcOpcode.EndSwitch:
                    state.Pc++;
                    break;

                default:
                    ExecuteAluOrMemory(ctx, state, inst);
                    state.Pc++;
                    break;
            }
        }

        state.Terminated = true;
    }

    private static void ExecuteAluOrMemory(ExecutionContext ctx, ThreadState state, DxbcInstruction inst)
    {
        var ops = inst.Operands;

        switch (inst.Opcode)
        {
            case DxbcOpcode.Mov:
                if (!inst.Saturate && !ops[1].Negate && !ops[1].Absolute)
                {
                    WriteUInt4(state, ops[0], ReadUInt4(ctx, state, ops[1]));
                }
                else
                {
                    WriteFloat4(state, ops[0], ReadFloat4(ctx, state, ops[1]), inst.Saturate);
                }
                break;

            case DxbcOpcode.MovC:
            {
                var c = ReadUInt4(ctx, state, ops[1]);
                if (!inst.Saturate && !ops[2].Negate && !ops[2].Absolute && !ops[3].Negate && !ops[3].Absolute)
                {
                    var a = ReadUInt4(ctx, state, ops[2]);
                    var b = ReadUInt4(ctx, state, ops[3]);
                    WriteUInt4(state, ops[0], new UReg4(
                        c.X != 0 ? a.X : b.X,
                        c.Y != 0 ? a.Y : b.Y,
                        c.Z != 0 ? a.Z : b.Z,
                        c.W != 0 ? a.W : b.W));
                }
                else
                {
                    var a = ReadFloat4(ctx, state, ops[2]);
                    var b = ReadFloat4(ctx, state, ops[3]);
                    var res = new Reg4(
                        c.X != 0 ? a.X : b.X,
                        c.Y != 0 ? a.Y : b.Y,
                        c.Z != 0 ? a.Z : b.Z,
                        c.W != 0 ? a.W : b.W);
                    WriteFloat4(state, ops[0], res, inst.Saturate);
                }
                break;
            }

            case DxbcOpcode.SwapC:
            {
                var c = ReadUInt4(ctx, state, ops[2]);
                if (!ops[3].Negate && !ops[3].Absolute && !ops[4].Negate && !ops[4].Absolute)
                {
                    var a = ReadUInt4(ctx, state, ops[3]);
                    var b = ReadUInt4(ctx, state, ops[4]);
                    WriteUInt4(state, ops[0], new UReg4(c.X != 0 ? b.X : a.X, c.Y != 0 ? b.Y : a.Y, c.Z != 0 ? b.Z : a.Z, c.W != 0 ? b.W : a.W));
                    WriteUInt4(state, ops[1], new UReg4(c.X != 0 ? a.X : b.X, c.Y != 0 ? a.Y : b.Y, c.Z != 0 ? a.Z : b.Z, c.W != 0 ? a.W : b.W));
                }
                else
                {
                    var a = ReadFloat4(ctx, state, ops[3]);
                    var b = ReadFloat4(ctx, state, ops[4]);
                    var d0 = new Reg4(c.X != 0 ? b.X : a.X, c.Y != 0 ? b.Y : a.Y, c.Z != 0 ? b.Z : a.Z, c.W != 0 ? b.W : a.W);
                    var d1 = new Reg4(c.X != 0 ? a.X : b.X, c.Y != 0 ? a.Y : b.Y, c.Z != 0 ? a.Z : b.Z, c.W != 0 ? a.W : b.W);
                    WriteFloat4(state, ops[0], d0, saturate: false);
                    WriteFloat4(state, ops[1], d1, saturate: false);
                }
                break;
            }

            case DxbcOpcode.Add:
            {
                var a = ReadFloat4(ctx, state, ops[1]);
                var b = ReadFloat4(ctx, state, ops[2]);
                WriteFloat4(state, ops[0], new Reg4(a.X + b.X, a.Y + b.Y, a.Z + b.Z, a.W + b.W), inst.Saturate);
                break;
            }

            case DxbcOpcode.Mul:
            {
                var a = ReadFloat4(ctx, state, ops[1]);
                var b = ReadFloat4(ctx, state, ops[2]);
                WriteFloat4(state, ops[0], new Reg4(a.X * b.X, a.Y * b.Y, a.Z * b.Z, a.W * b.W), inst.Saturate);
                break;
            }

            case DxbcOpcode.Div:
            {
                var a = ReadFloat4(ctx, state, ops[1]);
                var b = ReadFloat4(ctx, state, ops[2]);
                WriteFloat4(state, ops[0], new Reg4(a.X / b.X, a.Y / b.Y, a.Z / b.Z, a.W / b.W), inst.Saturate);
                break;
            }

            case DxbcOpcode.Mad:
            {
                var a = ReadFloat4(ctx, state, ops[1]);
                var b = ReadFloat4(ctx, state, ops[2]);
                var c = ReadFloat4(ctx, state, ops[3]);
                WriteFloat4(state, ops[0], new Reg4(a.X * b.X + c.X, a.Y * b.Y + c.Y, a.Z * b.Z + c.Z, a.W * b.W + c.W), inst.Saturate);
                break;
            }

            case DxbcOpcode.Min:
            {
                var a = ReadFloat4(ctx, state, ops[1]);
                var b = ReadFloat4(ctx, state, ops[2]);
                WriteFloat4(state, ops[0], new Reg4(MathF.Min(a.X, b.X), MathF.Min(a.Y, b.Y), MathF.Min(a.Z, b.Z), MathF.Min(a.W, b.W)), inst.Saturate);
                break;
            }

            case DxbcOpcode.Max:
            {
                var a = ReadFloat4(ctx, state, ops[1]);
                var b = ReadFloat4(ctx, state, ops[2]);
                WriteFloat4(state, ops[0], new Reg4(MathF.Max(a.X, b.X), MathF.Max(a.Y, b.Y), MathF.Max(a.Z, b.Z), MathF.Max(a.W, b.W)), inst.Saturate);
                break;
            }

            case DxbcOpcode.Dp2:
            {
                var a = ReadFloat4(ctx, state, ops[1]);
                var b = ReadFloat4(ctx, state, ops[2]);
                float d = a.X * b.X + a.Y * b.Y;
                WriteFloat4(state, ops[0], new Reg4(d, d, d, d), inst.Saturate);
                break;
            }

            case DxbcOpcode.Dp3:
            {
                var a = ReadFloat4(ctx, state, ops[1]);
                var b = ReadFloat4(ctx, state, ops[2]);
                float d = a.X * b.X + a.Y * b.Y + a.Z * b.Z;
                WriteFloat4(state, ops[0], new Reg4(d, d, d, d), inst.Saturate);
                break;
            }

            case DxbcOpcode.Dp4:
            {
                var a = ReadFloat4(ctx, state, ops[1]);
                var b = ReadFloat4(ctx, state, ops[2]);
                float d = a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;
                WriteFloat4(state, ops[0], new Reg4(d, d, d, d), inst.Saturate);
                break;
            }

            case DxbcOpcode.Sqrt:
                ApplyUnaryFloat(ctx, state, ops, MathF.Sqrt, inst.Saturate);
                break;
            case DxbcOpcode.Rsq:
                ApplyUnaryFloat(ctx, state, ops, x => 1f / MathF.Sqrt(x), inst.Saturate);
                break;
            case DxbcOpcode.Rcp:
                ApplyUnaryFloat(ctx, state, ops, x => 1f / x, inst.Saturate);
                break;
            case DxbcOpcode.Exp:
                ApplyUnaryFloat(ctx, state, ops, x => MathF.Pow(2f, x), inst.Saturate);
                break;
            case DxbcOpcode.Log:
                ApplyUnaryFloat(ctx, state, ops, MathF.Log2, inst.Saturate);
                break;
            case DxbcOpcode.Frc:
                ApplyUnaryFloat(ctx, state, ops, x => x - MathF.Floor(x), inst.Saturate);
                break;
            case DxbcOpcode.RoundNe:
                ApplyUnaryFloat(ctx, state, ops, x => MathF.Round(x, MidpointRounding.ToEven), inst.Saturate);
                break;
            case DxbcOpcode.RoundNi:
                ApplyUnaryFloat(ctx, state, ops, MathF.Floor, inst.Saturate);
                break;
            case DxbcOpcode.RoundPi:
                ApplyUnaryFloat(ctx, state, ops, MathF.Ceiling, inst.Saturate);
                break;
            case DxbcOpcode.RoundZ:
                ApplyUnaryFloat(ctx, state, ops, MathF.Truncate, inst.Saturate);
                break;

            case DxbcOpcode.SinCos:
            {
                var a = ReadFloat4(ctx, state, ops[2]);
                if (ops[0].Type != DxbcOperandType.Null)
                {
                    WriteFloat4(state, ops[0], new Reg4(MathF.Sin(a.X), MathF.Sin(a.Y), MathF.Sin(a.Z), MathF.Sin(a.W)), inst.Saturate);
                }
                if (ops[1].Type != DxbcOperandType.Null)
                {
                    WriteFloat4(state, ops[1], new Reg4(MathF.Cos(a.X), MathF.Cos(a.Y), MathF.Cos(a.Z), MathF.Cos(a.W)), inst.Saturate);
                }
                break;
            }

            case DxbcOpcode.Eq:
                CompareFloat(ctx, state, ops, (a, b) => a == b);
                break;
            case DxbcOpcode.Ne:
                CompareFloat(ctx, state, ops, (a, b) => a != b);
                break;
            case DxbcOpcode.Lt:
                CompareFloat(ctx, state, ops, (a, b) => a < b);
                break;
            case DxbcOpcode.Ge:
                CompareFloat(ctx, state, ops, (a, b) => a >= b);
                break;

            case DxbcOpcode.FtoI:
            {
                var a = ReadFloat4(ctx, state, ops[1]);
                WriteInt4(state, ops[0], new IReg4(FloatToInt(a.X), FloatToInt(a.Y), FloatToInt(a.Z), FloatToInt(a.W)));
                break;
            }
            case DxbcOpcode.FtoU:
            {
                var a = ReadFloat4(ctx, state, ops[1]);
                WriteUInt4(state, ops[0], new UReg4(FloatToUInt(a.X), FloatToUInt(a.Y), FloatToUInt(a.Z), FloatToUInt(a.W)));
                break;
            }
            case DxbcOpcode.ItoF:
            {
                var a = ReadInt4(ctx, state, ops[1]);
                WriteFloat4(state, ops[0], new Reg4(a.X, a.Y, a.Z, a.W), inst.Saturate);
                break;
            }
            case DxbcOpcode.UtoF:
            {
                var a = ReadUInt4(ctx, state, ops[1]);
                WriteFloat4(state, ops[0], new Reg4(a.X, a.Y, a.Z, a.W), inst.Saturate);
                break;
            }
            case DxbcOpcode.F16toF32:
            {
                var a = ReadUInt4(ctx, state, ops[1]);
                WriteFloat4(state, ops[0], new Reg4(
                    (float)BitConverter.UInt16BitsToHalf((ushort)a.X),
                    (float)BitConverter.UInt16BitsToHalf((ushort)a.Y),
                    (float)BitConverter.UInt16BitsToHalf((ushort)a.Z),
                    (float)BitConverter.UInt16BitsToHalf((ushort)a.W)), inst.Saturate);
                break;
            }
            case DxbcOpcode.F32toF16:
            {
                var a = ReadFloat4(ctx, state, ops[1]);
                WriteUInt4(state, ops[0], new UReg4(
                    BitConverter.HalfToUInt16Bits((Half)a.X),
                    BitConverter.HalfToUInt16Bits((Half)a.Y),
                    BitConverter.HalfToUInt16Bits((Half)a.Z),
                    BitConverter.HalfToUInt16Bits((Half)a.W)));
                break;
            }

            // Integer / bitwise
            case DxbcOpcode.IAdd:
            {
                var a = ReadInt4(ctx, state, ops[1]);
                var b = ReadInt4(ctx, state, ops[2]);
                WriteInt4(state, ops[0], new IReg4(unchecked(a.X + b.X), unchecked(a.Y + b.Y), unchecked(a.Z + b.Z), unchecked(a.W + b.W)));
                break;
            }
            case DxbcOpcode.INeg:
            {
                var a = ReadInt4(ctx, state, ops[1]);
                WriteInt4(state, ops[0], new IReg4(unchecked(-a.X), unchecked(-a.Y), unchecked(-a.Z), unchecked(-a.W)));
                break;
            }
            case DxbcOpcode.IMin:
            {
                var a = ReadInt4(ctx, state, ops[1]);
                var b = ReadInt4(ctx, state, ops[2]);
                WriteInt4(state, ops[0], new IReg4(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z), Math.Min(a.W, b.W)));
                break;
            }
            case DxbcOpcode.IMax:
            {
                var a = ReadInt4(ctx, state, ops[1]);
                var b = ReadInt4(ctx, state, ops[2]);
                WriteInt4(state, ops[0], new IReg4(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z), Math.Max(a.W, b.W)));
                break;
            }
            case DxbcOpcode.UMin:
            {
                var a = ReadUInt4(ctx, state, ops[1]);
                var b = ReadUInt4(ctx, state, ops[2]);
                WriteUInt4(state, ops[0], new UReg4(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z), Math.Min(a.W, b.W)));
                break;
            }
            case DxbcOpcode.UMax:
            {
                var a = ReadUInt4(ctx, state, ops[1]);
                var b = ReadUInt4(ctx, state, ops[2]);
                WriteUInt4(state, ops[0], new UReg4(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z), Math.Max(a.W, b.W)));
                break;
            }
            case DxbcOpcode.IMad:
            {
                var a = ReadInt4(ctx, state, ops[1]);
                var b = ReadInt4(ctx, state, ops[2]);
                var c = ReadInt4(ctx, state, ops[3]);
                WriteInt4(state, ops[0], new IReg4(
                    unchecked(a.X * b.X + c.X), unchecked(a.Y * b.Y + c.Y),
                    unchecked(a.Z * b.Z + c.Z), unchecked(a.W * b.W + c.W)));
                break;
            }
            case DxbcOpcode.UMad:
            {
                var a = ReadUInt4(ctx, state, ops[1]);
                var b = ReadUInt4(ctx, state, ops[2]);
                var c = ReadUInt4(ctx, state, ops[3]);
                WriteUInt4(state, ops[0], new UReg4(
                    unchecked(a.X * b.X + c.X), unchecked(a.Y * b.Y + c.Y),
                    unchecked(a.Z * b.Z + c.Z), unchecked(a.W * b.W + c.W)));
                break;
            }
            case DxbcOpcode.IMul:
            {
                var a = ReadInt4(ctx, state, ops[2]);
                var b = ReadInt4(ctx, state, ops[3]);
                long px = (long)a.X * b.X, py = (long)a.Y * b.Y, pz = (long)a.Z * b.Z, pw = (long)a.W * b.W;
                if (ops[0].Type != DxbcOperandType.Null)
                    WriteInt4(state, ops[0], new IReg4((int)(px >> 32), (int)(py >> 32), (int)(pz >> 32), (int)(pw >> 32)));
                if (ops[1].Type != DxbcOperandType.Null)
                    WriteInt4(state, ops[1], new IReg4(unchecked((int)px), unchecked((int)py), unchecked((int)pz), unchecked((int)pw)));
                break;
            }
            case DxbcOpcode.UMul:
            {
                var a = ReadUInt4(ctx, state, ops[2]);
                var b = ReadUInt4(ctx, state, ops[3]);
                ulong px = (ulong)a.X * b.X, py = (ulong)a.Y * b.Y, pz = (ulong)a.Z * b.Z, pw = (ulong)a.W * b.W;
                if (ops[0].Type != DxbcOperandType.Null)
                    WriteUInt4(state, ops[0], new UReg4((uint)(px >> 32), (uint)(py >> 32), (uint)(pz >> 32), (uint)(pw >> 32)));
                if (ops[1].Type != DxbcOperandType.Null)
                    WriteUInt4(state, ops[1], new UReg4((uint)px, (uint)py, (uint)pz, (uint)pw));
                break;
            }
            case DxbcOpcode.UDiv:
            {
                var a = ReadUInt4(ctx, state, ops[2]);
                var b = ReadUInt4(ctx, state, ops[3]);
                if (ops[0].Type != DxbcOperandType.Null)
                    WriteUInt4(state, ops[0], new UReg4(
                        b.X == 0 ? uint.MaxValue : a.X / b.X,
                        b.Y == 0 ? uint.MaxValue : a.Y / b.Y,
                        b.Z == 0 ? uint.MaxValue : a.Z / b.Z,
                        b.W == 0 ? uint.MaxValue : a.W / b.W));
                if (ops[1].Type != DxbcOperandType.Null)
                    WriteUInt4(state, ops[1], new UReg4(
                        b.X == 0 ? uint.MaxValue : a.X % b.X,
                        b.Y == 0 ? uint.MaxValue : a.Y % b.Y,
                        b.Z == 0 ? uint.MaxValue : a.Z % b.Z,
                        b.W == 0 ? uint.MaxValue : a.W % b.W));
                break;
            }
            case DxbcOpcode.UAddC:
            {
                var a = ReadUInt4(ctx, state, ops[2]);
                var b = ReadUInt4(ctx, state, ops[3]);
                ulong sx = (ulong)a.X + b.X, sy = (ulong)a.Y + b.Y, sz = (ulong)a.Z + b.Z, sw = (ulong)a.W + b.W;
                if (ops[0].Type != DxbcOperandType.Null)
                    WriteUInt4(state, ops[0], new UReg4((uint)sx, (uint)sy, (uint)sz, (uint)sw));
                if (ops[1].Type != DxbcOperandType.Null)
                    WriteUInt4(state, ops[1], new UReg4((uint)(sx >> 32), (uint)(sy >> 32), (uint)(sz >> 32), (uint)(sw >> 32)));
                break;
            }
            case DxbcOpcode.USubB:
            {
                var a = ReadUInt4(ctx, state, ops[2]);
                var b = ReadUInt4(ctx, state, ops[3]);
                if (ops[0].Type != DxbcOperandType.Null)
                    WriteUInt4(state, ops[0], new UReg4(unchecked(a.X - b.X), unchecked(a.Y - b.Y), unchecked(a.Z - b.Z), unchecked(a.W - b.W)));
                if (ops[1].Type != DxbcOperandType.Null)
                    WriteUInt4(state, ops[1], new UReg4(a.X < b.X ? 1u : 0u, a.Y < b.Y ? 1u : 0u, a.Z < b.Z ? 1u : 0u, a.W < b.W ? 1u : 0u));
                break;
            }
            case DxbcOpcode.And:
            {
                var a = ReadUInt4(ctx, state, ops[1]);
                var b = ReadUInt4(ctx, state, ops[2]);
                WriteUInt4(state, ops[0], new UReg4(a.X & b.X, a.Y & b.Y, a.Z & b.Z, a.W & b.W));
                break;
            }
            case DxbcOpcode.Or:
            {
                var a = ReadUInt4(ctx, state, ops[1]);
                var b = ReadUInt4(ctx, state, ops[2]);
                WriteUInt4(state, ops[0], new UReg4(a.X | b.X, a.Y | b.Y, a.Z | b.Z, a.W | b.W));
                break;
            }
            case DxbcOpcode.Xor:
            {
                var a = ReadUInt4(ctx, state, ops[1]);
                var b = ReadUInt4(ctx, state, ops[2]);
                WriteUInt4(state, ops[0], new UReg4(a.X ^ b.X, a.Y ^ b.Y, a.Z ^ b.Z, a.W ^ b.W));
                break;
            }
            case DxbcOpcode.Not:
            {
                var a = ReadUInt4(ctx, state, ops[1]);
                WriteUInt4(state, ops[0], new UReg4(~a.X, ~a.Y, ~a.Z, ~a.W));
                break;
            }
            case DxbcOpcode.IShl:
            {
                var a = ReadUInt4(ctx, state, ops[1]);
                var b = ReadUInt4(ctx, state, ops[2]);
                WriteUInt4(state, ops[0], new UReg4(a.X << (int)(b.X & 31), a.Y << (int)(b.Y & 31), a.Z << (int)(b.Z & 31), a.W << (int)(b.W & 31)));
                break;
            }
            case DxbcOpcode.IShr:
            {
                var a = ReadInt4(ctx, state, ops[1]);
                var b = ReadUInt4(ctx, state, ops[2]);
                WriteInt4(state, ops[0], new IReg4(a.X >> (int)(b.X & 31), a.Y >> (int)(b.Y & 31), a.Z >> (int)(b.Z & 31), a.W >> (int)(b.W & 31)));
                break;
            }
            case DxbcOpcode.UShr:
            {
                var a = ReadUInt4(ctx, state, ops[1]);
                var b = ReadUInt4(ctx, state, ops[2]);
                WriteUInt4(state, ops[0], new UReg4(a.X >> (int)(b.X & 31), a.Y >> (int)(b.Y & 31), a.Z >> (int)(b.Z & 31), a.W >> (int)(b.W & 31)));
                break;
            }
            case DxbcOpcode.IEq:
                CompareInt(ctx, state, ops, (a, b) => a == b);
                break;
            case DxbcOpcode.INe:
                CompareInt(ctx, state, ops, (a, b) => a != b);
                break;
            case DxbcOpcode.ILt:
                CompareInt(ctx, state, ops, (a, b) => a < b);
                break;
            case DxbcOpcode.IGe:
                CompareInt(ctx, state, ops, (a, b) => a >= b);
                break;
            case DxbcOpcode.ULt:
                CompareUInt(ctx, state, ops, (a, b) => a < b);
                break;
            case DxbcOpcode.UGe:
                CompareUInt(ctx, state, ops, (a, b) => a >= b);
                break;
            case DxbcOpcode.CountBits:
            {
                var a = ReadUInt4(ctx, state, ops[1]);
                WriteUInt4(state, ops[0], new UReg4(
                    (uint)BitOperations.PopCount(a.X), (uint)BitOperations.PopCount(a.Y),
                    (uint)BitOperations.PopCount(a.Z), (uint)BitOperations.PopCount(a.W)));
                break;
            }
            case DxbcOpcode.FirstBitHi:
            {
                var a = ReadUInt4(ctx, state, ops[1]);
                WriteUInt4(state, ops[0], new UReg4(FirstBitHi(a.X), FirstBitHi(a.Y), FirstBitHi(a.Z), FirstBitHi(a.W)));
                break;
            }
            case DxbcOpcode.FirstBitLo:
            {
                var a = ReadUInt4(ctx, state, ops[1]);
                WriteUInt4(state, ops[0], new UReg4(FirstBitLo(a.X), FirstBitLo(a.Y), FirstBitLo(a.Z), FirstBitLo(a.W)));
                break;
            }
            case DxbcOpcode.BfRev:
            {
                var a = ReadUInt4(ctx, state, ops[1]);
                WriteUInt4(state, ops[0], new UReg4(ReverseBits(a.X), ReverseBits(a.Y), ReverseBits(a.Z), ReverseBits(a.W)));
                break;
            }
            case DxbcOpcode.UBfe:
            {
                var w = ReadUInt4(ctx, state, ops[1]);
                var o = ReadUInt4(ctx, state, ops[2]);
                var v = ReadUInt4(ctx, state, ops[3]);
                WriteUInt4(state, ops[0], new UReg4(
                    BitfieldExtractU(v.X, o.X, w.X), BitfieldExtractU(v.Y, o.Y, w.Y),
                    BitfieldExtractU(v.Z, o.Z, w.Z), BitfieldExtractU(v.W, o.W, w.W)));
                break;
            }
            case DxbcOpcode.IBfe:
            {
                var w = ReadUInt4(ctx, state, ops[1]);
                var o = ReadUInt4(ctx, state, ops[2]);
                var v = ReadInt4(ctx, state, ops[3]);
                WriteInt4(state, ops[0], new IReg4(
                    BitfieldExtractI(v.X, o.X, w.X), BitfieldExtractI(v.Y, o.Y, w.Y),
                    BitfieldExtractI(v.Z, o.Z, w.Z), BitfieldExtractI(v.W, o.W, w.W)));
                break;
            }
            case DxbcOpcode.Bfi:
            {
                var w = ReadUInt4(ctx, state, ops[1]);
                var o = ReadUInt4(ctx, state, ops[2]);
                var ins = ReadUInt4(ctx, state, ops[3]);
                var b = ReadUInt4(ctx, state, ops[4]);
                WriteUInt4(state, ops[0], new UReg4(
                    BitfieldInsert(b.X, ins.X, o.X, w.X), BitfieldInsert(b.Y, ins.Y, o.Y, w.Y),
                    BitfieldInsert(b.Z, ins.Z, o.Z, w.Z), BitfieldInsert(b.W, ins.W, o.W, w.W)));
                break;
            }

            // Texture loads & sampling
            case DxbcOpcode.Ld:
                ExecuteLd(ctx, state, inst);
                break;
            case DxbcOpcode.Sample:
            case DxbcOpcode.SampleL:
                ExecuteSample(ctx, state, inst);
                break;
            case DxbcOpcode.Gather4:
                ExecuteGather4(ctx, state, inst);
                break;
            case DxbcOpcode.ResInfo:
                ExecuteResInfo(ctx, state, inst);
                break;

            // UAV texture loads/stores
            case DxbcOpcode.LdUavTyped:
            {
                var coord = ReadInt4(ctx, state, ops[1]);
                int slot = ops[2].Indices.Length > 0 ? (int)ops[2].Indices[0].Immediate : 0;
                if (ctx.Bindings.OutputTextures != null && ctx.Bindings.OutputTextures.TryGetValue(slot, out var tex))
                {
                    var dim = ctx.UavDecls.TryGetValue(slot, out var uDecl) ? uDecl.Dimension : DxbcResourceDimension.Texture2D;
                    var val = ReadTexel(tex, coord.X, coord.Y, dim == DxbcResourceDimension.Texture2DArray ? coord.Z : 0);
                    WriteFloat4(state, ops[0], SwizzleReg4(val, ops[2]), saturate: false);
                }
                else
                {
                    WriteFloat4(state, ops[0], default, saturate: false);
                }
                break;
            }
            case DxbcOpcode.StoreUavTyped:
            {
                int slot = ops[0].Indices.Length > 0 ? (int)ops[0].Indices[0].Immediate : 0;
                if (ctx.Bindings.OutputTextures != null && ctx.Bindings.OutputTextures.TryGetValue(slot, out var tex))
                {
                    var coord = ReadInt4(ctx, state, ops[1]);
                    var val = ReadFloat4(ctx, state, ops[2]);
                    var dim = ctx.UavDecls.TryGetValue(slot, out var uDecl) ? uDecl.Dimension : DxbcResourceDimension.Texture2D;
                    WriteTexel(tex, coord.X, coord.Y, dim == DxbcResourceDimension.Texture2DArray ? coord.Z : 0, val);
                }
                break;
            }

            // Structured / Raw / TGSM loads & stores
            case DxbcOpcode.LdStructured:
                ExecuteLoadStructured(ctx, state, ops);
                break;
            case DxbcOpcode.StoreStructured:
                ExecuteStoreStructured(ctx, state, ops);
                break;
            case DxbcOpcode.LdRaw:
                ExecuteLoadRaw(ctx, state, ops);
                break;
            case DxbcOpcode.StoreRaw:
                ExecuteStoreRaw(ctx, state, ops);
                break;

            // Atomics
            case DxbcOpcode.AtomicIAdd:
            case DxbcOpcode.AtomicAnd:
            case DxbcOpcode.AtomicOr:
            case DxbcOpcode.AtomicXor:
            case DxbcOpcode.AtomicIMin:
            case DxbcOpcode.AtomicIMax:
            case DxbcOpcode.AtomicUMin:
            case DxbcOpcode.AtomicUMax:
            case DxbcOpcode.AtomicCmpStore:
            case DxbcOpcode.ImmAtomicIAdd:
            case DxbcOpcode.ImmAtomicAnd:
            case DxbcOpcode.ImmAtomicOr:
            case DxbcOpcode.ImmAtomicXor:
            case DxbcOpcode.ImmAtomicExch:
            case DxbcOpcode.ImmAtomicCmpExch:
            case DxbcOpcode.ImmAtomicIMin:
            case DxbcOpcode.ImmAtomicIMax:
            case DxbcOpcode.ImmAtomicUMin:
            case DxbcOpcode.ImmAtomicUMax:
                ExecuteAtomic(ctx, state, inst);
                break;

            default:
                throw new NotSupportedException($"Unsupported DXBC compute opcode {inst.Opcode}.");
        }
    }

    private static void ExecuteLd(ExecutionContext ctx, ThreadState state, DxbcInstruction inst)
    {
        var ops = inst.Operands;
        var coord = ReadInt4(ctx, state, ops[1]);
        int slot = ops[2].Indices.Length > 0 ? (int)ops[2].Indices[0].Immediate : 0;
        if (ctx.Bindings.InputTextures == null || !ctx.Bindings.InputTextures.TryGetValue(slot, out var tex))
        {
            WriteFloat4(state, ops[0], default, saturate: false);
            return;
        }
        var dim = ctx.ResDecls.TryGetValue(slot, out var d) ? d.Dimension : DxbcResourceDimension.Texture2D;
        int x = coord.X + (inst.HasTexOffset ? inst.TexOffsetU : 0);
        int y = coord.Y + (inst.HasTexOffset ? inst.TexOffsetV : 0);
        int slice = dim == DxbcResourceDimension.Texture2DArray ? coord.Z : 0;
        var val = ReadTexel(tex, x, y, slice);
        WriteFloat4(state, ops[0], SwizzleReg4(val, ops[2]), saturate: false);
    }

    private static void ExecuteSample(ExecutionContext ctx, ThreadState state, DxbcInstruction inst)
    {
        var ops = inst.Operands;
        var uv = ReadFloat4(ctx, state, ops[1]);
        int tSlot = ops[2].Indices.Length > 0 ? (int)ops[2].Indices[0].Immediate : 0;
        int sSlot = ops[3].Indices.Length > 0 ? (int)ops[3].Indices[0].Immediate : 0;
        if (ctx.Bindings.InputTextures == null || !ctx.Bindings.InputTextures.TryGetValue(tSlot, out var tex) || tex.Width <= 0 || tex.Height <= 0)
        {
            WriteFloat4(state, ops[0], default, saturate: false);
            return;
        }
        var dim = ctx.ResDecls.TryGetValue(tSlot, out var d) ? d.Dimension : DxbcResourceDimension.Texture2D;
        var sampler = ctx.Bindings.Samplers != null && ctx.Bindings.Samplers.TryGetValue(sSlot, out var s)
            ? s : new DxbcComputeSamplerState(FilterMode: 1, WrapMode: 1);

        int slice = dim == DxbcResourceDimension.Texture2DArray ? Math.Clamp((int)MathF.Round(uv.Z), 0, Math.Max(0, tex.ArraySize - 1)) : 0;
        float u = ApplyWrap(uv.X, sampler.WrapMode);
        float v = ApplyWrap(uv.Y, sampler.WrapMode);
        int offU = inst.HasTexOffset ? inst.TexOffsetU : 0;
        int offV = inst.HasTexOffset ? inst.TexOffsetV : 0;

        Reg4 sampled;
        if (sampler.FilterMode == 0)
        {
            int px = Math.Clamp((int)MathF.Floor(u * tex.Width) + offU, 0, tex.Width - 1);
            int py = Math.Clamp((int)MathF.Floor(v * tex.Height) + offV, 0, tex.Height - 1);
            sampled = ReadTexel(tex, px, py, slice);
        }
        else
        {
            float fx = u * tex.Width - 0.5f + offU;
            float fy = v * tex.Height - 0.5f + offV;
            int x0 = (int)MathF.Floor(fx);
            int y0 = (int)MathF.Floor(fy);
            float tx = fx - x0;
            float ty = fy - y0;
            int x1 = x0 + 1;
            int y1 = y0 + 1;
            var c00 = ReadTexelClamped(tex, x0, y0, slice, sampler.WrapMode);
            var c10 = ReadTexelClamped(tex, x1, y0, slice, sampler.WrapMode);
            var c01 = ReadTexelClamped(tex, x0, y1, slice, sampler.WrapMode);
            var c11 = ReadTexelClamped(tex, x1, y1, slice, sampler.WrapMode);
            sampled = LerpReg4(LerpReg4(c00, c10, tx), LerpReg4(c01, c11, tx), ty);
        }

        WriteFloat4(state, ops[0], SwizzleReg4(sampled, ops[2]), saturate: false);
    }

    private static void ExecuteGather4(ExecutionContext ctx, ThreadState state, DxbcInstruction inst)
    {
        var ops = inst.Operands;
        var uv = ReadFloat4(ctx, state, ops[1]);
        int tSlot = ops[2].Indices.Length > 0 ? (int)ops[2].Indices[0].Immediate : 0;
        int sSlot = ops[3].Indices.Length > 0 ? (int)ops[3].Indices[0].Immediate : 0;
        if (ctx.Bindings.InputTextures == null || !ctx.Bindings.InputTextures.TryGetValue(tSlot, out var tex) || tex.Width <= 0 || tex.Height <= 0)
        {
            WriteFloat4(state, ops[0], default, saturate: false);
            return;
        }
        var dim = ctx.ResDecls.TryGetValue(tSlot, out var d) ? d.Dimension : DxbcResourceDimension.Texture2D;
        var sampler = ctx.Bindings.Samplers != null && ctx.Bindings.Samplers.TryGetValue(sSlot, out var s)
            ? s : new DxbcComputeSamplerState(FilterMode: 0, WrapMode: 1);
        int slice = dim == DxbcResourceDimension.Texture2DArray ? Math.Clamp((int)MathF.Round(uv.Z), 0, Math.Max(0, tex.ArraySize - 1)) : 0;
        int comp = ops[3].SwizzleX;

        float fx = ApplyWrap(uv.X, sampler.WrapMode) * tex.Width - 0.5f + (inst.HasTexOffset ? inst.TexOffsetU : 0);
        float fy = ApplyWrap(uv.Y, sampler.WrapMode) * tex.Height - 0.5f + (inst.HasTexOffset ? inst.TexOffsetV : 0);
        int x0 = (int)MathF.Floor(fx);
        int y0 = (int)MathF.Floor(fy);

        // D3D11 gather4 order: (-,+), (+,+), (+,-), (-,-)
        var c01 = ReadTexelClamped(tex, x0, y0 + 1, slice, sampler.WrapMode);
        var c11 = ReadTexelClamped(tex, x0 + 1, y0 + 1, slice, sampler.WrapMode);
        var c10 = ReadTexelClamped(tex, x0 + 1, y0, slice, sampler.WrapMode);
        var c00 = ReadTexelClamped(tex, x0, y0, slice, sampler.WrapMode);

        var gathered = new Reg4(c01[comp], c11[comp], c10[comp], c00[comp]);
        WriteFloat4(state, ops[0], SwizzleReg4(gathered, ops[2]), saturate: false);
    }

    private static void ExecuteResInfo(ExecutionContext ctx, ThreadState state, DxbcInstruction inst)
    {
        var ops = inst.Operands;
        int mip = Math.Max(0, ReadInt4(ctx, state, ops[1]).X);
        var resOp = ops[2];
        int slot = resOp.Indices.Length > 0 ? (int)resOp.Indices[0].Immediate : 0;
        bool isUav = resOp.Type == DxbcOperandType.UnorderedAccessView;

        int w = 0, h = 0, d = 0, mips = 0;
        if (isUav)
        {
            var dim = ctx.UavDecls.TryGetValue(slot, out var ud) ? ud.Dimension : DxbcResourceDimension.Texture2D;
            if (dim is DxbcResourceDimension.StructuredBuffer or DxbcResourceDimension.RawBuffer or DxbcResourceDimension.Buffer)
            {
                if (ctx.Bindings.OutputBuffers != null && ctx.Bindings.OutputBuffers.TryGetValue(slot, out var uBuf))
                {
                    int byteLen = uBuf.Data.Length;
                    w = dim == DxbcResourceDimension.RawBuffer
                        ? byteLen
                        : (uBuf.Stride > 0 ? byteLen / uBuf.Stride : (ud != null && ud.Stride > 0 ? byteLen / (int)ud.Stride : byteLen / 4));
                }
            }
            else if (ctx.Bindings.OutputTextures != null && ctx.Bindings.OutputTextures.TryGetValue(slot, out var uTex))
            {
                w = Math.Max(1, uTex.Width >> mip);
                h = Math.Max(1, uTex.Height >> mip);
                d = dim is DxbcResourceDimension.Texture2DArray or DxbcResourceDimension.TextureCubeArray
                    ? Math.Max(1, uTex.ArraySize)
                    : (uTex.ArraySize > 1 ? uTex.ArraySize : 0);
                mips = uTex.MipCount;
            }
            else
            {
                WriteUInt4(state, ops[0], default);
                return;
            }
        }
        else
        {
            var dim = ctx.ResDecls.TryGetValue(slot, out var rd) ? rd.Dimension : DxbcResourceDimension.Texture2D;
            if (dim is DxbcResourceDimension.StructuredBuffer or DxbcResourceDimension.RawBuffer or DxbcResourceDimension.Buffer)
            {
                if (ctx.Bindings.InputBuffers != null && ctx.Bindings.InputBuffers.TryGetValue(slot, out var iBuf))
                {
                    int byteLen = iBuf.Data.Length;
                    w = dim == DxbcResourceDimension.RawBuffer
                        ? byteLen
                        : (iBuf.Stride > 0 ? byteLen / iBuf.Stride : (rd != null && rd.Stride > 0 ? byteLen / (int)rd.Stride : byteLen / 4));
                }
            }
            else if (ctx.Bindings.InputTextures != null && ctx.Bindings.InputTextures.TryGetValue(slot, out var tex))
            {
                w = Math.Max(1, tex.Width >> mip);
                h = Math.Max(1, tex.Height >> mip);
                d = dim is DxbcResourceDimension.Texture2DArray or DxbcResourceDimension.TextureCubeArray
                    ? Math.Max(1, tex.ArraySize)
                    : (tex.ArraySize > 1 ? tex.ArraySize : 0);
                mips = tex.MipCount;
            }
            else
            {
                WriteUInt4(state, ops[0], default);
                return;
            }
        }

        uint mode = inst.Controls & 3u;
        if (mode == 2u)
        {
            WriteUInt4(state, ops[0], SwizzleUInt4(new UReg4((uint)w, (uint)h, (uint)d, (uint)mips), resOp));
        }
        else if (mode == 1u)
        {
            WriteFloat4(state, ops[0], SwizzleReg4(new Reg4(w > 0 ? 1f / w : 0f, h > 0 ? 1f / h : 0f, d > 0 ? 1f / d : 0f, mips), resOp), saturate: false);
        }
        else
        {
            WriteFloat4(state, ops[0], SwizzleReg4(new Reg4(w, h, d, mips), resOp), saturate: false);
        }
    }

    private static void ExecuteLoadStructured(ExecutionContext ctx, ThreadState state, DxbcOperand[] ops)
    {
        uint elemIdx = ReadUInt4(ctx, state, ops[1]).X;
        uint byteOff = ReadUInt4(ctx, state, ops[2]).X;
        var resOp = ops[3];
        uint[] resultWords = new uint[4];
        int slot = resOp.Indices.Length > 0 ? (int)resOp.Indices[0].Immediate : 0;

        if (resOp.Type == DxbcOperandType.ThreadGroupSharedMemory)
        {
            if (ctx.TgsmDecls.TryGetValue(slot, out var decl) && ctx.TgsmMemory.TryGetValue(slot, out var mem))
            {
                uint strideWords = Math.Max(1u, decl.Stride / 4u);
                long wordBase = (long)elemIdx * strideWords + (byteOff >> 2);
                for (int c = 0; c < 4; c++)
                {
                    long idx = wordBase + c;
                    resultWords[c] = (ulong)idx < (ulong)mem.Length ? mem[idx] : 0u;
                }
            }
        }
        else
        {
            var dict = resOp.Type == DxbcOperandType.UnorderedAccessView ? ctx.Bindings.OutputBuffers : ctx.Bindings.InputBuffers;
            if (dict != null && dict.TryGetValue(slot, out var buf))
            {
                long baseByte = (long)elemIdx * buf.Stride + byteOff;
                for (int c = 0; c < 4; c++)
                {
                    long pos = baseByte + c * 4L;
                    resultWords[c] = pos >= 0 && pos + 4 <= buf.Data.Length
                        ? BinaryPrimitives.ReadUInt32LittleEndian(buf.Data.AsSpan((int)pos, 4))
                        : 0u;
                }
            }
        }

        var raw = new UReg4(resultWords[0], resultWords[1], resultWords[2], resultWords[3]);
        WriteUInt4(state, ops[0], SwizzleUInt4(raw, resOp));
    }

    private static void ExecuteStoreStructured(ExecutionContext ctx, ThreadState state, DxbcOperand[] ops)
    {
        var dstOp = ops[0];
        uint elemIdx = ReadUInt4(ctx, state, ops[1]).X;
        uint byteOff = ReadUInt4(ctx, state, ops[2]).X;
        var val = ReadUInt4(ctx, state, ops[3]);
        byte mask = dstOp.WriteMask == 0 ? (byte)0xF : dstOp.WriteMask;
        int slot = dstOp.Indices.Length > 0 ? (int)dstOp.Indices[0].Immediate : 0;

        if (dstOp.Type == DxbcOperandType.ThreadGroupSharedMemory)
        {
            if (!ctx.TgsmDecls.TryGetValue(slot, out var decl) || !ctx.TgsmMemory.TryGetValue(slot, out var mem))
            {
                return;
            }
            uint strideWords = Math.Max(1u, decl.Stride / 4u);
            long wordBase = (long)elemIdx * strideWords + (byteOff >> 2);
            int c = 0;
            for (int lane = 0; lane < 4; lane++)
            {
                if ((mask & (1 << lane)) == 0) continue;
                long idx = wordBase + c++;
                if ((ulong)idx < (ulong)mem.Length) mem[idx] = val[lane];
            }
            return;
        }

        if (ctx.Bindings.OutputBuffers == null || !ctx.Bindings.OutputBuffers.TryGetValue(slot, out var buf))
        {
            return;
        }
        long baseByte = (long)elemIdx * buf.Stride + byteOff;
        int off = 0;
        for (int lane = 0; lane < 4; lane++)
        {
            if ((mask & (1 << lane)) == 0) continue;
            long pos = baseByte + off * 4L;
            off++;
            if (pos >= 0 && pos + 4 <= buf.Data.Length)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(buf.Data.AsSpan((int)pos, 4), val[lane]);
            }
        }
    }

    private static void ExecuteLoadRaw(ExecutionContext ctx, ThreadState state, DxbcOperand[] ops)
    {
        uint byteOff = ReadUInt4(ctx, state, ops[1]).X;
        var resOp = ops[2];
        uint[] words = new uint[4];
        int slot = resOp.Indices.Length > 0 ? (int)resOp.Indices[0].Immediate : 0;

        if (resOp.Type == DxbcOperandType.ThreadGroupSharedMemory)
        {
            if (ctx.TgsmMemory.TryGetValue(slot, out var mem))
            {
                long wb = byteOff >> 2;
                for (int c = 0; c < 4; c++)
                {
                    words[c] = (ulong)(wb + c) < (ulong)mem.Length ? mem[wb + c] : 0u;
                }
            }
        }
        else
        {
            var dict = resOp.Type == DxbcOperandType.UnorderedAccessView ? ctx.Bindings.OutputBuffers : ctx.Bindings.InputBuffers;
            if (dict != null && dict.TryGetValue(slot, out var buf))
            {
                for (int c = 0; c < 4; c++)
                {
                    long pos = byteOff + c * 4L;
                    words[c] = pos >= 0 && pos + 4 <= buf.Data.Length
                        ? BinaryPrimitives.ReadUInt32LittleEndian(buf.Data.AsSpan((int)pos, 4))
                        : 0u;
                }
            }
        }

        WriteUInt4(state, ops[0], SwizzleUInt4(new UReg4(words[0], words[1], words[2], words[3]), resOp));
    }

    private static void ExecuteStoreRaw(ExecutionContext ctx, ThreadState state, DxbcOperand[] ops)
    {
        var dstOp = ops[0];
        uint byteOff = ReadUInt4(ctx, state, ops[1]).X;
        var val = ReadUInt4(ctx, state, ops[2]);
        byte mask = dstOp.WriteMask == 0 ? (byte)0xF : dstOp.WriteMask;
        int slot = dstOp.Indices.Length > 0 ? (int)dstOp.Indices[0].Immediate : 0;

        if (dstOp.Type == DxbcOperandType.ThreadGroupSharedMemory)
        {
            if (!ctx.TgsmMemory.TryGetValue(slot, out var mem))
            {
                return;
            }
            long wb = byteOff >> 2;
            int c = 0;
            for (int lane = 0; lane < 4; lane++)
            {
                if ((mask & (1 << lane)) == 0) continue;
                long idx = wb + c++;
                if ((ulong)idx < (ulong)mem.Length) mem[idx] = val[lane];
            }
            return;
        }

        if (ctx.Bindings.OutputBuffers == null || !ctx.Bindings.OutputBuffers.TryGetValue(slot, out var buf))
        {
            return;
        }
        int off = 0;
        for (int lane = 0; lane < 4; lane++)
        {
            if ((mask & (1 << lane)) == 0) continue;
            long pos = byteOff + off * 4L;
            off++;
            if (pos >= 0 && pos + 4 <= buf.Data.Length)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(buf.Data.AsSpan((int)pos, 4), val[lane]);
            }
        }
    }

    private static void ExecuteAtomic(ExecutionContext ctx, ThreadState state, DxbcInstruction inst)
    {
        var ops = inst.Operands;
        bool isImm = inst.Opcode >= DxbcOpcode.ImmAtomicIAdd;
        int targetIdx = isImm ? 1 : 0;
        var targetOp = ops[targetIdx];
        var addr = ReadUInt4(ctx, state, ops[targetIdx + 1]);
        uint arg0 = ReadUInt4(ctx, state, ops[targetIdx + 2]).X;
        uint arg1 = inst.Opcode is DxbcOpcode.AtomicCmpStore or DxbcOpcode.ImmAtomicCmpExch
            ? ReadUInt4(ctx, state, ops[targetIdx + 3]).X : 0u;

        uint ReadWord(out bool valid, out Action<uint> writeWord)
        {
            int slot = targetOp.Indices.Length > 0 ? (int)targetOp.Indices[0].Immediate : 0;
            if (targetOp.Type == DxbcOperandType.ThreadGroupSharedMemory)
            {
                if (ctx.TgsmDecls.TryGetValue(slot, out var decl) && ctx.TgsmMemory.TryGetValue(slot, out var mem))
                {
                    uint strideWords = Math.Max(1u, decl.Stride / 4u);
                    long wIdx = decl.IsStructured ? (long)addr.X * strideWords + (addr.Y >> 2) : (addr.X >> 2);
                    if ((ulong)wIdx < (ulong)mem.Length)
                    {
                        valid = true;
                        writeWord = v => mem[wIdx] = v;
                        return mem[wIdx];
                    }
                }
                valid = false;
                writeWord = _ => { };
                return 0u;
            }

            if (ctx.Bindings.OutputBuffers != null && ctx.Bindings.OutputBuffers.TryGetValue(slot, out var buf))
            {
                bool isStructured = ctx.UavDecls.TryGetValue(slot, out var uDecl)
                    && uDecl.Dimension == DxbcResourceDimension.StructuredBuffer;
                long bytePos = isStructured
                    ? (long)addr.X * buf.Stride + addr.Y
                    : addr.X;
                if (bytePos >= 0 && bytePos + 4 <= buf.Data.Length)
                {
                    valid = true;
                    int offset = (int)bytePos;
                    writeWord = v => BinaryPrimitives.WriteUInt32LittleEndian(buf.Data.AsSpan(offset, 4), v);
                    return BinaryPrimitives.ReadUInt32LittleEndian(buf.Data.AsSpan(offset, 4));
                }
            }
            valid = false;
            writeWord = _ => { };
            return 0u;
        }

        uint prev = ReadWord(out bool valid, out var write);
        if (valid)
        {
            uint next = inst.Opcode switch
            {
                DxbcOpcode.AtomicIAdd or DxbcOpcode.ImmAtomicIAdd => unchecked(prev + arg0),
                DxbcOpcode.AtomicAnd or DxbcOpcode.ImmAtomicAnd => prev & arg0,
                DxbcOpcode.AtomicOr or DxbcOpcode.ImmAtomicOr => prev | arg0,
                DxbcOpcode.AtomicXor or DxbcOpcode.ImmAtomicXor => prev ^ arg0,
                DxbcOpcode.AtomicIMin or DxbcOpcode.ImmAtomicIMin => unchecked((uint)Math.Min((int)prev, (int)arg0)),
                DxbcOpcode.AtomicIMax or DxbcOpcode.ImmAtomicIMax => unchecked((uint)Math.Max((int)prev, (int)arg0)),
                DxbcOpcode.AtomicUMin or DxbcOpcode.ImmAtomicUMin => Math.Min(prev, arg0),
                DxbcOpcode.AtomicUMax or DxbcOpcode.ImmAtomicUMax => Math.Max(prev, arg0),
                DxbcOpcode.ImmAtomicExch => arg0,
                DxbcOpcode.AtomicCmpStore or DxbcOpcode.ImmAtomicCmpExch => prev == arg0 ? arg1 : prev,
                _ => prev
            };
            write(next);
        }

        if (isImm && ops[0].Type != DxbcOperandType.Null)
        {
            WriteUInt4(state, ops[0], new UReg4(prev, prev, prev, prev));
        }
    }

    private static Reg4 ReadTexelClamped(DxbcComputeTextureData tex, int x, int y, int slice, int wrapMode)
    {
        if (wrapMode == 0) // Repeat
        {
            x = ((x % tex.Width) + tex.Width) % tex.Width;
            y = ((y % tex.Height) + tex.Height) % tex.Height;
        }
        else
        {
            x = Math.Clamp(x, 0, tex.Width - 1);
            y = Math.Clamp(y, 0, tex.Height - 1);
        }
        return ReadTexel(tex, x, y, slice);
    }

    private static Reg4 ReadTexel(DxbcComputeTextureData tex, int x, int y, int slice)
    {
        if ((uint)x >= (uint)tex.Width || (uint)y >= (uint)tex.Height || (uint)slice >= (uint)Math.Max(1, tex.ArraySize))
        {
            return default;
        }

        int pixelIndex = (slice * tex.Height + y) * tex.Width + x;
        var span = tex.Pixels.AsSpan();
        return tex.Format switch
        {
            DxbcImageFormat.Rgba32Float => new Reg4(
                BinaryPrimitives.ReadSingleLittleEndian(span[(pixelIndex * 16 + 0)..]),
                BinaryPrimitives.ReadSingleLittleEndian(span[(pixelIndex * 16 + 4)..]),
                BinaryPrimitives.ReadSingleLittleEndian(span[(pixelIndex * 16 + 8)..]),
                BinaryPrimitives.ReadSingleLittleEndian(span[(pixelIndex * 16 + 12)..])),
            DxbcImageFormat.Rgba16Float => new Reg4(
                (float)BinaryPrimitives.ReadHalfLittleEndian(span[(pixelIndex * 8 + 0)..]),
                (float)BinaryPrimitives.ReadHalfLittleEndian(span[(pixelIndex * 8 + 2)..]),
                (float)BinaryPrimitives.ReadHalfLittleEndian(span[(pixelIndex * 8 + 4)..]),
                (float)BinaryPrimitives.ReadHalfLittleEndian(span[(pixelIndex * 8 + 6)..])),
            DxbcImageFormat.Rgba8Unorm => new Reg4(
                span[pixelIndex * 4 + 0] / 255f,
                span[pixelIndex * 4 + 1] / 255f,
                span[pixelIndex * 4 + 2] / 255f,
                span[pixelIndex * 4 + 3] / 255f),
            DxbcImageFormat.Rg16Float => new Reg4(
                (float)BinaryPrimitives.ReadHalfLittleEndian(span[(pixelIndex * 4 + 0)..]),
                (float)BinaryPrimitives.ReadHalfLittleEndian(span[(pixelIndex * 4 + 2)..]),
                0f, 1f),
            DxbcImageFormat.R32Float => new Reg4(
                BinaryPrimitives.ReadSingleLittleEndian(span[(pixelIndex * 4)..]),
                0f, 0f, 1f),
            DxbcImageFormat.Rg8Unorm => new Reg4(
                span[pixelIndex * 2 + 0] / 255f,
                span[pixelIndex * 2 + 1] / 255f,
                0f, 1f),
            DxbcImageFormat.R16Float => new Reg4(
                (float)BinaryPrimitives.ReadHalfLittleEndian(span[(pixelIndex * 2)..]),
                0f, 0f, 1f),
            DxbcImageFormat.R16Unorm => new Reg4(
                BinaryPrimitives.ReadUInt16LittleEndian(span[(pixelIndex * 2)..]) / 65535f,
                0f, 0f, 1f),
            DxbcImageFormat.R8Unorm => new Reg4(span[pixelIndex] / 255f, 0f, 0f, 1f),
            DxbcImageFormat.A8Unorm => new Reg4(0f, 0f, 0f, span[pixelIndex] / 255f),
            _ => default
        };
    }

    private static void WriteTexel(DxbcComputeTextureData tex, int x, int y, int slice, Reg4 value)
    {
        if ((uint)x >= (uint)tex.Width || (uint)y >= (uint)tex.Height || (uint)slice >= (uint)Math.Max(1, tex.ArraySize))
        {
            return;
        }

        int pixelIndex = (slice * tex.Height + y) * tex.Width + x;
        var span = tex.Pixels.AsSpan();
        switch (tex.Format)
        {
            case DxbcImageFormat.Rgba32Float:
                BinaryPrimitives.WriteSingleLittleEndian(span[(pixelIndex * 16 + 0)..], value.X);
                BinaryPrimitives.WriteSingleLittleEndian(span[(pixelIndex * 16 + 4)..], value.Y);
                BinaryPrimitives.WriteSingleLittleEndian(span[(pixelIndex * 16 + 8)..], value.Z);
                BinaryPrimitives.WriteSingleLittleEndian(span[(pixelIndex * 16 + 12)..], value.W);
                break;
            case DxbcImageFormat.Rgba16Float:
                BinaryPrimitives.WriteHalfLittleEndian(span[(pixelIndex * 8 + 0)..], (Half)value.X);
                BinaryPrimitives.WriteHalfLittleEndian(span[(pixelIndex * 8 + 2)..], (Half)value.Y);
                BinaryPrimitives.WriteHalfLittleEndian(span[(pixelIndex * 8 + 4)..], (Half)value.Z);
                BinaryPrimitives.WriteHalfLittleEndian(span[(pixelIndex * 8 + 6)..], (Half)value.W);
                break;
            case DxbcImageFormat.Rgba8Unorm:
                span[pixelIndex * 4 + 0] = FloatToUnorm8(value.X);
                span[pixelIndex * 4 + 1] = FloatToUnorm8(value.Y);
                span[pixelIndex * 4 + 2] = FloatToUnorm8(value.Z);
                span[pixelIndex * 4 + 3] = FloatToUnorm8(value.W);
                break;
            case DxbcImageFormat.Rg16Float:
                BinaryPrimitives.WriteHalfLittleEndian(span[(pixelIndex * 4 + 0)..], (Half)value.X);
                BinaryPrimitives.WriteHalfLittleEndian(span[(pixelIndex * 4 + 2)..], (Half)value.Y);
                break;
            case DxbcImageFormat.R32Float:
                BinaryPrimitives.WriteSingleLittleEndian(span[(pixelIndex * 4)..], value.X);
                break;
            case DxbcImageFormat.Rg8Unorm:
                span[pixelIndex * 2 + 0] = FloatToUnorm8(value.X);
                span[pixelIndex * 2 + 1] = FloatToUnorm8(value.Y);
                break;
            case DxbcImageFormat.R16Float:
                BinaryPrimitives.WriteHalfLittleEndian(span[(pixelIndex * 2)..], (Half)value.X);
                break;
            case DxbcImageFormat.R16Unorm:
                BinaryPrimitives.WriteUInt16LittleEndian(span[(pixelIndex * 2)..], (ushort)MathF.Round(Math.Clamp(value.X, 0f, 1f) * 65535f));
                break;
            case DxbcImageFormat.R8Unorm:
                span[pixelIndex] = FloatToUnorm8(value.X);
                break;
            case DxbcImageFormat.A8Unorm:
                span[pixelIndex] = FloatToUnorm8(value.W);
                break;
        }
    }

    private static float ApplyWrap(float u, int wrapMode) => wrapMode switch
    {
        0 => u - MathF.Floor(u),
        _ => Math.Clamp(u, 0f, 1f)
    };

    private static Reg4 LerpReg4(Reg4 a, Reg4 b, float t) =>
        new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t, a.W + (b.W - a.W) * t);

    private static byte FloatToUnorm8(float v) =>
        float.IsNaN(v) ? (byte)0 : (byte)MathF.Round(Math.Clamp(v, 0f, 1f) * 255f);

    private static int FloatToInt(float v) =>
        float.IsNaN(v) ? 0 : (v >= int.MaxValue ? int.MaxValue : (v <= int.MinValue ? int.MinValue : (int)MathF.Truncate(v)));

    private static uint FloatToUInt(float v) =>
        float.IsNaN(v) || v <= 0f ? 0u : (v >= uint.MaxValue ? uint.MaxValue : (uint)MathF.Truncate(v));

    private static bool EvalCondition(ExecutionContext ctx, ThreadState state, DxbcOperand op, bool testNonZero)
    {
        uint v = ReadUInt4(ctx, state, op).X;
        return testNonZero ? v != 0u : v == 0u;
    }

    private static void ApplyUnaryFloat(ExecutionContext ctx, ThreadState state, DxbcOperand[] ops, Func<float, float> f, bool saturate)
    {
        var a = ReadFloat4(ctx, state, ops[1]);
        WriteFloat4(state, ops[0], new Reg4(f(a.X), f(a.Y), f(a.Z), f(a.W)), saturate);
    }

    private static void CompareFloat(ExecutionContext ctx, ThreadState state, DxbcOperand[] ops, Func<float, float, bool> cmp)
    {
        var a = ReadFloat4(ctx, state, ops[1]);
        var b = ReadFloat4(ctx, state, ops[2]);
        WriteUInt4(state, ops[0], new UReg4(
            cmp(a.X, b.X) ? 0xFFFFFFFFu : 0u, cmp(a.Y, b.Y) ? 0xFFFFFFFFu : 0u,
            cmp(a.Z, b.Z) ? 0xFFFFFFFFu : 0u, cmp(a.W, b.W) ? 0xFFFFFFFFu : 0u));
    }

    private static void CompareInt(ExecutionContext ctx, ThreadState state, DxbcOperand[] ops, Func<int, int, bool> cmp)
    {
        var a = ReadInt4(ctx, state, ops[1]);
        var b = ReadInt4(ctx, state, ops[2]);
        WriteUInt4(state, ops[0], new UReg4(
            cmp(a.X, b.X) ? 0xFFFFFFFFu : 0u, cmp(a.Y, b.Y) ? 0xFFFFFFFFu : 0u,
            cmp(a.Z, b.Z) ? 0xFFFFFFFFu : 0u, cmp(a.W, b.W) ? 0xFFFFFFFFu : 0u));
    }

    private static void CompareUInt(ExecutionContext ctx, ThreadState state, DxbcOperand[] ops, Func<uint, uint, bool> cmp)
    {
        var a = ReadUInt4(ctx, state, ops[1]);
        var b = ReadUInt4(ctx, state, ops[2]);
        WriteUInt4(state, ops[0], new UReg4(
            cmp(a.X, b.X) ? 0xFFFFFFFFu : 0u, cmp(a.Y, b.Y) ? 0xFFFFFFFFu : 0u,
            cmp(a.Z, b.Z) ? 0xFFFFFFFFu : 0u, cmp(a.W, b.W) ? 0xFFFFFFFFu : 0u));
    }

    private static UReg4 ReadRawBits(ExecutionContext ctx, ThreadState state, DxbcOperand op)
    {
        UReg4 raw;
        switch (op.Type)
        {
            case DxbcOperandType.Temp:
                if (op.Indices.Length > 0 && op.Indices[0].Immediate < (uint)state.Temps.Length)
                {
                    raw = state.Temps[op.Indices[0].Immediate];
                }
                else
                {
                    raw = default;
                }
                break;
            case DxbcOperandType.IndexableTemp:
            {
                if (op.Indices.Length >= 2
                    && state.IndexableTemps.TryGetValue((int)op.Indices[0].Immediate, out var arr))
                {
                    int idx = EvalIndex(ctx, state, op.Indices[1]);
                    raw = (uint)idx < (uint)arr.Length ? arr[idx] : default;
                }
                else
                {
                    raw = default;
                }
                break;
            }
            case DxbcOperandType.Immediate32:
                if (op.ImmediateValues.Length >= 4)
                {
                    raw = new UReg4(op.ImmediateValues[0], op.ImmediateValues[1], op.ImmediateValues[2], op.ImmediateValues[3]);
                }
                else if (op.ImmediateValues.Length >= 1)
                {
                    raw = new UReg4(op.ImmediateValues[0], op.ImmediateValues[0], op.ImmediateValues[0], op.ImmediateValues[0]);
                }
                else
                {
                    raw = default;
                }
                break;
            case DxbcOperandType.ConstantBuffer:
            {
                if (op.Indices.Length >= 2)
                {
                    int slot = (int)op.Indices[0].Immediate;
                    int vecIndex = EvalIndex(ctx, state, op.Indices[1]);
                    raw = ReadConstantBufferVec4(ctx.Bindings, slot, vecIndex);
                }
                else
                {
                    raw = default;
                }
                break;
            }
            case DxbcOperandType.ImmediateConstantBuffer:
            {
                if (op.Indices.Length >= 1)
                {
                    int vecIndex = EvalIndex(ctx, state, op.Indices[0]);
                    var icb = ctx.Program.ImmediateConstantBuffer;
                    int b = vecIndex * 4;
                    raw = b >= 0 && b + 4 <= icb.Length
                        ? new UReg4(icb[b], icb[b + 1], icb[b + 2], icb[b + 3])
                        : default;
                }
                else
                {
                    raw = default;
                }
                break;
            }
            case DxbcOperandType.InputThreadId:
                raw = new UReg4(state.GlobalId.X, state.GlobalId.Y, state.GlobalId.Z, 0u);
                break;
            case DxbcOperandType.InputThreadGroupId:
                raw = new UReg4(state.GroupId.X, state.GroupId.Y, state.GroupId.Z, 0u);
                break;
            case DxbcOperandType.InputThreadIdInGroup:
                raw = new UReg4(state.LocalId.X, state.LocalId.Y, state.LocalId.Z, 0u);
                break;
            case DxbcOperandType.InputThreadIdInGroupFlattened:
                raw = new UReg4(state.FlattenedId, state.FlattenedId, state.FlattenedId, state.FlattenedId);
                break;
            default:
                throw new NotSupportedException($"Unsupported DXBC compute source operand {op.Type}.");
        }

        return SwizzleUInt4(raw, op);
    }

    private static Reg4 ReadFloat4(ExecutionContext ctx, ThreadState state, DxbcOperand op)
    {
        var bits = ReadRawBits(ctx, state, op);
        float x = BitConverter.UInt32BitsToSingle(bits.X);
        float y = BitConverter.UInt32BitsToSingle(bits.Y);
        float z = BitConverter.UInt32BitsToSingle(bits.Z);
        float w = BitConverter.UInt32BitsToSingle(bits.W);
        if (op.Absolute) { x = MathF.Abs(x); y = MathF.Abs(y); z = MathF.Abs(z); w = MathF.Abs(w); }
        if (op.Negate) { x = -x; y = -y; z = -z; w = -w; }
        return new Reg4(x, y, z, w);
    }

    private static IReg4 ReadInt4(ExecutionContext ctx, ThreadState state, DxbcOperand op)
    {
        var bits = ReadRawBits(ctx, state, op);
        int x = unchecked((int)bits.X), y = unchecked((int)bits.Y), z = unchecked((int)bits.Z), w = unchecked((int)bits.W);
        if (op.Absolute)
        {
            x = x == int.MinValue ? x : Math.Abs(x);
            y = y == int.MinValue ? y : Math.Abs(y);
            z = z == int.MinValue ? z : Math.Abs(z);
            w = w == int.MinValue ? w : Math.Abs(w);
        }
        if (op.Negate)
        {
            x = unchecked(-x); y = unchecked(-y); z = unchecked(-z); w = unchecked(-w);
        }
        return new IReg4(x, y, z, w);
    }

    private static UReg4 ReadUInt4(ExecutionContext ctx, ThreadState state, DxbcOperand op) => ReadRawBits(ctx, state, op);

    private static void WriteFloat4(ThreadState state, DxbcOperand dst, Reg4 value, bool saturate)
    {
        if (dst.Type == DxbcOperandType.Null) return;
        if (saturate)
        {
            value = new Reg4(
                Math.Clamp(value.X, 0f, 1f), Math.Clamp(value.Y, 0f, 1f),
                Math.Clamp(value.Z, 0f, 1f), Math.Clamp(value.W, 0f, 1f));
        }

        WriteUInt4(state, dst, new UReg4(
            BitConverter.SingleToUInt32Bits(value.X), BitConverter.SingleToUInt32Bits(value.Y),
            BitConverter.SingleToUInt32Bits(value.Z), BitConverter.SingleToUInt32Bits(value.W)));
    }

    private static void WriteInt4(ThreadState state, DxbcOperand dst, IReg4 value) =>
        WriteUInt4(state, dst, new UReg4(unchecked((uint)value.X), unchecked((uint)value.Y), unchecked((uint)value.Z), unchecked((uint)value.W)));

    private static void WriteUInt4(ThreadState state, DxbcOperand dst, UReg4 value)
    {
        if (dst.Type == DxbcOperandType.Null) return;
        byte mask = dst.ComponentCount == 1 ? (byte)1 : (dst.WriteMask == 0 ? (byte)0xF : dst.WriteMask);

        ref UReg4 target = ref GetDestRef(state, dst, out bool valid);
        if (!valid) return;
        if ((mask & 1) != 0) target.X = value.X;
        if ((mask & 2) != 0) target.Y = value.Y;
        if ((mask & 4) != 0) target.Z = value.Z;
        if ((mask & 8) != 0) target.W = value.W;
    }

    private static ref UReg4 GetDestRef(ThreadState state, DxbcOperand dst, out bool valid)
    {
        if (dst.Type == DxbcOperandType.Temp && dst.Indices.Length > 0)
        {
            uint reg = dst.Indices[0].Immediate;
            if (reg < (uint)state.Temps.Length)
            {
                valid = true;
                return ref state.Temps[reg];
            }
        }
        else if (dst.Type == DxbcOperandType.IndexableTemp
            && dst.Indices.Length >= 2
            && state.IndexableTemps.TryGetValue((int)dst.Indices[0].Immediate, out var arr))
        {
            int idx = state.Context != null ? EvalIndex(state.Context, state, dst.Indices[1]) : unchecked((int)dst.Indices[1].Immediate);
            if ((uint)idx < (uint)arr.Length)
            {
                valid = true;
                return ref arr[idx];
            }
        }
        valid = false;
        return ref state.DummyDest;
    }

    private static int EvalIndex(ExecutionContext ctx, ThreadState state, DxbcOperandIndex index)
    {
        int val = unchecked((int)index.Immediate);
        if (index.IsRelative && index.Relative != null)
        {
            val = unchecked(val + ReadInt4(ctx, state, index.Relative).X);
        }
        return val;
    }

    private static UReg4 ReadConstantBufferVec4(DxbcComputeResourceBindings bindings, int slot, int vecIndex)
    {
        if (!bindings.ConstantBuffers.TryGetValue(slot, out var bytes) || vecIndex < 0)
        {
            return default;
        }
        int offset = vecIndex * 16;
        uint x = offset + 4 <= bytes.Length ? BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4)) : 0u;
        uint y = offset + 8 <= bytes.Length ? BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4, 4)) : 0u;
        uint z = offset + 12 <= bytes.Length ? BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 8, 4)) : 0u;
        uint w = offset + 16 <= bytes.Length ? BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 12, 4)) : 0u;
        return new UReg4(x, y, z, w);
    }

    private static UReg4 SwizzleUInt4(UReg4 v, DxbcOperand op)
    {
        if (op.ComponentCount == 1) return new UReg4(v.X, v.X, v.X, v.X);
        return op.SelectionMode switch
        {
            DxbcOperandSelectionMode.Swizzle => new UReg4(v[op.SwizzleX], v[op.SwizzleY], v[op.SwizzleZ], v[op.SwizzleW]),
            DxbcOperandSelectionMode.Select1 => new UReg4(v[op.SwizzleX], v[op.SwizzleX], v[op.SwizzleX], v[op.SwizzleX]),
            _ => v
        };
    }

    private static Reg4 SwizzleReg4(Reg4 v, DxbcOperand op)
    {
        if (op.ComponentCount == 1) return new Reg4(v.X, v.X, v.X, v.X);
        return op.SelectionMode switch
        {
            DxbcOperandSelectionMode.Swizzle => new Reg4(v[op.SwizzleX], v[op.SwizzleY], v[op.SwizzleZ], v[op.SwizzleW]),
            DxbcOperandSelectionMode.Select1 => new Reg4(v[op.SwizzleX], v[op.SwizzleX], v[op.SwizzleX], v[op.SwizzleX]),
            _ => v
        };
    }

    private static uint FirstBitHi(uint v) => v == 0 ? 0xFFFFFFFFu : (uint)BitOperations.LeadingZeroCount(v);
    private static uint FirstBitLo(uint v) => v == 0 ? 0xFFFFFFFFu : (uint)BitOperations.TrailingZeroCount(v);

    private static uint ReverseBits(uint v)
    {
        uint r = 0;
        for (int i = 0; i < 32; i++)
        {
            r = (r << 1) | (v & 1u);
            v >>= 1;
        }
        return r;
    }

    private static uint BitfieldExtractU(uint value, uint offset, uint width)
    {
        int w = (int)(width & 31u);
        int o = (int)(offset & 31u);
        if (w == 0) return 0u;
        if (w + o < 32) return (value << (32 - w - o)) >> (32 - w);
        return value >> o;
    }

    private static int BitfieldExtractI(int value, uint offset, uint width)
    {
        int w = (int)(width & 31u);
        int o = (int)(offset & 31u);
        if (w == 0) return 0;
        if (w + o < 32) return (value << (32 - w - o)) >> (32 - w);
        return value >> o;
    }

    private static uint BitfieldInsert(uint baseVal, uint insertVal, uint offset, uint width)
    {
        int w = (int)(width & 31u);
        int o = (int)(offset & 31u);
        if (w == 0) return baseVal;
        uint mask = ((1u << w) - 1u) << o;
        return ((insertVal << o) & mask) | (baseVal & ~mask);
    }

    private struct Reg4(float x, float y, float z, float w)
    {
        public float X = x, Y = y, Z = z, W = w;
        public float this[int i] => i switch { 0 => X, 1 => Y, 2 => Z, _ => W };
    }

    private struct IReg4(int x, int y, int z, int w)
    {
        public int X = x, Y = y, Z = z, W = w;
    }

    private struct UReg4(uint x, uint y, uint z, uint w)
    {
        public uint X = x, Y = y, Z = z, W = w;
        public uint this[int i] => i switch { 0 => X, 1 => Y, 2 => Z, _ => W };
    }

    private sealed class ThreadState
    {
        public readonly UReg4[] Temps;
        public readonly Dictionary<int, UReg4[]> IndexableTemps = [];
        public ExecutionContext? Context;
        public UReg4 DummyDest;
        public (uint X, uint Y, uint Z) GroupId;
        public (uint X, uint Y, uint Z) LocalId;
        public (uint X, uint Y, uint Z) GlobalId;
        public uint FlattenedId;
        public int Pc;
        public int Steps;
        public bool Terminated;
        public bool AtBarrier;

        public ThreadState(int tempCount, IReadOnlyList<DxbcIndexableTempDecl> indexableTemps)
        {
            Temps = new UReg4[Math.Max(1, tempCount)];
            foreach (var x in indexableTemps)
            {
                IndexableTemps[x.Index] = new UReg4[Math.Max(1u, x.RegisterCount)];
            }
        }

        public void Reset((uint X, uint Y, uint Z) groupId, (uint X, uint Y, uint Z) localId, (uint X, uint Y, uint Z) globalId, uint flattenedId)
        {
            Array.Clear(Temps);
            foreach (var arr in IndexableTemps.Values) Array.Clear(arr);
            GroupId = groupId;
            LocalId = localId;
            GlobalId = globalId;
            FlattenedId = flattenedId;
            Pc = 0;
            Steps = 0;
            Terminated = false;
            AtBarrier = false;
        }
    }

    private sealed record SwitchTable(Dictionary<int, int> Cases, int DefaultTarget);

    private sealed class ControlFlowMap
    {
        public Dictionary<int, int> IfFalseTarget { get; } = [];
        public Dictionary<int, int> ElseEndIfTarget { get; } = [];
        public Dictionary<int, int> EndLoopStartTarget { get; } = [];
        public Dictionary<int, int> BreakTarget { get; } = [];
        public Dictionary<int, int> ContinueTarget { get; } = [];
        public Dictionary<int, SwitchTable> SwitchTargets { get; } = [];

        public static ControlFlowMap Build(IReadOnlyList<DxbcInstruction> instructions)
        {
            var map = new ControlFlowMap();
            var ifStack = new Stack<(int IfPc, int? ElsePc)>();
            var loopStack = new Stack<(int LoopPc, bool IsSwitch, List<int> Breaks, List<int> Continues, SwitchTable? SwTable)>();

            for (int i = 0; i < instructions.Count; i++)
            {
                switch (instructions[i].Opcode)
                {
                    case DxbcOpcode.If:
                        ifStack.Push((i, null));
                        break;
                    case DxbcOpcode.Else:
                    {
                        if (ifStack.Count == 0)
                        {
                            throw new InvalidDataException($"DXBC 'else' at instruction {i} without matching 'if'.");
                        }
                        var top = ifStack.Pop();
                        if (top.ElsePc.HasValue)
                        {
                            throw new InvalidDataException($"Duplicate DXBC 'else' at instruction {i}.");
                        }
                        map.IfFalseTarget[top.IfPc] = i + 1;
                        ifStack.Push((top.IfPc, i));
                        break;
                    }
                    case DxbcOpcode.EndIf:
                    {
                        if (ifStack.Count == 0)
                        {
                            throw new InvalidDataException($"DXBC 'endif' at instruction {i} without matching 'if'.");
                        }
                        var top = ifStack.Pop();
                        if (top.ElsePc.HasValue)
                        {
                            map.ElseEndIfTarget[top.ElsePc.Value] = i + 1;
                        }
                        else
                        {
                            map.IfFalseTarget[top.IfPc] = i + 1;
                        }
                        break;
                    }
                    case DxbcOpcode.Loop:
                        loopStack.Push((i, false, [], [], null));
                        break;
                    case DxbcOpcode.EndLoop:
                    {
                        if (loopStack.Count == 0 || loopStack.Peek().IsSwitch)
                        {
                            throw new InvalidDataException($"DXBC 'endloop' at instruction {i} without matching 'loop'.");
                        }
                        var top = loopStack.Pop();
                        map.EndLoopStartTarget[i] = top.LoopPc + 1;
                        foreach (int br in top.Breaks) map.BreakTarget[br] = i + 1;
                        foreach (int cont in top.Continues) map.ContinueTarget[cont] = top.LoopPc + 1;
                        break;
                    }
                    case DxbcOpcode.Switch:
                    {
                        var sw = new SwitchTable([], -1);
                        loopStack.Push((i, true, [], [], sw));
                        break;
                    }
                    case DxbcOpcode.Case:
                    {
                        if (loopStack.Count == 0 || !loopStack.Peek().IsSwitch)
                        {
                            throw new InvalidDataException($"DXBC 'case' at instruction {i} outside 'switch'.");
                        }
                        if (instructions[i].Operands.Length == 0 || instructions[i].Operands[0].ImmediateValues.Length == 0)
                        {
                            throw new InvalidDataException($"DXBC 'case' at instruction {i} is missing immediate label.");
                        }
                        var top = loopStack.Peek();
                        int val = unchecked((int)instructions[i].Operands[0].ImmediateValues[0]);
                        top.SwTable!.Cases[val] = i + 1;
                        break;
                    }
                    case DxbcOpcode.Default:
                    {
                        if (loopStack.Count == 0 || !loopStack.Peek().IsSwitch)
                        {
                            throw new InvalidDataException($"DXBC 'default' at instruction {i} outside 'switch'.");
                        }
                        var top = loopStack.Pop();
                        var updated = top.SwTable! with { DefaultTarget = i + 1 };
                        loopStack.Push((top.LoopPc, true, top.Breaks, top.Continues, updated));
                        break;
                    }
                    case DxbcOpcode.EndSwitch:
                    {
                        if (loopStack.Count == 0 || !loopStack.Peek().IsSwitch)
                        {
                            throw new InvalidDataException($"DXBC 'endswitch' at instruction {i} without matching 'switch'.");
                        }
                        var top = loopStack.Pop();
                        var sw = top.SwTable!;
                        if (sw.DefaultTarget < 0) sw = sw with { DefaultTarget = i + 1 };
                        map.SwitchTargets[top.LoopPc] = sw;
                        foreach (int br in top.Breaks) map.BreakTarget[br] = i + 1;
                        break;
                    }
                    case DxbcOpcode.Break:
                    case DxbcOpcode.BreakC:
                        if (loopStack.Count == 0)
                        {
                            throw new InvalidDataException($"DXBC 'break' at instruction {i} outside 'loop' or 'switch'.");
                        }
                        loopStack.Peek().Breaks.Add(i);
                        break;
                    case DxbcOpcode.Continue:
                    case DxbcOpcode.ContinueC:
                    {
                        bool foundLoop = false;
                        foreach (var frame in loopStack)
                        {
                            if (!frame.IsSwitch)
                            {
                                frame.Continues.Add(i);
                                foundLoop = true;
                                break;
                            }
                        }
                        if (!foundLoop)
                        {
                            throw new InvalidDataException($"DXBC 'continue' at instruction {i} outside 'loop'.");
                        }
                        break;
                    }
                }
            }

            if (ifStack.Count != 0 || loopStack.Count != 0)
            {
                throw new InvalidDataException(
                    $"Unclosed DXBC control-flow blocks (open if={ifStack.Count}, open loop/switch={loopStack.Count}).");
            }

            return map;
        }
    }

    private sealed class ExecutionContext(
        DxbcProgram program,
        DxbcComputeResourceBindings bindings,
        Dictionary<int, DxbcResourceDecl> resDecls,
        Dictionary<int, DxbcUavDecl> uavDecls,
        Dictionary<int, DxbcTgsmDecl> tgsmDecls,
        Dictionary<int, uint[]> tgsmMemory,
        ControlFlowMap controlFlow)
    {
        public DxbcProgram Program { get; } = program;
        public DxbcComputeResourceBindings Bindings { get; } = bindings;
        public Dictionary<int, DxbcResourceDecl> ResDecls { get; } = resDecls;
        public Dictionary<int, DxbcUavDecl> UavDecls { get; } = uavDecls;
        public Dictionary<int, DxbcTgsmDecl> TgsmDecls { get; } = tgsmDecls;
        public Dictionary<int, uint[]> TgsmMemory { get; } = tgsmMemory;
        public ControlFlowMap ControlFlow { get; } = controlFlow;
    }
}
