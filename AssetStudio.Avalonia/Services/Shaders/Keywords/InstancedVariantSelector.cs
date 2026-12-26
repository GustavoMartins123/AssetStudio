using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Binding;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Shaders.Keywords;

/// <summary>
/// Selects and validates <c>INSTANCING_ON</c> pass variants whose render state, non-instancing keywords,
/// and reflected instanced matrix arrays match the base non-instanced color pass.
/// </summary>
internal static class InstancedVariantSelector
{
    internal static bool IsPassTransparentForInstancing(
        LegacyShaderPreviewPass pass,
        IReadOnlyDictionary<string, NumericsVector4> values,
        int renderQueue) =>
        renderQueue > 2500
        || pass.State.Blend
        || pass.Keywords.Contains("_SURFACE_TYPE_TRANSPARENT", StringComparer.Ordinal)
        || (values.TryGetValue("_SurfaceType", out var surface) && surface.X != 0f)
        || (values.TryGetValue("_Surface", out var urpSurface) && urpSurface.X != 0f);

    internal static LegacyShaderPreviewPass? TryPrepareInstancedPassVariant(
        ShaderPreviewReader owner,
        ShaderPreviewSubShader ownerSub,
        ShaderPreviewPassDefinition definition,
        LegacyShaderPreviewPass basePass,
        IReadOnlyDictionary<string, NumericsVector4> values,
        Func<LegacyShaderPreviewPass, bool>? isPassCompatible,
        Func<LegacyShaderPreviewPass, bool> defaultCompatibilityPredicate)
    {
        if (basePass.Hull != null || basePass.Domain != null)
        {
            return null;
        }

        var predicate = isPassCompatible ?? defaultCompatibilityPredicate;
        if (basePass.Keywords.Contains("INSTANCING_ON", StringComparer.Ordinal))
        {
            return predicate(basePass) && HasSupportedInstancedArrays(basePass) ? basePass : null;
        }

        return ShaderPassFilter.WithReaderLock(owner, () =>
        {
            var declared = owner.GetDeclaredKeywords(definition);
            if (!declared.Contains("INSTANCING_ON"))
            {
                return null;
            }

            var candidateKeywords = new HashSet<string>(basePass.Keywords, StringComparer.Ordinal);
            candidateKeywords.Remove("DOTS_INSTANCING_ON");
            candidateKeywords.Remove("PROCEDURAL_INSTANCING_ON");
            candidateKeywords.Remove("STEREO_INSTANCING_ON");
            candidateKeywords.Remove("STEREO_MULTIVIEW_ON");
            candidateKeywords.Remove("UNITY_SINGLE_PASS_STEREO");
            candidateKeywords.Add("INSTANCING_ON");

            LegacyShaderPreviewPass instancedPass;
            try
            {
                instancedPass = owner.PreparePass(ownerSub, definition, candidateKeywords, values);
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException or InvalidOperationException)
            {
                return null;
            }

            if (!instancedPass.Keywords.Contains("INSTANCING_ON", StringComparer.Ordinal)
                || !predicate(instancedPass)
                || !AreInstancedPassStatesCompatible(basePass, instancedPass)
                || !HaveIdenticalNonInstancingKeywords(basePass.Keywords, instancedPass.Keywords)
                || !HasSupportedInstancedArrays(instancedPass))
            {
                return null;
            }

            return instancedPass;
        });
    }

