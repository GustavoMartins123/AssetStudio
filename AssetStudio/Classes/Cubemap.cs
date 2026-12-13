#nullable enable
using System;
using System.IO;
using System.Runtime.CompilerServices;

namespace AssetStudio
{
    public sealed class Cubemap : Texture
    {
        public Texture2D Image { get; }
        public bool IsTruncated { get; private set; }

        public Cubemap(ObjectReader reader) : base(reader)
        {
            try
            {
                Image = new Texture2D(reader);
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                IsTruncated = true;
                Logger.Warning($"Cubemap '{m_Name}' (PathID {m_PathID}): failed to parse Texture2D payload ({ex.GetType().Name}: {ex.Message}).");
                Image = CreateEmptyFallbackImage(reader);
            }
        }

        public override void DetachTemporaryReader()
        {
            base.DetachTemporaryReader();
            Image?.DetachTemporaryReader();
        }

        private Texture2D CreateEmptyFallbackImage(ObjectReader sourceReader)
        {
            var fallback = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
            fallback.assetsFile = assetsFile;
            fallback.reader = sourceReader;
            fallback.m_PathID = m_PathID;
            fallback.version = version;
            fallback.platform = platform;
            fallback.type = ClassIDType.Texture2D;
            fallback.serializedType = serializedType;
            fallback.byteSize = byteSize;
            fallback.m_Name = m_Name;
            fallback.m_TextureSettings = new GLTextureSettings();
            fallback.image_data = new ResourceReader(sourceReader, sourceReader.byteStart, 0);
            return fallback;
        }
    }
}
