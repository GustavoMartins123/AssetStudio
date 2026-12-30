namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

/// <summary>
/// Orchestrates shader preparation across independent, strictly ordered stages while preserving
/// color-space conversion timing, HDRP deferred vector injection, dual invalid-keyword subtraction,
/// operation graph validation order, animation exclusion invariants, and fail-closed gates.
/// </summary>
internal static class ShaderPreparationPipeline
{
    internal static ShaderPreviewScene Execute(ShaderPreparationContext ctx)
    {
        using var route = GraphicsRouting.Push(GraphicsRouting.Current);
        // 1. Identification, light count validation, special archetype flags
        ShaderIdentificationStage.Execute(ctx);

        // 2. Initial shader/material property merge (non-HDRP ShaderVectors, _ST transforms)
        PropertyResolutionStage.MergeInitialProperties(ctx);

        // 3. Render pipeline and SubShader identification
        RenderPipelineIdentificationStage.Execute(ctx);

        // 4. sRGB->Linear conversion (strictly before provider defaults) & preview geometry
        PropertyResolutionStage.ApplyColorSpaceAndGeometry(ctx);

        // 5. Isolated Unity 2019.3 terrain preview resources
        SpecialEffectsResourceStage.PrepareIsolatedTerrain(ctx);

        // 6. UsePass dependency expansion & Unity 5.3 LightMode fixup under reader lock
        DependencyAnalysisStage.Execute(ctx);

        // 7. Disabled-pass filter, RenderQueue, exclusive HDRP/URP/2D color pass pre-selection
        PassSelectionStage.Execute(ctx);

        // 8. Keyword assembly (dual m_InvalidKeywords subtraction) & strict/relaxed gate
        KeywordResolutionStage.Execute(ctx);

        // 9. Main color-pass selection, variant compilation, fallback cascade & instancing
        VariantSelectionStage.Execute(ctx);

        // 10. HDRP deferred ShaderVectors injection (reflected CB parameters only)
        PropertyResolutionStage.InjectHdrpReflectedShaderVectors(ctx);

        // 11. Zero-usable-pass / secondary-SRPDefaultUnlit-only fail-closed rejection gate
        CompatibilityAndFallbackStage.ValidatePreparedColorPasses(ctx);

        // 12. Specialized preview/effect rewriting & pipeline operation post-processing
        SpecialEffectsResourceStage.RewriteOperationsAndPostProcess(ctx);

        // 13. Camera texture discovery, noise resources, operation graph & input/texture validation
        ResourceAndBindingValidationStage.Execute(ctx);
        PreviewSpirv.Prepare(ctx);

        // 14. Pre-animation auxiliary passes (DecalEmissive, DepthNormals, HDRP Depth/Distortion, ShadowCaster, ForwardAdd)
        AuxiliaryPassesStage.PreparePreAnimationAuxiliaryPasses(ctx);

        // 15. Active time-uniform animation detection (strictly before shadow/add input prep)
        CompatibilityAndFallbackStage.ComputeAnimationFlag(ctx);

        // 16. Post-animation auxiliary pass input preparation (ShadowCaster, ForwardAdd)
        AuxiliaryPassesStage.PreparePostAnimationAuxiliaryInputs(ctx);

        // 17. Structured buffers, ShaderPreviewScene result & structured diagnostics
        return ShaderSceneResultBuilder.Build(ctx);
    }
}
