#nullable enable
using System;
using System.Collections.Generic;
using OpenTK.Graphics.OpenGL;

namespace AssetStudio.Avalonia.Services.Viewport;

/// <summary>Exclusive owner of base GL texture names. Edited texture views borrow
/// these names and invalidate their cached index tables only when residency changes.</summary>
internal sealed class SceneGlTextureStore
{
    internal int[]? Ids { get; private set; }
    internal bool[]? Alpha { get; private set; }
    internal int Revision { get; private set; }

    internal void EnsureCapacity(int count)
    {
        if (count <= 0 || Ids is { } existing && existing.Length >= count) return;
        var ids = new int[count];
        var alpha = new bool[count];
        if (Ids != null) Array.Copy(Ids, ids, Ids.Length);
        if (Alpha != null) Array.Copy(Alpha, alpha, Alpha.Length);
        Ids = ids;
        Alpha = alpha;
        Revision++;
    }

    internal void Release()
    {
        var ids = Ids;
        Ids = null;
        Alpha = null;
        if (ids == null) return;
        Revision++;
        foreach (int id in ids)
        {
            if (id != 0)
            {
                try { GL.DeleteTexture(id); } catch { }
            }
        }
    }

    internal void Upload(List<PendingScene3DTextureUpload> texBatch, int expectedTextureSlots, int currentLoadId)
    {
        if (texBatch.Count == 0) return;
        int maxIdx = expectedTextureSlots;
        for (int i = 0; i < texBatch.Count; i++)
        {
            if (texBatch[i].LoadId == currentLoadId && texBatch[i].TextureIndex + 1 > maxIdx)
            {
                maxIdx = texBatch[i].TextureIndex + 1;
            }
        }
        EnsureCapacity(maxIdx);
        if (Ids == null) return;
        try
        {
            for (int i = 0; i < texBatch.Count; i++)
            {
                var item = texBatch[i];
                if (item.LoadId != currentLoadId || (uint)item.TextureIndex >= (uint)Ids.Length)
                {
                    continue;
                }
                int texId = GL.GenTexture();
                try
                {
                    GL.BindTexture(TextureTarget.Texture2D, texId);
                    GL.TexImage2D(
                        TextureTarget.Texture2D,
                        0,
                        PixelInternalFormat.Rgba8,
                        item.Width,
                        item.Height,
                        0,
                        PixelFormat.Rgba,
                        PixelType.UnsignedByte,
                        item.Rgba);
                    GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.LinearMipmapLinear);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);
                    bool alpha = item.PreserveAlpha && MeshPreviewControl.HasTransparentPixels(item.Rgba);
                    int previous = Ids[item.TextureIndex];
                    Ids[item.TextureIndex] = texId;
                    Alpha![item.TextureIndex] = alpha;
                    Revision++;
                    texId = 0;
                    if (previous != 0) GL.DeleteTexture(previous);
                }
                finally
                {
                    if (texId != 0) GL.DeleteTexture(texId);
                }
            }
        }
        finally
        {
            GL.BindTexture(TextureTarget.Texture2D, 0);
        }
    }
}
