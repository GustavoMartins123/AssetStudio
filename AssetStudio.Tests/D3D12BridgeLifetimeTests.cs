using System;
using System.IO;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using Xunit;
using Xunit.Abstractions;
using Device = AssetStudio.Avalonia.Services.D3D12PreviewDevice;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class D3D12BridgeLifetimeTests(ITestOutputHelper output)
{
    [Fact]
    public void FailedCopySignalAndCompletionObservationPreserveTheSlotForAnotherDrain()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device());
            output.WriteLine("Verified platform rejection. The shared fence requires Windows hardware.");
        }
        else
        {
            using var device = new Device();
            Assert.False(device.IsSoftware);
            device.CollectLiveObjectsOnClose = Environment.GetEnvironmentVariable("ASSETSTUDIO_D3D12_LIVE_REPORT") == "1";
            var texture = device.CreateTexture(new(13, 7, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
            device.ClearColor(texture, new(1, 0, .25f, 1));
            int signals = 0, observations = 0;
            var signalFailure = new IOException("Interrupted after the D3D11 copy.");
            var observationFailure = new IOException("Interrupted before observing completion.");
            device.BeforeBridgeOperation = operation =>
            {
                if (operation == Device.BridgeOperation.SignalCopy && ++signals <= 2) throw signalFailure;
                if (operation == Device.BridgeOperation.ObserveCompletion && ++observations == 1) throw observationFailure;
            };

            Assert.Same(signalFailure, Assert.Throws<IOException>(() => device.ComposeViewport(texture, new(7, 1, 13, 7))));
            Assert.Same(signalFailure, Assert.Throws<InvalidOperationException>(() => device.Flush()).InnerException);
            Assert.Same(signalFailure, Assert.Throws<IOException>(() => device.Dispose()));
            Assert.Equal(0, observations);
            Assert.Same(observationFailure, Assert.Throws<IOException>(() => device.Dispose()));
            Assert.Equal(3, signals);
            Assert.Same(signalFailure, Assert.Throws<InvalidOperationException>(() => device.Flush()).InnerException);
            device.ValidateMessages();
            device.Dispose();
            device.Dispose();
            Assert.Equal(3, signals);
            Assert.Equal(2, observations);
            Assert.Throws<ObjectDisposedException>(() => device.Flush());
            if (device.CollectLiveObjectsOnClose) Assert.Equal(0, device.LiveDeviceChildren);
        }
    }

    [Fact]
    public void ACompositionLoanOutlivesInterruptedDisposalUntilTheConsumerReturnsIt()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device());
            output.WriteLine("Verified platform rejection. The composition loan requires Windows hardware.");
        }
        else
        {
            using var device = new Device();
            Assert.False(device.IsSoftware);
            var texture = device.CreateTexture(new(9, 5, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
            device.ClearColor(texture, new(0, 1, .5f, 1));
            var loan = device.ComposeViewport(texture, new(7, 1, 9, 5));
            var consumer = new TaskCompletionSource();
            try
            {
                Assert.Equal(new byte[] { 0, 255, 128, 255 }, device.InspectComposition(loan)[..4]);
                loan.HoldUntil(consumer.Task);
                loan.Return();
                int attempts = 0;
                var interrupted = new IOException("Completion not confirmed.");
                device.BeforeBridgeOperation = operation =>
                {
                    Assert.Equal(Device.BridgeOperation.ObserveCompletion, operation);
                    if (++attempts == 1) throw interrupted;
                };
                Assert.Same(interrupted, Assert.Throws<IOException>(() => device.Dispose()));
                Assert.True(loan.Active);
                device.ValidateMessages();
                device.Dispose();
                Assert.Equal(2, attempts);
                Assert.True(loan.Active);
            }
            finally
            {
                loan.Return();
                consumer.SetResult();
            }
            Assert.False(loan.Active);
        }
    }
}
