using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Keywords;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

/// <summary>
/// Stage 9: Shader dependency analysis — expands <c>UsePass</c> references transitively across
/// <see cref="Shader.m_Dependencies"/> and applies Unity 5.3 legacy LightMode fixups under reader lock.
/// </summary>
internal static class DependencyAnalysisStage
{
    internal static void Execute(ShaderPreparationContext ctx)
    {
        ctx.Passes = ExpandPasses(
                ctx.Shader,
                ctx.Reader,
                ctx.SubShader,
                ctx.PipelineProvider,
                (owner, reference) => ctx.Resolve(owner.assetsFile, reference),
                ctx.Cache,
                ctx.CancellationToken)
            .Select(item => (item.Reader, item.Sub, Pass: item.Reader is LegacyShaderPreview legacy
                ? ShaderPassFilter.WithReaderLock(legacy, () => Unity53ShaderPasses.ReadLightMode(legacy, item.Pass))
                : item.Pass))
            .ToArray();

        ctx.AllPassDefinitions = ctx.Passes.Select(item => item.Pass).ToArray();
    }

    internal static IEnumerable<(ShaderPreviewReader Reader, ShaderPreviewSubShader Sub, ShaderPreviewPassDefinition Pass)> ExpandPasses(
        Shader? shader,
        ShaderPreviewReader reader,
        ShaderPreviewSubShader subShader,
        IRenderPipelineProvider pipelineProvider,
        Func<Shader, PPtr<Shader>, Shader> resolve,
        ShaderPreviewSceneCache cache,
        CancellationToken token)
    {
        var dependencies = new Dictionary<string, ShaderPreviewReader>(StringComparer.Ordinal);
        foreach (var pass in subShader.Passes)
        {
            token.ThrowIfCancellationRequested();
            if (pass.Type != PassType.Use)
            {
                yield return (reader, subShader, pass);
                continue;
            }
            if (shader == null)
            {
                throw new NotSupportedException($"UsePass '{pass.Name}' requires a serialized Shader asset.");
            }

            int separator = pass.Name.LastIndexOf('/');
            if (separator <= 0 || separator == pass.Name.Length - 1)
            {
                throw new InvalidDataException($"Invalid ShaderLab UsePass reference '{pass.Name}'.");
            }
            string shaderName = pass.Name[..separator];
            string passName = pass.Name[(separator + 1)..];
            if (!dependencies.TryGetValue(shaderName, out var referenced))
            {
                referenced = cache.GetOrAddReader(ResolveUsePassShader(shader, shaderName, resolve, token));
                dependencies.Add(shaderName, referenced);
            }
            var sourceSub = referenced.SubShaders.FirstOrDefault(sub => pipelineProvider.CanHandle(referenced, sub) &&
                sub.Passes.Any(p => p.HasGraphicsProgram && p.Name.Equals(passName, StringComparison.OrdinalIgnoreCase)))
                ?? referenced.SubShaders.FirstOrDefault(sub =>
                    sub.Passes.Any(p => p.HasGraphicsProgram && p.Name.Equals(passName, StringComparison.OrdinalIgnoreCase)));
            if (sourceSub == null)
            {
                throw new NotSupportedException($"UsePass '{pass.Name}' has no named D3D11 pass in its referenced shader.");
            }
            foreach (var candidate in sourceSub.Passes)
            {
                if (candidate.Type == PassType.Normal && candidate.Name.Equals(passName, StringComparison.OrdinalIgnoreCase))
                {
                    yield return (referenced, sourceSub, candidate);
                }
            }
        }
    }

    private static Shader ResolveUsePassShader(
        Shader shader,
        string shaderName,
        Func<Shader, PPtr<Shader>, Shader> resolve,
        CancellationToken token)
    {
        bool unity53 = shader.version is [5, 3, ..];
        string referencedName = UsePassShaderName(shaderName);
        Shader? match = null;
        foreach (var dependency in shader.m_Dependencies)
        {
            token.ThrowIfCancellationRequested();
            Shader linked;
            string actual;
            try
            {
                linked = resolve(shader, dependency);
                actual = ShaderPreviewReader.ReadName(linked);
            }
            catch (Exception error) when (error is InvalidDataException or EndOfStreamException or DecoderFallbackException)
            {
                continue;
            }
            if (!UsePassShaderName(actual).Equals(referencedName, StringComparison.Ordinal))
            {
                continue;
            }
            if (match != null && AssetHandle.BuildUniqueID(match.assetsFile, match.m_PathID) !=
                AssetHandle.BuildUniqueID(linked.assetsFile, linked.m_PathID))
            {
                throw new InvalidDataException($"UsePass shader '{shaderName}' resolves to multiple asset references.");
            }
            match = linked;
        }
        return match ?? throw new InvalidDataException($"UsePass shader '{shaderName}' could not be resolved from the shader dependencies.");

        string UsePassShaderName(string name) => unity53 ? Unity53ShaderPasses.UsePassShaderName(name) : name;
    }
}
