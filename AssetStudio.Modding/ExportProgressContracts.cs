#nullable enable

namespace AssetStudio.Modding;

public interface IExportProgressReporter
{
    void ReportProgress(
        int completed,
        int total,
        string? currentItem = null,
        int succeeded = 0,
        int skipped = 0,
        int failed = 0,
        bool force = false);
}
