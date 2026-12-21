using System;
using static AssetStudio.Avalonia.Services.D3D11Native;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D11PreviewDevice
{
    public nint GetTextureSharedHandle(GpuTextureHandle handle) =>
        handle.IsValid && _textures.TryGet(handle.Id, out var resource) ? resource.SharedHandle : 0;

    internal bool HasKeyedMutex(GpuTextureHandle handle) =>
        handle.IsValid && _textures.TryGet(handle.Id, out var resource) && resource.KeyedMutex != 0;

    internal bool TryAcquireKeyedMutex(GpuTextureHandle handle, uint timeoutMs, out bool timedOut)
    {
        timedOut = false;
        if (!handle.IsValid || !_textures.TryGet(handle.Id, out var resource))
        {
            return false;
        }
        if (resource.KeyedMutex == 0)
        {
            return true;
        }
        return TryAcquireMutex(resource.KeyedMutex, timeoutMs, out timedOut);
    }

    private static bool TryAcquireMutex(nint mutex, uint timeoutMs, out bool timedOut)
    {
        int hr = ((delegate* unmanaged[Stdcall]<nint, ulong, uint, int>)Slot(mutex, 8))(
            mutex, 0UL, timeoutMs);
        timedOut = hr == 0x102; // WAIT_TIMEOUT is a positive result, not success.
        return hr == 0;
    }

    public bool AcquireSharedTexture(GpuTextureHandle handle, uint timeoutMs = 100)
    {
        if (!handle.IsValid || !_textures.TryGet(handle.Id, out var resource) || resource.KeyedMutex == 0)
        {
            return true;
        }
        return TryAcquireMutex(resource.KeyedMutex, timeoutMs, out _);
    }

    public void ReleaseSharedTexture(GpuTextureHandle handle)
    {
        if (!handle.IsValid || !_textures.TryGet(handle.Id, out var resource) || resource.KeyedMutex == 0)
        {
            return;
        }
        _ = ((delegate* unmanaged[Stdcall]<nint, ulong, int>)Slot(resource.KeyedMutex, 9))(resource.KeyedMutex, 0UL);
    }

    private static nint QuerySharedHandle(nint texture)
    {
        Guid iid = IidDxgiResource;
        nint dxgiResource = 0;
        if (((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(texture, 0))(texture, &iid, &dxgiResource) < 0 || dxgiResource == 0)
        {
            return 0;
        }
        try
        {
            nint sharedHandle = 0;
            int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(dxgiResource, 8))(dxgiResource, &sharedHandle);
            return hr >= 0 ? sharedHandle : 0;
        }
        finally
        {
            Release(dxgiResource);
        }
    }

    private nint QueryKeyedMutex(nint texture)
    {
        Guid iid = IidDxgiKeyedMutex;
        nint mutex = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(texture, 0))(texture, &iid, &mutex);
        if (hr >= 0 && mutex != 0)
        {
            _lifetime.TrackResource(mutex);
            return mutex;
        }
        Release(mutex);
        return 0;
    }
}
