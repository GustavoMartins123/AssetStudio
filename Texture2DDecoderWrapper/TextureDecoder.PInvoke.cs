using System.Runtime.InteropServices;

namespace Texture2DDecoder
{
    public static unsafe partial class TextureDecoder
    {
        [LibraryImport(T2DDll.DllName)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DecodeDXT1(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DecodeDXT3(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DecodeDXT5(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DecodePVRTC(void* data, int width, int height, void* image, [MarshalAs(UnmanagedType.Bool)] bool is2bpp);

        [LibraryImport(T2DDll.DllName)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DecodeETC1(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DecodeETC2(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DecodeETC2A1(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DecodeETC2A8(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DecodeEACR(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DecodeEACRSigned(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DecodeEACRG(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DecodeEACRGSigned(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DecodeBC4(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DecodeBC5(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DecodeBC6(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DecodeBC7(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DecodeATCRGB4(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DecodeATCRGBA8(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DecodeASTC(void* data, int width, int height, int blockWidth, int blockHeight, void* image);

        [LibraryImport(T2DDll.DllName)]
        private static partial void DisposeBuffer(ref void* ppBuffer);

        [LibraryImport(T2DDll.DllName)]
        private static partial void UnpackCrunch(void* data, uint dataSize, out void* result, out uint resultSize);

        [LibraryImport(T2DDll.DllName)]
        private static partial void UnpackCrunchLevel(void* data, uint dataSize, uint mipLevel, out void* result, out uint resultSize);

        [LibraryImport(T2DDll.DllName)]
        private static partial void UnpackUnityCrunch(void* data, uint dataSize, out void* result, out uint resultSize);

        [LibraryImport(T2DDll.DllName)]
        private static partial void UnpackUnityCrunchLevel(void* data, uint dataSize, uint mipLevel, out void* result, out uint resultSize);
    }
}
