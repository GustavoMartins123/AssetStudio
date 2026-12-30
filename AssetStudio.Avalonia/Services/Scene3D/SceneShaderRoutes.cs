using System;
using System.Collections.Generic;
using System.Linq;

namespace AssetStudio.Avalonia.Services.Scene3D;

internal enum SceneShaderPath : byte { NotDrawn, Direct, Translated, Approximate, Rejected, Unconfirmed }

internal readonly record struct SceneShaderItem(int ObjectIndex, int MaterialKey, SceneShaderPath Path,
    ShaderExecutionRecord? Program);

internal readonly record struct SceneShaderCounts(int Direct, int Translated, int Approximate, int Rejected,
    int NotDrawn, int Unconfirmed);

internal sealed class SceneShaderRoutes
{
    private readonly object _gate = new();
    private List<SceneShaderItem> _current = [];
    private List<SceneShaderItem> _next = [];
    private SceneShaderCounts _counts;
    private int _direct, _translated, _approximate, _rejected, _unknown;

    internal SceneShaderCounts Counts { get { lock (_gate) return _counts; } }

    // A single scene worker fills the back buffer. Only publication and an explicit
    // inspection of the last frame need to synchronize with the UI.
    internal void Begin()
    {
        _next.Clear();
        _direct = _translated = _approximate = _rejected = _unknown = 0;
    }

    internal void Add(int index, int material, SceneShaderPath path, ShaderExecutionRecord? program = null)
    {
        _next.Add(new(index, material, path, program));
        switch (path)
        {
            case SceneShaderPath.Direct: _direct++; break;
            case SceneShaderPath.Translated: _translated++; break;
            case SceneShaderPath.Approximate: _approximate++; break;
            case SceneShaderPath.Rejected: _rejected++; break;
            case SceneShaderPath.Unconfirmed: _unknown++; break;
        }
    }

    internal void Publish()
    {
        lock (_gate)
        {
            (_next, _current) = (_current, _next);
            _counts = new(_direct, _translated, _approximate, _rejected,
                _current.Count - _direct - _translated - _approximate - _rejected - _unknown, _unknown);
        }
    }

    internal SceneShaderItem[] Filter(SceneShaderPath path)
    {
        lock (_gate) return _current.Where(item => item.Path == path).ToArray();
    }
}
