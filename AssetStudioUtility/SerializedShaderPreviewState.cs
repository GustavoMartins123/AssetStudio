using System;
using System.Collections.Generic;
using System.IO;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio
{
    internal static class SerializedShaderPreviewState
    {
        internal static ShaderPreviewState Read(SerializedShaderState state, IReadOnlyDictionary<string, NumericsVector4> values) =>
            ReadPassState(state, values, colorTargetCount: 1);

        internal static ShaderPreviewState ReadPassState(SerializedShaderState state, IReadOnlyDictionary<string, NumericsVector4> values,
            int colorTargetCount = 1)
        {
            // Fixed-function Fog { Mode Linear/Exp/Exp2 } blocks are ignored by SM4+/D3D11 programmable shaders;
            // parse them gracefully instead of aborting the pass.
            _ = TryReadFixedFunctionFog(state, values, out _, out _, out _, out _, out _);

            if (state.rtBlend is null or { Length: 0 })
            {
                throw new InvalidDataException("The pass is missing its render-target blend state.");
            }

            var primary = ReadBlend(state.rtBlend[0]);
            PreviewRenderTargetBlendDesc[]? targets = null;
            if (state.rtSeparateBlend && colorTargetCount > 1)
            {
                if (colorTargetCount > state.rtBlend.Length)
                    throw new InvalidDataException("The pass is missing per-target blend states.");
                targets = new PreviewRenderTargetBlendDesc[colorTargetCount];
                targets[0] = primary;
                for (int i = 1; i < targets.Length; i++) targets[i] = ReadBlend(state.rtBlend[i]);
            }
            var front = ReadFace(state.stencilOpFront);
            var back = ReadFace(state.stencilOpBack);
            var reference = (byte)Integer(state.stencilRef, "Stencil Ref", 0, 255);
            var readMask = (byte)Integer(state.stencilReadMask, "Stencil ReadMask", 0, 255);
            var writeMask = (byte)Integer(state.stencilWriteMask, "Stencil WriteMask", 0, 255);
            var stencil = front == DefaultStencil && back == DefaultStencil ? null : new ShaderPreviewStencil(reference, readMask, writeMask, front, back);
            bool hasExplicitSeparateAlpha = primary.Blend && (
                primary.SourceAlpha != primary.Source
                || primary.DestinationAlpha != primary.Destination
                || primary.AlphaOperation != primary.Operation);

            return new ShaderPreviewState
            {
                Cull = (ShaderPreviewCull)(1 + Integer(state.culling, "Cull", 0, 2)),
                ZTest = Depth(state.zTest, "ZTest"),
                ZWrite = Boolean(state.zWrite, "ZWrite"),
                // Unity introduced SerializedShaderState.zClip in 2017.2; pre-2017.2 passes always enable depth clipping.
                ZClip = state.zClip == null || Boolean(state.zClip, "ZClip"),
                Blend = primary.Blend, Source = primary.Source, Destination = primary.Destination,
                SourceAlpha = primary.SourceAlpha, DestinationAlpha = primary.DestinationAlpha,
                Operation = primary.Operation, AlphaOperation = primary.AlphaOperation,
                HasExplicitSeparateAlphaBlend = hasExplicitSeparateAlpha,
                ColorMask = primary.ColorMask,
                ColorTargetBlends = targets,
                OffsetFactor = Value(state.offsetFactor, "Offset factor"),
                OffsetUnits = Integer(state.offsetUnits, "Offset units", int.MinValue, int.MaxValue),
                Stencil = stencil,
                AlphaToMask = Boolean(state.alphaToMask, "AlphaToMask"),
                Conservative = state.conservative != null && Boolean(state.conservative, "Conservative")
            };

            PreviewRenderTargetBlendDesc ReadBlend(SerializedShaderRTBlendState blend)
            {
                var src = Blend(blend.srcBlend, "Blend source");
                var dst = Blend(blend.destBlend, "Blend destination");
                var srcAlpha = Blend(blend.srcBlendAlpha, "Blend source alpha");
                var dstAlpha = Blend(blend.destBlendAlpha, "Blend destination alpha");
                var op = (ShaderPreviewBlendOp)Integer(blend.blendOp, "BlendOp", 0, 4);
                var alphaOp = (ShaderPreviewBlendOp)Integer(blend.blendOpAlpha, "BlendOp alpha", 0, 4);
                int mask = Integer(blend.colMask, "ColorMask", 0, 15);
                // Unity stores ARGB in increasing bit order. The GPU API uses RGBA.
                byte rgba = (byte)(((mask & 8) >> 3) | ((mask & 4) >> 1) | ((mask & 2) << 1) | ((mask & 1) << 3));
                bool enabled = src != ShaderPreviewBlend.One || dst != ShaderPreviewBlend.Zero ||
                    srcAlpha != ShaderPreviewBlend.One || dstAlpha != ShaderPreviewBlend.Zero ||
                    op != ShaderPreviewBlendOp.Add || alphaOp != ShaderPreviewBlendOp.Add;
                return new(enabled, src, dst, srcAlpha, dstAlpha, op, alphaOp, rgba);
            }

            ShaderPreviewStencilFace ReadFace(SerializedStencilOp face) => new(
                Depth(FaceValue(state.stencilOp.comp, face.comp, 8), "Stencil Comp"),
                (ShaderPreviewStencilOp)(1 + Integer(FaceValue(state.stencilOp.pass, face.pass, 0), "Stencil Pass", 0, 7)),
                (ShaderPreviewStencilOp)(1 + Integer(FaceValue(state.stencilOp.fail, face.fail, 0), "Stencil Fail", 0, 7)),
                (ShaderPreviewStencilOp)(1 + Integer(FaceValue(state.stencilOp.zFail, face.zFail, 0), "Stencil ZFail", 0, 7)));

            ShaderPreviewDepth Depth(SerializedShaderFloatValue field, string command)
            {
                int value = Integer(field, command, 0, 8);
                return value == 0 ? ShaderPreviewDepth.Off : (ShaderPreviewDepth)value;
            }

            ShaderPreviewBlend Blend(SerializedShaderFloatValue field, string command) => Integer(field, command, 0, 10) switch
            {
                0 => ShaderPreviewBlend.Zero,
                1 => ShaderPreviewBlend.One,
                2 => ShaderPreviewBlend.DstColor,
                3 => ShaderPreviewBlend.SrcColor,
                4 => ShaderPreviewBlend.OneMinusDstColor,
                5 => ShaderPreviewBlend.SrcAlpha,
                6 => ShaderPreviewBlend.OneMinusSrcColor,
                7 => ShaderPreviewBlend.DstAlpha,
                8 => ShaderPreviewBlend.OneMinusDstAlpha,
                9 => ShaderPreviewBlend.SrcAlphaSaturate,
                10 => ShaderPreviewBlend.OneMinusSrcAlpha,
                _ => throw new InvalidDataException($"Invalid ShaderLab blend factor for '{command}'.")
            };

            bool Boolean(SerializedShaderFloatValue field, string command)
            {
                float raw = Value(field, command);
                if (!HasProperty(field))
                {
                    double value = raw;
                    double rounded = Math.Round(value, MidpointRounding.AwayFromZero);
                    if (Math.Abs(value - rounded) >= 1e-4 || rounded < 0 || rounded > 1)
                    {
                        throw new InvalidDataException($"Invalid ShaderLab value {raw} for '{command}'.");
                    }
                    return rounded >= 0.5;
                }
                // Unity evaluates property-driven ShaderLab boolean commands (AlphaToMask, ZWrite, ZClip)
                // as enabled for any finite non-zero float (treating tiny noise near 0 as disabled).
                return MathF.Abs(raw) >= 0.5f;
            }

            int Integer(SerializedShaderFloatValue field, string command, int min, int max)
            {
                float raw = Value(field, command);
                double value = raw;
                double rounded = Math.Round(value, MidpointRounding.AwayFromZero);
                if (Math.Abs(value - rounded) >= 1e-4)
                {
                    throw new InvalidDataException($"Invalid ShaderLab value {raw} for '{command}'.");
                }
                if (rounded >= min && rounded <= max)
                {
                    return (int)rounded;
                }
                if (!HasProperty(field))
                {
                    throw new InvalidDataException($"Invalid ShaderLab value {raw} for '{command}'.");
                }
                // Unity ignores out-of-range integer material property values bound to ShaderLab render-state commands
                // (e.g., StencilOp = 8 on custom shaders) and falls back to the compiled ShaderLab default.
                if (float.IsFinite(field.val))
                {
                    double fallback = Math.Round(field.val, MidpointRounding.AwayFromZero);
                    if (fallback >= min && fallback <= max)
                    {
                        return (int)fallback;
                    }
                }
                return Math.Clamp(0, min, max);
            }

            float Value(SerializedShaderFloatValue field, string command)
            {
                float value = field.val;
                if (HasProperty(field) && values.TryGetValue(field.name, out var property))
                {
                    value = property.X;
                }
                return float.IsFinite(value) ? value : throw new InvalidDataException($"Non-finite ShaderLab value for '{command}'.");
            }
        }

        internal static bool TryReadFixedFunctionFog(
            SerializedShaderState state,
            IReadOnlyDictionary<string, NumericsVector4> values,
            out FogMode mode,
            out float start,
            out float end,
            out float density,
            out NumericsVector4 color)
        {
            mode = state.fogMode;
            start = ReadOptionalFloat(state.fogStart, values, 0f);
            end = ReadOptionalFloat(state.fogEnd, values, 300f);
            density = ReadOptionalFloat(state.fogDensity, values, 0f);
            color = ReadOptionalVector(state.fogColor, values, NumericsVector4.Zero);
            return mode is FogMode.Linear or FogMode.Exp or FogMode.Exp2;

            static float ReadOptionalFloat(SerializedShaderFloatValue? field, IReadOnlyDictionary<string, NumericsVector4> props, float fallback)
            {
                if (field == null)
                {
                    return fallback;
                }
                float value = field.val;
                if (HasProperty(field) && props.TryGetValue(field.name, out var prop))
                {
                    value = prop.X;
                }
                return float.IsFinite(value) ? value : fallback;
            }

            static NumericsVector4 ReadOptionalVector(SerializedShaderVectorValue? field, IReadOnlyDictionary<string, NumericsVector4> props, NumericsVector4 fallback)
            {
                if (field == null)
                {
                    return fallback;
                }
                if (!string.IsNullOrEmpty(field.name) && field.name != "<noninit>" && props.TryGetValue(field.name, out var prop))
                {
                    return prop;
                }
                return new NumericsVector4(
                    ReadOptionalFloat(field.x, props, fallback.X),
                    ReadOptionalFloat(field.y, props, fallback.Y),
                    ReadOptionalFloat(field.z, props, fallback.Z),
                    ReadOptionalFloat(field.w, props, fallback.W));
            }
        }

        private static readonly ShaderPreviewStencilFace DefaultStencil = new(
            ShaderPreviewDepth.Always, ShaderPreviewStencilOp.Keep, ShaderPreviewStencilOp.Keep, ShaderPreviewStencilOp.Keep);

        private static bool HasProperty(SerializedShaderFloatValue field) =>
            !string.IsNullOrEmpty(field.name) && field.name != "<noninit>";

        private static SerializedShaderFloatValue FaceValue(SerializedShaderFloatValue all, SerializedShaderFloatValue face, float implicitValue)
        {
            if (HasProperty(face) || face.val != implicitValue)
            {
                return face;
            }
            // Distinguish an explicitly authored literal face value (empty name) from an unauthored
            // default ("<noninit>") when the shared stencil state uses the "<noninit>" sentinel.
            if (string.Equals(all.name, "<noninit>", StringComparison.Ordinal)
                && face.name is not null
                && !string.Equals(face.name, "<noninit>", StringComparison.Ordinal))
            {
                return face;
            }
            return all;
        }
    }
}
