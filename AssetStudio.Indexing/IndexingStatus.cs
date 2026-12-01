#nullable enable


namespace AssetStudio.Indexing;

public enum IndexingStatus
{
    Idle = 0,
    Scanning = 1,
    Indexing = 2,
    Paused = 3,
    Cancelling = 4,
    Connecting = 5,
    Completed = 6,
    Cancelled = 7,
    Failed = 8,
}
