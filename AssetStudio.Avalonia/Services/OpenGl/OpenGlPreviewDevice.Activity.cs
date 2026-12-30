using System;

namespace AssetStudio.Avalonia.Services.OpenGl;

internal readonly record struct OpenGlResourceActivity(
    long FboCreations, long FboHits, long FboInvalidations,
    long VaoCreations, long VaoHits, long VaoInvalidations,
    int CachedFbos, int CachedVaos,
    long NativeDispatches, long CpuDispatches,
    long BufferReadBytes, long TextureUploadBytes, long BufferUploadBytes,
    long BufferStorageReplacements, long Draws, long ProgramChanges,
    long TextureChanges, long SamplerChanges, long ProgramsCompiled, long ProgramCacheHits);

internal sealed unsafe partial class OpenGlPreviewDevice
{
    // The device owner samples these on the render thread. No per-draw driver queries.
    private long _fboCreations, _fboHits, _fboInvalidations;
    private long _vaoCreations, _vaoHits, _vaoInvalidations;
    private long _nativeDispatches, _cpuDispatches, _bufferReadBytes, _draws;
    private long _programChanges, _textureChanges, _samplerChanges;

    internal OpenGlResourceActivity CaptureResourceActivity() => new(
        _fboCreations, _fboHits, _fboInvalidations, _vaoCreations, _vaoHits, _vaoInvalidations,
        _fboCache.Count, _vaoCache.Count, _nativeDispatches, _cpuDispatches,
        _bufferReadBytes, _textureUploader.UploadBytes, _bufferAllocator.UploadBytes,
        _bufferAllocator.StorageReplacements, _draws, _programChanges, _textureChanges, _samplerChanges,
        ProgramsCompiled, ProgramCacheHits);

    internal static int ResolveColorAttachments(in PreviewRenderPassDesc pass, int expected, Span<GpuTextureHandle> targets)
    {
        targets.Clear();
        int extent = 0;
        if (pass.ColorTarget.IsValid)
        {
            targets[0] = pass.ColorTarget;
            extent = 1;
        }
        if (pass.SecondaryColorTarget.IsValid)
        {
            targets[1] = pass.SecondaryColorTarget;
            extent = 2;
        }
        if (pass.AdditionalColorTargets is not { Count: > 0 } extra)
            return extent;

        // HDRP can pass every attachment after RT0 in one list. Other callers supply
        // RT1 separately, sometimes leaving it unbound between two active outputs.
        int first = pass.SecondaryColorTarget.IsValid || expected - extra.Count == 2 ? 2 : 1;
        if (extra.Count > targets.Length - first)
            throw new NotSupportedException($"OpenGL cannot bind {extra.Count} color attachments starting at location {first}.");
        for (int i = 0; i < extra.Count; i++)
        {
            var handle = extra[i];
            if (!handle.IsValid) continue;
            targets[first + i] = handle;
            extent = first + i + 1;
        }
        return extent;
    }
}
