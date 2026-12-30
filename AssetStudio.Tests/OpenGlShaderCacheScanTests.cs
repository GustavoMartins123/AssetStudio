using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Storage;
using Xunit;

namespace AssetStudio.Tests;

public sealed class OpenGlShaderCacheScanTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("shader-cache-scan-");

    public void Dispose() => _directory.Delete(recursive: true);

    [Fact]
    public void PublishedFilesAreCountedOnceWithoutSchedulingCleanup()
    {
        StoragePathProtection.WriteOwnershipMarker(_directory.FullName, "shader-cache");
        using var cache = new PersistentShaderDiskCache(new(_directory.FullName, Enabled: false));
        var key = PersistentShaderDiskCache.ComputeNamedBlobKey("graphics");
        string binary = cache.GetArtifactPath(ShaderDiskArtifactKind.OpenGlProgramBinary, key);
        string source = cache.GetArtifactPath(ShaderDiskArtifactKind.GlslGraphicsTranslation, key);
        Directory.CreateDirectory(Path.GetDirectoryName(binary)!);
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllBytes(binary, [1, 2, 3]);
        File.WriteAllBytes(source, [4, 5, 6, 7]);

        using var locked = File.Open(binary, FileMode.Open, FileAccess.Read, FileShare.None);
        var scan = PersistentShaderDiskCache.ScanPublishedArtifacts(_directory.FullName, CancellationToken.None);
        Assert.Equal(7L, scan.Bytes);
        Assert.False(scan.NeedsCleanup);
    }

    [Fact]
    public void StartupVisitsEverySiblingShardWithoutReadingOrLosingItsContents()
    {
        using var cache = new PersistentShaderDiskCache(new(_directory.FullName, Enabled: false));
        long bytes = 0;
        for (int i = 0; i < 256; i++)
        {
            string path = cache.GetArtifactPath(ShaderDiskArtifactKind.OpenGlProgramBinary,
                PersistentShaderDiskCache.ComputeNamedBlobKey($"program-{i}"));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, new byte[i + 1]);
            bytes += i + 1;
        }

        Assert.Equal((bytes, false), PersistentShaderDiskCache.ScanPublishedArtifacts(_directory.FullName, default));
    }

    [Theory]
    [InlineData("unfinished.tmp")]
    [InlineData("wrong.ascache")]
    [InlineData("unrelated.bin")]
    [InlineData("preset.bak")]
    public void UnknownEntryRequestsInspectionWithoutMutatingFiles(string name)
    {
        string path = Path.Combine(_directory.CreateSubdirectory("child").FullName, name);
        byte[] original = [0x57, 0x19];
        File.WriteAllBytes(path, original);
        var scan = PersistentShaderDiskCache.ScanPublishedArtifacts(_directory.FullName, CancellationToken.None);
        Assert.True(scan.NeedsCleanup);
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void CancelledScanLeavesTheNextScanUsable()
    {
        string file = Path.Combine(_directory.FullName, "unpublished.tmp");
        File.WriteAllBytes(file, [42]);
        var cancelled = new CancellationToken(canceled: true);
        var error = Assert.Throws<OperationCanceledException>(() =>
            PersistentShaderDiskCache.ScanPublishedArtifacts(_directory.FullName, cancelled));
        Assert.Equal(cancelled, error.CancellationToken);
        Assert.Equal((0L, true), PersistentShaderDiskCache.ScanPublishedArtifacts(_directory.FullName, default));
        Assert.Equal((byte)42, Assert.Single(File.ReadAllBytes(file)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartupHonorsCleanupPolicyAndProtectsBackups(bool enabled)
    {
        string stale = Path.Combine(_directory.FullName, "orphan.tmp");
        string active = Path.Combine(_directory.FullName, "writer.tmp");
        string backup = Path.Combine(_directory.CreateSubdirectory("MigrationBackups").FullName, "export.tmp");
        File.WriteAllBytes(stale, [1, 2]);
        File.WriteAllBytes(backup, [3, 4]);
        File.WriteAllBytes(active, [5, 6]);
        DateTime old = DateTime.UtcNow.AddDays(-7);
        File.SetLastWriteTimeUtc(stale, old);
        File.SetLastWriteTimeUtc(backup, old);

        using var cache = new PersistentShaderDiskCache(new(_directory.FullName, EnableCleanup: enabled));
        Task? maintenance = StartupTask(cache);
        Assert.NotNull(maintenance);
        await maintenance;

        Assert.Equal(!enabled, File.Exists(stale));
        Assert.Equal(enabled ? 2L : 0L, cache.ReclaimedBytes);
        Assert.Equal(0L, cache.PersistedBytes);
        Assert.Equal(new byte[] { 3, 4 }, File.ReadAllBytes(backup));
        Assert.Equal(new byte[] { 5, 6 }, File.ReadAllBytes(active));
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_maintenanceTask")]
    private static extern ref Task? StartupTask(PersistentShaderDiskCache cache);
}
