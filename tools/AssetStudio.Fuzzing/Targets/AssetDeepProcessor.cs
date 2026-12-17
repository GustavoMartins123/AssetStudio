using System;
using AssetStudio.Fuzzing.Engine;

namespace AssetStudio.Fuzzing.Targets
{
    /// <summary>Drives the expensive, format-specific processing that object construction alone defers.</summary>
    public static class AssetDeepProcessor
    {
        private const int MaxResourceBytes = 8 * 1024 * 1024;

        public static void Process(Object obj, FuzzContext context, Feedback fb)
        {
            switch (obj)
            {
                case Texture2D texture:
                    {
                        long pixels = (long)texture.m_Width * texture.m_Height;
                        fb.Add($"tex:{texture.m_TextureFormat}:{Fz.Bucket(pixels)}");
                        if (texture.m_Width > 0 && texture.m_Height > 0 && pixels <= context.MaxDecodePixels)
                        {
                            Fz.Controlled(() =>
                            {
                                var converter = new Texture2DConverter(texture);
                                var buffer = new byte[pixels * 4];
                                converter.DecodeTexture2D(buffer);
                            }, fb, "texdecode");
                        }
                        break;
                    }
                case Mesh mesh:
                    Fz.Controlled(() => mesh.EnsureProcessed(), fb, "mesh");
                    break;
                case AudioClip clip:
                    Fz.Controlled(() =>
                    {
                        var reader = clip.m_AudioData;
                        if (reader == null)
                        {
                            return;
                        }
                        if (!reader.TryValidateAvailableRange() )
                        {
                            return;
                        }
                        var bytes = reader.GetData();
                        if (bytes.Length > 0 && bytes.Length <= MaxResourceBytes)
                        {
                            UnityAudioDecoder.DetectFsb5Codec(bytes);
                            UnityAudioDecoder.TryDecode(bytes, 0, out _, out _);
                        }
                    }, fb, "audio");
                    break;
                case Shader shader:
                    Fz.Controlled(() => shader.ConvertPreview(64 * 1024), fb, "shader");
                    break;
                case TextAsset text:
                    if (text.m_Script is { Length: > 0 and <= MaxResourceBytes } script)
                    {
                        Fz.Controlled(() => TextAssetBinaryFormatDetector.Detect(script, text.m_Name, null, inspectArchiveEntries: true), fb, "textfmt");
                    }
                    break;
            }
        }
    }
}