    internal static bool HasSupportedInstancedArrays(LegacyShaderPreviewPass pass)
    {
        if (!pass.Keywords.Contains("INSTANCING_ON", StringComparer.Ordinal))
        {
            return false;
        }

        for (int i = 0; i < pass.Keywords.Count; i++)
        {
            if (pass.Keywords[i] is "DOTS_INSTANCING_ON" or "PROCEDURAL_INSTANCING_ON"
                or "STEREO_INSTANCING_ON" or "STEREO_MULTIVIEW_ON" or "UNITY_SINGLE_PASS_STEREO")
            {
                return false;
            }
        }

        var vertexBuffers = pass.Vertex.Buffers;
        for (int b = 0; b < vertexBuffers.Length; b++)
        {
            var arrays = vertexBuffers[b].InstancedArrays;
            for (int a = 0; a < arrays.Length; a++)
            {
                var arr = arrays[a];
                if (arr.MaxInstances < 2 || arr.ElementStride <= 0)
                {
                    continue;
                }
                for (int m = 0; m < arr.Members.Length; m++)
                {
                    var member = arr.Members[m];
                    if (!member.IsMatrix || member.ArraySize != 1)
                    {
                        continue;
                    }
                    InstancedParameterUnwrapper.TryUnwrapInstancedParameterName(member.Name, out string canonical, out _);
                    if (canonical is "unity_ObjectToWorld" or "_Object2World"
                        or "unity_WorldToObject" or "_World2Object"
                        or "unity_MatrixMVP" or "glstate_matrix_mvp"
                        or "unity_MatrixMV" or "glstate_matrix_modelview0"
                        or "unity_MatrixITMV" or "glstate_matrix_invtrans_modelview0")
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    internal static bool AreInstancedPassStatesCompatible(LegacyShaderPreviewPass basePass, LegacyShaderPreviewPass instancedPass)
    {
        if (!basePass.LightMode.Equals(instancedPass.LightMode, StringComparison.OrdinalIgnoreCase)
            || basePass.Hull != null || basePass.Domain != null
            || instancedPass.Hull != null || instancedPass.Domain != null
            || (basePass.Geometry == null) != (instancedPass.Geometry == null))
        {
            return false;
        }

        var a = basePass.State;
        var b = instancedPass.State;
        return a.Cull == b.Cull
            && a.ZTest == b.ZTest
            && a.ZWrite == b.ZWrite
            && a.Blend == b.Blend
            && a.Source == b.Source
            && a.Destination == b.Destination
            && a.SourceAlpha == b.SourceAlpha
            && a.DestinationAlpha == b.DestinationAlpha
            && a.Operation == b.Operation
            && a.AlphaOperation == b.AlphaOperation
            && a.ColorMask == b.ColorMask
            && a.AlphaToMask == b.AlphaToMask
            && a.Conservative == b.Conservative
            && a.ZClip == b.ZClip
            && a.OffsetFactor == b.OffsetFactor
            && a.OffsetUnits == b.OffsetUnits
            && a.Stencil == b.Stencil
            && ColorTargetBlendsEqual(a.ColorTargetBlends, b.ColorTargetBlends);
    }

    private static bool ColorTargetBlendsEqual(
        IReadOnlyList<PreviewRenderTargetBlendDesc>? left,
        IReadOnlyList<PreviewRenderTargetBlendDesc>? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }
        if (left == null || right == null || left.Count != right.Count)
        {
            return false;
        }
        for (int i = 0; i < left.Count; i++)
        {
            if (left[i] != right[i])
            {
                return false;
            }
        }
        return true;
    }

    internal static bool HaveIdenticalNonInstancingKeywords(IReadOnlyList<string> baseKeywords, IReadOnlyList<string> instancedKeywords)
    {
        int baseCount = 0;
        for (int i = 0; i < baseKeywords.Count; i++)
        {
            if (!baseKeywords[i].Equals("INSTANCING_ON", StringComparison.Ordinal))
            {
                baseCount++;
            }
        }

        int instCount = 0;
        for (int i = 0; i < instancedKeywords.Count; i++)
        {
            string kw = instancedKeywords[i];
            if (kw.Equals("INSTANCING_ON", StringComparison.Ordinal))
            {
                continue;
            }
            instCount++;
            bool found = false;
            for (int j = 0; j < baseKeywords.Count; j++)
            {
                if (baseKeywords[j].Equals(kw, StringComparison.Ordinal))
                {
                    found = true;
                    break;
                }
            }
            if (!found)
            {
                return false;
            }
        }

        return baseCount == instCount;
    }
}
