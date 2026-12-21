using System.IO;
using System.Threading;

namespace AssetStudio;

internal sealed class ContainerExtractionBudget
{
    public const long MaxExpansionRatio = 1032;

    private readonly string _rootPath;
    private readonly long _rootLength;
    private readonly long _limit;
    private long _extractedBytes;
    private int _exhausted;

    private ContainerExtractionBudget(string rootPath, long rootLength)
    {
        _rootPath = rootPath;
        _rootLength = rootLength;
        _limit = rootLength > long.MaxValue / MaxExpansionRatio ? long.MaxValue : rootLength * MaxExpansionRatio;
    }

    public bool IsExhausted => Volatile.Read(ref _exhausted) != 0;

    public static ContainerExtractionBudget? For(FileReader reader)
    {
        var stream = reader.BaseStream;
        return stream.CanSeek ? new ContainerExtractionBudget(reader.FullPath, stream.Length) : null;
    }

    public void EnsureRoomFor(long bytes, string sourcePath)
    {
        if (bytes > 0 && bytes > _limit - Interlocked.Read(ref _extractedBytes))
        {
            throw Exceeded(sourcePath);
        }
    }

    public void Add(long bytes, string sourcePath)
    {
        if (bytes > 0 && Interlocked.Add(ref _extractedBytes, bytes) > _limit)
        {
            throw Exceeded(sourcePath);
        }
    }

    private InvalidDataException Exceeded(string sourcePath)
    {
        Volatile.Write(ref _exhausted, 1);
        return AssetLimitViolation.Create(
            AssetDiagnosticCode.NestedVolumeExceeded,
            AssetOperationStage.Decompression,
            $"'{Path.GetFileName(_rootPath)}' would unpack to more than {MaxExpansionRatio} times its own size of {_rootLength} bytes while reading '{sourcePath}'. ZIP and GZip compression cannot expand real data that much; only archives that reuse their own content, such as zip bombs, do, so it was not unpacked further.",
            sourcePath);
    }
}
