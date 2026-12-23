using System.Runtime.InteropServices;

namespace Texture2DDecoder
{
    public static unsafe partial class TextureDecoder
    {
        [LibraryImport(T2DDll.DllName, EntryPoint = "GetActiveSimdLevel")]
        private static partial int GetActiveSimdLevelNative();

        [LibraryImport(T2DDll.DllName, EntryPoint = "SetSimdLevelOverride")]
        private static partial void SetSimdLevelOverrideNative(int level);

        [LibraryImport(T2DDll.DllName)]
        private static partial int DecodeDXT1(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        private static partial int DecodeDXT3(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        private static partial int DecodeDXT5(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        private static partial int DecodePVRTC(void* data, int width, int height, void* image, int is2bpp);

        [LibraryImport(T2DDll.DllName)]
        private static partial int DecodeETC1(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        private static partial int DecodeETC2(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        private static partial int DecodeETC2A1(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        private static partial int DecodeETC2A8(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        private static partial int DecodeEACR(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        private static partial int DecodeEACRSigned(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        private static partial int DecodeEACRG(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        private static partial int DecodeEACRGSigned(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        private static partial int DecodeBC4(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        private static partial int DecodeBC5(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        private static partial int DecodeBC6(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        private static partial int DecodeBC6Float(void* data, int width, int height, void* rgbaFloatImage, int isSigned);

        [LibraryImport(T2DDll.DllName)]
        private static partial int DecodeBC7(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        private static partial int DecodeATCRGB4(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        private static partial int DecodeATCRGBA8(void* data, int width, int height, void* image);

        [LibraryImport(T2DDll.DllName)]
        private static partial int DecodeASTC(void* data, int width, int height, int blockWidth, int blockHeight, void* image);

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

        [LibraryImport(T2DDll.DllName)]
        private static partial int GetCrunchLevelSize(void* data, uint dataSize, uint mipLevel);

        [LibraryImport(T2DDll.DllName)]
        private static partial int UnpackCrunchLevelInto(void* data, uint dataSize, uint mipLevel, void* dest, uint destSize, out uint outSize);

        [LibraryImport(T2DDll.DllName)]
        private static partial int GetUnityCrunchLevelSize(void* data, uint dataSize, uint mipLevel);

        [LibraryImport(T2DDll.DllName)]
        private static partial int UnpackUnityCrunchLevelInto(void* data, uint dataSize, uint mipLevel, void* dest, uint destSize, out uint outSize);
    }
}
