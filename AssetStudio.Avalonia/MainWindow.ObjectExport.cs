using System.Threading.Tasks;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private Task ExportObjectAsync()
        => ExportCoordinator.ExportObjectAsync();

    private Task ExtractBundleAsync()
        => ExportCoordinator.ExtractBundleAsync();
}
