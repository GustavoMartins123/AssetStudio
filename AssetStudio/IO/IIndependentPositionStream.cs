#nullable enable
using System.IO;

namespace AssetStudio
{
    /// <summary>
    /// Implemented by read-only streams that can produce an independent-position view
    /// sharing the same underlying pooled handle without copying the stream contents.
    /// </summary>
    internal interface IIndependentPositionStream
    {
        Stream CloneWithIndependentPosition();
    }
}
