using System;
using System.Diagnostics;

namespace AssetStudio.Shaders.SpirV;

// Record monotonic timestamps only for an explicitly requested preview trace.
// No listeners, references to the asset or timers outlive the calling activity.
internal static class ShaderTiming
{
    internal const string TraceName = "AssetStudio.ShaderPreview";

    internal static void Mark(string name)
    {
        if (Activity.Current is { OperationName: TraceName, IsAllDataRequested: true } trace)
            trace.AddEvent(new ActivityEvent(name, tags: new ActivityTagsCollection
            {
                ["ticks"] = Stopwatch.GetTimestamp()
            }));
    }
}
