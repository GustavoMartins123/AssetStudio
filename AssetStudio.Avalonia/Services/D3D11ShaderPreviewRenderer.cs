using System.Threading;

namespace AssetStudio.Avalonia.Services;

/// <summary>
/// Compatibility wrapper creating a <see cref="ShaderPreviewRenderer"/> backed by <see cref="D3D11PreviewDevice"/>.
/// Prefer <see cref="ShaderPreviewRendererFactory.Default"/> for cross-platform backend selection.
/// </summary>
internal sealed partial class D3D11ShaderPreviewRenderer : IShaderPreviewRenderer
{
    private readonly ShaderPreviewRenderer _inner;

    internal D3D11ShaderPreviewRenderer(ShaderPreviewScene scene) =>
        _inner = new ShaderPreviewRenderer(scene, new D3D11PreviewDevice());

    public string BackendName => _inner.BackendName;
    public ShaderPreviewBackendKind BackendKind => _inner.BackendKind;

    public ShaderPreviewFrame Render(ShaderPreviewCamera camera, CancellationToken token, float time = 0,
        float deltaTime = 0, bool resetMotionHistory = false) =>
        _inner.Render(camera, token, time, deltaTime, resetMotionHistory);

    public void Dispose() => _inner.Dispose();
}
