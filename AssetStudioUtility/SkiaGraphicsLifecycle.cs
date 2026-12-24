#nullable enable
using System.Runtime.CompilerServices;
using System.Threading;
using SkiaSharp;

namespace AssetStudio
{
    public static class SkiaGraphicsLifecycle
    {
        private static int s_used;

        public static bool HasUsed => Volatile.Read(ref s_used) != 0;

        public static void MarkUsed()
        {
            if (Volatile.Read(ref s_used) == 0)
            {
                Volatile.Write(ref s_used, 1);
            }
        }

        public static void PurgeAllCachesIfUsed()
        {
            if (Volatile.Read(ref s_used) != 0)
            {
                PurgeCore();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void PurgeCore()
        {
            SKGraphics.PurgeAllCaches();
        }
    }
}
