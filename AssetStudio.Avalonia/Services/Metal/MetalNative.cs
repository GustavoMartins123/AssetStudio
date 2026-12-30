using System;
using System.Runtime.InteropServices;

namespace AssetStudio.Avalonia.Services;

// Objective-C method arguments follow the 64-bit macOS ABI. In particular,
// MTLSize, MTLClearColor and MTLRegion are passed by value, never as pointers.
internal static unsafe partial class MetalNative
{
    private const string Runtime = "/usr/lib/libobjc.A.dylib";
    private const string Message = "objc_msgSend";

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Size(nuint Width, nuint Height, nuint Depth);
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Region(Size Origin, Size Extent);
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Color(double R, double G, double B, double A);

    [LibraryImport("/System/Library/Frameworks/Metal.framework/Metal", EntryPoint = "MTLCreateSystemDefaultDevice")]
    private static partial nint DefaultDevice();
    [LibraryImport(Runtime, EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Class(string name);
    [LibraryImport(Runtime, EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint Sel(string name);
    [LibraryImport(Runtime, EntryPoint = "objc_autoreleasePoolPush")]
    private static partial nint Push();
    [LibraryImport(Runtime, EntryPoint = "objc_autoreleasePoolPop")]
    private static partial void Pop(nint pool);
    [LibraryImport(Runtime, EntryPoint = Message)]
    private static partial nint Send(nint obj, nint selector);
    [LibraryImport(Runtime, EntryPoint = Message)]
    private static partial nint Send(nint obj, nint selector, nint value);
    [LibraryImport(Runtime, EntryPoint = Message)]
    private static partial nint Send(nint obj, nint selector, nint value, nint argument);
    [LibraryImport(Runtime, EntryPoint = Message)]
    private static partial nint Send(nint obj, nint selector, nint value, nint argument, nint error);
    [LibraryImport(Runtime, EntryPoint = Message)]
    private static partial void SendVoid(nint obj, nint selector, nint a);
    [LibraryImport(Runtime, EntryPoint = Message)]
    private static partial void SendVoid(nint obj, nint selector, nint a, nint b);
    [LibraryImport(Runtime, EntryPoint = Message)]
    private static partial void SendVoid(nint obj, nint selector, nint a, nint b, nint c);
    [LibraryImport(Runtime, EntryPoint = Message)]
    internal static partial void DrawIndexed(nint obj, nint selector, nint type, nint count, nint indexType, nint buffer, nint offset);
    [LibraryImport(Runtime, EntryPoint = Message)]
    internal static partial void DispatchGroups(nint obj, nint selector, Size groups, Size threads);
    [LibraryImport(Runtime, EntryPoint = Message)]
    internal static partial void SetClearColor(nint obj, nint selector, Color color);
    [LibraryImport(Runtime, EntryPoint = Message)]
    internal static partial void SetClearDepth(nint obj, nint selector, double value);
    [LibraryImport(Runtime, EntryPoint = Message)]
    internal static partial void SetFlag(nint obj, nint selector, byte value);
    [LibraryImport(Runtime, EntryPoint = Message)]
    internal static partial void CopyTexture(nint obj, nint selector, nint texture, nuint slice, nuint level,
        Size origin, Size size, nint buffer, nuint offset, nuint pitch, nuint bytes);
    [LibraryImport(Runtime, EntryPoint = Message)]
    internal static partial void UploadTexture(nint obj, nint selector, nint buffer, nuint offset, nuint pitch,
        nuint bytes, Size size, nint texture, nuint slice, nuint level, Size origin);

    internal static nint Device()
    {
        if (!OperatingSystem.IsMacOSVersionAtLeast(11))
            throw new PlatformNotSupportedException("MSL 2.3 requires macOS 11 or later.");
        return Required(DefaultDevice(), "MTLCreateSystemDefaultDevice");
    }

    internal sealed class Pool : IDisposable
    {
        private nint handle = Push();
        public void Dispose()
        {
            if (handle == 0) return;
            Pop(handle);
            handle = 0;
        }
    }

    internal static nint Required(nint value, string operation) =>
        value != 0 ? value : throw new InvalidOperationException($"Metal failed to create {operation}.");
    internal static nint Get(nint obj, string name) => Send(obj, Sel(name));
    internal static nint Get(nint obj, string name, nint a) => Send(obj, Sel(name), a);
    internal static nint Get(nint obj, string name, nint a, nint b) => Send(obj, Sel(name), a, b);
    internal static void Set(nint obj, string name, nint a) => SendVoid(obj, Sel(name), a);
    internal static void Set(nint obj, string name, nint a, nint b) => SendVoid(obj, Sel(name), a, b);
    internal static void Set(nint obj, string name, nint a, nint b, nint c) => SendVoid(obj, Sel(name), a, b, c);
    internal static nint Item(nint descriptor, string property, int index) =>
        Required(Get(Get(descriptor, property), "objectAtIndexedSubscript:", index), property);
    internal static nint Descriptor(string className) =>
        Required(Get(Required(Get(Class(className), "new"), className), "autorelease"), className);
    internal static string Text(nint value) => Marshal.PtrToStringUTF8(Get(value, "UTF8String")) ?? string.Empty;
    internal static string Error(nint error) => Text(Get(error, "localizedDescription"));
    internal static void Release(nint owned)
    {
        if (owned != 0) Get(owned, "release");
    }

    internal static nint String(string value)
    {
        nint bytes = Marshal.StringToCoTaskMemUTF8(value);
        try { return Required(Get(Class("NSString"), "stringWithUTF8String:", bytes), "NSString"); }
        finally { Marshal.FreeCoTaskMem(bytes); }
    }

    internal static nint Compile(nint device, string selector, nint input, nint options = 0)
    {
        nint error = 0;
        nint result = options == 0
            ? Send(device, Sel(selector), input, (nint)(&error))
            : Send(device, Sel(selector), input, options, (nint)(&error));
        return result != 0 ? result : throw new InvalidOperationException($"Metal {selector} {Error(error)}");
    }
}
