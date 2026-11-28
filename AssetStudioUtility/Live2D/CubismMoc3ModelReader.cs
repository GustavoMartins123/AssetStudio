#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace AssetStudio.Live2D;

public enum CubismBlendMode
{
    Normal = 0,
    Additive = 1,
    Multiply = 2
}

public sealed record CubismCanvasInfo(
    float PixelsPerUnit,
    float OriginX,
    float OriginY,
    float Width,
    float Height);

public sealed record CubismParameterSpec(
    string Id,
    float MinValue,
    float MaxValue,
    float DefaultValue);

public sealed record CubismPartSpec(
    string Id,
    int ParentPartIndex,
    float DefaultOpacity);

public sealed class CubismDrawableSpec
{
    public string Id { get; init; } = string.Empty;
    public int TextureIndex { get; init; }
    public int ParentPartIndex { get; init; } = -1;
    public int DrawOrder { get; init; }
    public int RenderOrder { get; init; }
    public float DefaultOpacity { get; init; } = 1f;
    public CubismBlendMode BlendMode { get; init; } = CubismBlendMode.Normal;
    public bool IsDoubleSided { get; init; } = true;
    public float[] Positions { get; init; } = Array.Empty<float>(); // interleaved x, y (canvas units)
    public float[] Uvs { get; init; } = Array.Empty<float>();       // interleaved u, v [0..1]
    public ushort[] Indices { get; init; } = Array.Empty<ushort>(); // triangle indices
    public int VertexCount => Positions.Length / 2;
}

public sealed class CubismMoc3ModelData
{
    public CubismMoc3Header Header { get; init; } = null!;
    public CubismCanvasInfo Canvas { get; init; } = new(100f, 0.5f, 0.5f, 10f, 10f);
    public IReadOnlyList<CubismParameterSpec> Parameters { get; init; } = Array.Empty<CubismParameterSpec>();
    public IReadOnlyList<CubismPartSpec> Parts { get; init; } = Array.Empty<CubismPartSpec>();
    public IReadOnlyList<CubismDrawableSpec> Drawables { get; init; } = Array.Empty<CubismDrawableSpec>();
    public bool HasDecodedGeometry => Drawables.Count > 0;
    public IReadOnlyList<string> Diagnostics { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Pure-C# binary reader for Live2D Cubism 3/4/5 <c>.moc3</c> model tables (CanvasInfo, Parts,
/// Parameters, ArtMesh Drawables, vertex positions, UVs, triangle indices, draw/render orders, and opacities).
/// Degrades gracefully with diagnostics on header-only or unverified future .moc3 layouts.
/// </summary>
public static class CubismMoc3ModelReader
{
    private const int SectionTableOffset = 64;
    private const int IdStringStride = 64;

    public static bool TryReadModel(ReadOnlySpan<byte> data, out CubismMoc3ModelData? model, out string? error)
    {
        model = null;
        if (!CubismMoc3Parser.TryParse(data, out var header, out error) || header == null)
        {
            return false;
        }

        var diagnostics = new List<string>();
        if (!string.IsNullOrWhiteSpace(header.Warning))
        {
            diagnostics.Add(header.Warning!);
        }

        var defaultCanvas = new CubismCanvasInfo(100f, 0.5f, 0.5f, 10f, 10f);

        // Need section offset table (>= 21 uint32 pointers = 84 bytes at offset 64 => 148 bytes minimum)
        if (data.Length < SectionTableOffset + 21 * 4)
        {
            diagnostics.Add("MOC3 payload contains header only (no section offset table); using texture preview fallback.");
            model = new CubismMoc3ModelData { Header = header, Canvas = defaultCanvas, Diagnostics = diagnostics };
            return true;
        }

        bool be = header.IsBigEndian;
        uint countInfoOff = ReadUInt32(data, SectionTableOffset + 0 * 4, be);
        uint canvasInfoOff = ReadUInt32(data, SectionTableOffset + 1 * 4, be);
        uint partsOff = ReadUInt32(data, SectionTableOffset + 2 * 4, be);
        uint artMeshesOff = ReadUInt32(data, SectionTableOffset + 8 * 4, be);
        uint parametersOff = ReadUInt32(data, SectionTableOffset + 9 * 4, be);
        uint partKeyformsOff = ReadUInt32(data, SectionTableOffset + 10 * 4, be);
        uint artMeshKeyformsOff = ReadUInt32(data, SectionTableOffset + 13 * 4, be);
        uint keyformPositionsOff = ReadUInt32(data, SectionTableOffset + 14 * 4, be);
        uint uvsOff = ReadUInt32(data, SectionTableOffset + 19 * 4, be);
        uint vertexIndicesOff = ReadUInt32(data, SectionTableOffset + 20 * 4, be);

        if (countInfoOff == 0 || countInfoOff > (uint)data.Length - 21 * 4)
        {
            diagnostics.Add("MOC3 CountInfoTable offset is zero or out of bounds; using texture preview fallback.");
            model = new CubismMoc3ModelData { Header = header, Canvas = defaultCanvas, Diagnostics = diagnostics };
            return true;
        }

        // CountInfoTable (uint32 counts):
        //  [0]=Parts, [4]=ArtMeshes, [5]=Parameters, [6]=PartKeyforms, [9]=ArtMeshKeyforms,
        //  [10]=KeyformPositions (float count), [15]=Uvs (float count), [16]=VertexIndices (uint16 count)
        int partCount = ClampCount(ReadUInt32(data, (int)countInfoOff + 0 * 4, be), 4096);
        int artMeshCount = ClampCount(ReadUInt32(data, (int)countInfoOff + 4 * 4, be), 8192);
        int paramCount = ClampCount(ReadUInt32(data, (int)countInfoOff + 5 * 4, be), 4096);
        int partKeyformCount = ClampCount(ReadUInt32(data, (int)countInfoOff + 6 * 4, be), 65536);
        int artMeshKeyformCount = ClampCount(ReadUInt32(data, (int)countInfoOff + 9 * 4, be), 262144);
        int keyformPosFloatCount = ClampCount(ReadUInt32(data, (int)countInfoOff + 10 * 4, be), 8_000_000);
        int uvFloatCount = ClampCount(ReadUInt32(data, (int)countInfoOff + 15 * 4, be), 8_000_000);
        int vertexIndexCount = ClampCount(ReadUInt32(data, (int)countInfoOff + 16 * 4, be), 8_000_000);

        // CanvasInfo (20 bytes: ppu, originX, originY, width, height)
        var canvas = defaultCanvas;
        if (canvasInfoOff > 0 && canvasInfoOff <= (uint)data.Length - 20)
        {
            float ppu = ReadFloat(data, (int)canvasInfoOff + 0, be);
            float ox = ReadFloat(data, (int)canvasInfoOff + 4, be);
            float oy = ReadFloat(data, (int)canvasInfoOff + 8, be);
            float cw = ReadFloat(data, (int)canvasInfoOff + 12, be);
            float ch = ReadFloat(data, (int)canvasInfoOff + 16, be);
            if (float.IsFinite(ppu) && ppu > 0f && float.IsFinite(cw) && cw > 0f && float.IsFinite(ch) && ch > 0f)
            {
                canvas = new CubismCanvasInfo(ppu, ox, oy, cw, ch);
            }
        }

        // Parameters table: pointer array [0]=runtime, [1]=Ids(64B*n), [2]=MaxValues, [3]=MinValues, [4]=DefaultValues
        var parameters = new List<CubismParameterSpec>(paramCount);
        if (paramCount > 0 && parametersOff > 0 && parametersOff <= (uint)data.Length - 5 * 4)
        {
            uint pIdsOff = ReadUInt32(data, (int)parametersOff + 1 * 4, be);
            uint pMaxOff = ReadUInt32(data, (int)parametersOff + 2 * 4, be);
            uint pMinOff = ReadUInt32(data, (int)parametersOff + 3 * 4, be);
            uint pDefOff = ReadUInt32(data, (int)parametersOff + 4 * 4, be);

            if (IsRangeValid(data, pIdsOff, (long)paramCount * IdStringStride)
                && IsRangeValid(data, pMaxOff, (long)paramCount * 4)
                && IsRangeValid(data, pMinOff, (long)paramCount * 4)
                && IsRangeValid(data, pDefOff, (long)paramCount * 4))
            {
                for (int i = 0; i < paramCount; i++)
                {
                    string id = ReadFixedString(data, (int)pIdsOff + i * IdStringStride, IdStringStride);
                    if (string.IsNullOrWhiteSpace(id)) id = $"Param_{i}";
                    float maxV = ReadFloat(data, (int)pMaxOff + i * 4, be);
                    float minV = ReadFloat(data, (int)pMinOff + i * 4, be);
                    float defV = ReadFloat(data, (int)pDefOff + i * 4, be);
                    if (!float.IsFinite(minV)) minV = 0f;
                    if (!float.IsFinite(maxV) || maxV < minV) maxV = Math.Max(minV, 1f);
                    if (!float.IsFinite(defV)) defV = minV;
                    parameters.Add(new CubismParameterSpec(id, minV, maxV, Math.Clamp(defV, minV, maxV)));
                }
            }
        }

        // Part keyform default opacities
        float[] partKeyformOpacities = Array.Empty<float>();
        if (partKeyformCount > 0 && partKeyformsOff > 0 && partKeyformsOff <= (uint)data.Length - 4)
        {
            uint pkDrawOrderOff = ReadUInt32(data, (int)partKeyformsOff + 0, be);
            if (IsRangeValid(data, pkDrawOrderOff, (long)partKeyformCount * 4))
            {
                partKeyformOpacities = new float[partKeyformCount];
                for (int i = 0; i < partKeyformCount; i++)
                    partKeyformOpacities[i] = ReadFloat(data, (int)pkDrawOrderOff + i * 4, be);
            }
        }

        // Parts table: [0]=runtime, [1]=Ids, [2]=KeyformBindingSources, [3]=KeyformSourcesBegin, [4]=KeyformSourcesCount, [5]=Visible, [6]=Enabled, [7]=ParentPartIndex
        var parts = new List<CubismPartSpec>(partCount);
        if (partCount > 0 && partsOff > 0 && partsOff <= (uint)data.Length - 8 * 4)
        {
            uint partIdsOff = ReadUInt32(data, (int)partsOff + 1 * 4, be);
            uint partKfBeginOff = ReadUInt32(data, (int)partsOff + 3 * 4, be);
            uint partParentOff = ReadUInt32(data, (int)partsOff + 7 * 4, be);
            if (IsRangeValid(data, partIdsOff, (long)partCount * IdStringStride))
            {
                for (int i = 0; i < partCount; i++)
                {
                    string id = ReadFixedString(data, (int)partIdsOff + i * IdStringStride, IdStringStride);
                    if (string.IsNullOrWhiteSpace(id)) id = $"Part_{i}";
                    int parentIdx = IsRangeValid(data, partParentOff, (long)partCount * 4)
                        ? ReadInt32(data, (int)partParentOff + i * 4, be)
                        : -1;
                    float opacity = 1f;
                    if (IsRangeValid(data, partKfBeginOff, (long)partCount * 4))
                    {
                        int kfIdx = ReadInt32(data, (int)partKfBeginOff + i * 4, be);
                        if ((uint)kfIdx < (uint)partKeyformOpacities.Length && float.IsFinite(partKeyformOpacities[kfIdx]))
                        {
                            opacity = Math.Clamp(partKeyformOpacities[kfIdx], 0f, 1f);
                        }
                    }
                    parts.Add(new CubismPartSpec(id, parentIdx, opacity));
                }
            }
        }

        // Global geometry buffers: KeyformPositions (float[]), Uvs (float[]), VertexIndices (ushort[])
        float[] allPositions = ReadFloatArraySection(data, keyformPositionsOff, keyformPosFloatCount, be);
        float[] allUvs = ReadFloatArraySection(data, uvsOff, uvFloatCount, be);
        ushort[] allIndices = ReadUInt16ArraySection(data, vertexIndicesOff, vertexIndexCount, be);

        // ArtMeshKeyforms table: [0]=Opacities(float), [1]=DrawOrders(float), [2]=KeyformPositionSourcesBeginIndices(int)
        float[] amKfOpacities = Array.Empty<float>();
        float[] amKfDrawOrders = Array.Empty<float>();
        int[] amKfPosBegins = Array.Empty<int>();
        if (artMeshKeyformCount > 0 && artMeshKeyformsOff > 0 && artMeshKeyformsOff <= (uint)data.Length - 3 * 4)
        {
            uint opOff = ReadUInt32(data, (int)artMeshKeyformsOff + 0 * 4, be);
            uint doOff = ReadUInt32(data, (int)artMeshKeyformsOff + 1 * 4, be);
            uint pbOff = ReadUInt32(data, (int)artMeshKeyformsOff + 2 * 4, be);
            amKfOpacities = ReadFloatArrayDirect(data, opOff, artMeshKeyformCount, be);
            amKfDrawOrders = ReadFloatArrayDirect(data, doOff, artMeshKeyformCount, be);
            amKfPosBegins = ReadInt32ArrayDirect(data, pbOff, artMeshKeyformCount, be);
        }

        // ArtMeshes table (documented Cubism 3/4/5 pointer layout):
        //  [0]=runtime, [1]=Ids(64B*n), [2]=KeyformBindingSources, [3]=KeyformSourcesBegin,
        //  [4]=KeyformSourcesCount, [5]=IsVisible, [6]=IsEnabled, [7]=ParentPartIndices,
        //  [8]=ParentDeformerIndices, [9]=TextureNos, [10]=DrawableFlags, [11]=VertexCounts,
        //  [12]=UvSourcesBeginIndices, [13]=PositionIndexSourcesBeginIndices, [14]=PositionIndexSourcesCounts
        var drawables = new List<CubismDrawableSpec>(artMeshCount);
        if (artMeshCount > 0 && artMeshesOff > 0 && artMeshesOff <= (uint)data.Length - 15 * 4)
        {
            uint idsOff = ReadUInt32(data, (int)artMeshesOff + 1 * 4, be);
            uint kfBeginOff = ReadUInt32(data, (int)artMeshesOff + 3 * 4, be);
            uint parentPartOff = ReadUInt32(data, (int)artMeshesOff + 7 * 4, be);
            uint texNoOff = ReadUInt32(data, (int)artMeshesOff + 9 * 4, be);
            uint flagsOff = ReadUInt32(data, (int)artMeshesOff + 10 * 4, be);
            uint vCountOff = ReadUInt32(data, (int)artMeshesOff + 11 * 4, be);
            uint uvBeginOff = ReadUInt32(data, (int)artMeshesOff + 12 * 4, be);
            uint idxBeginOff = ReadUInt32(data, (int)artMeshesOff + 13 * 4, be);
            uint idxCountOff = ReadUInt32(data, (int)artMeshesOff + 14 * 4, be);

            if (IsRangeValid(data, idsOff, (long)artMeshCount * IdStringStride)
                && IsRangeValid(data, vCountOff, (long)artMeshCount * 4)
                && IsRangeValid(data, uvBeginOff, (long)artMeshCount * 4)
                && IsRangeValid(data, idxBeginOff, (long)artMeshCount * 4)
                && IsRangeValid(data, idxCountOff, (long)artMeshCount * 4))
            {
                for (int i = 0; i < artMeshCount; i++)
                {
                    string id = ReadFixedString(data, (int)idsOff + i * IdStringStride, IdStringStride);
                    if (string.IsNullOrWhiteSpace(id)) id = $"ArtMesh_{i}";

                    int vCount = ReadInt32(data, (int)vCountOff + i * 4, be);
                    int uvBegin = ReadInt32(data, (int)uvBeginOff + i * 4, be);
                    int idxBegin = ReadInt32(data, (int)idxBeginOff + i * 4, be);
                    int idxCount = ReadInt32(data, (int)idxCountOff + i * 4, be);
                    int texNo = IsRangeValid(data, texNoOff, (long)artMeshCount * 4) ? ReadInt32(data, (int)texNoOff + i * 4, be) : 0;
                    int parentPart = IsRangeValid(data, parentPartOff, (long)artMeshCount * 4) ? ReadInt32(data, (int)parentPartOff + i * 4, be) : -1;
                    byte flags = IsRangeValid(data, flagsOff, artMeshCount) ? data[(int)flagsOff + i] : (byte)0;

                    if (vCount <= 0 || idxCount < 3 || idxCount % 3 != 0) continue;

                    int kfIdx = IsRangeValid(data, kfBeginOff, (long)artMeshCount * 4)
                        ? ReadInt32(data, (int)kfBeginOff + i * 4, be)
                        : i;

                    float opacity = (uint)kfIdx < (uint)amKfOpacities.Length && float.IsFinite(amKfOpacities[kfIdx])
                        ? Math.Clamp(amKfOpacities[kfIdx], 0f, 1f)
                        : 1f;
                    int drawOrder = (uint)kfIdx < (uint)amKfDrawOrders.Length && float.IsFinite(amKfDrawOrders[kfIdx])
                        ? (int)MathF.Round(amKfDrawOrders[kfIdx])
                        : i;
                    int posBegin = (uint)kfIdx < (uint)amKfPosBegins.Length ? amKfPosBegins[kfIdx] : -1;

                    int posFloatStart = posBegin * 2;
                    int uvFloatStart = uvBegin * 2;
                    if (posBegin < 0 || uvBegin < 0 || idxBegin < 0
                        || posFloatStart + vCount * 2 > allPositions.Length
                        || uvFloatStart + vCount * 2 > allUvs.Length
                        || idxBegin + idxCount > allIndices.Length)
                    {
                        continue;
                    }

                    var positions = new float[vCount * 2];
                    var uvs = new float[vCount * 2];
                    var indices = new ushort[idxCount];
                    Array.Copy(allPositions, posFloatStart, positions, 0, vCount * 2);
                    Array.Copy(allUvs, uvFloatStart, uvs, 0, vCount * 2);
                    Array.Copy(allIndices, idxBegin, indices, 0, idxCount);

                    CubismBlendMode blendMode = (flags & 0x01) != 0
                        ? CubismBlendMode.Additive
                        : ((flags & 0x02) != 0 ? CubismBlendMode.Multiply : CubismBlendMode.Normal);
                    bool doubleSided = (flags & 0x04) != 0;

                    drawables.Add(new CubismDrawableSpec
                    {
                        Id = id,
                        TextureIndex = Math.Max(0, texNo),
                        ParentPartIndex = parentPart,
                        DrawOrder = drawOrder,
                        RenderOrder = drawOrder,
                        DefaultOpacity = opacity,
                        BlendMode = blendMode,
                        IsDoubleSided = doubleSided,
                        Positions = positions,
                        Uvs = uvs,
                        Indices = indices
                    });
                }
            }
        }

        model = new CubismMoc3ModelData
        {
            Header = header,
            Canvas = canvas,
            Parameters = parameters,
            Parts = parts,
            Drawables = drawables,
            Diagnostics = diagnostics
        };
        return true;
    }

    private static float[] ReadFloatArraySection(ReadOnlySpan<byte> data, uint sectionOff, int floatCount, bool be)
    {
        if (sectionOff == 0 || floatCount <= 0 || sectionOff > (uint)data.Length - 4) return Array.Empty<float>();
        uint dataOff = ReadUInt32(data, (int)sectionOff, be);
        return ReadFloatArrayDirect(data, dataOff, floatCount, be);
    }

    private static float[] ReadFloatArrayDirect(ReadOnlySpan<byte> data, uint dataOff, int floatCount, bool be)
    {
        if (dataOff == 0 || floatCount <= 0 || !IsRangeValid(data, dataOff, (long)floatCount * 4)) return Array.Empty<float>();
        var arr = new float[floatCount];
        for (int i = 0; i < floatCount; i++)
            arr[i] = ReadFloat(data, (int)dataOff + i * 4, be);
        return arr;
    }

    private static int[] ReadInt32ArrayDirect(ReadOnlySpan<byte> data, uint dataOff, int count, bool be)
    {
        if (dataOff == 0 || count <= 0 || !IsRangeValid(data, dataOff, (long)count * 4)) return Array.Empty<int>();
        var arr = new int[count];
        for (int i = 0; i < count; i++)
            arr[i] = ReadInt32(data, (int)dataOff + i * 4, be);
        return arr;
    }

    private static ushort[] ReadUInt16ArraySection(ReadOnlySpan<byte> data, uint sectionOff, int count, bool be)
    {
        if (sectionOff == 0 || count <= 0 || sectionOff > (uint)data.Length - 4) return Array.Empty<ushort>();
        uint dataOff = ReadUInt32(data, (int)sectionOff, be);
        if (dataOff == 0 || !IsRangeValid(data, dataOff, (long)count * 2)) return Array.Empty<ushort>();
        var arr = new ushort[count];
        for (int i = 0; i < count; i++)
            arr[i] = be
                ? BinaryPrimitives.ReadUInt16BigEndian(data.Slice((int)dataOff + i * 2, 2))
                : BinaryPrimitives.ReadUInt16LittleEndian(data.Slice((int)dataOff + i * 2, 2));
        return arr;
    }

    private static bool IsRangeValid(ReadOnlySpan<byte> data, uint offset, long length)
        => offset > 0 && length >= 0 && (long)offset + length <= data.Length;

    private static int ClampCount(uint raw, int max) => raw <= (uint)max ? (int)raw : 0;

    private static uint ReadUInt32(ReadOnlySpan<byte> data, int offset, bool be)
        => be ? BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4)) : BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));

    private static int ReadInt32(ReadOnlySpan<byte> data, int offset, bool be)
        => be ? BinaryPrimitives.ReadInt32BigEndian(data.Slice(offset, 4)) : BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));

    private static float ReadFloat(ReadOnlySpan<byte> data, int offset, bool be)
        => be ? BinaryPrimitives.ReadSingleBigEndian(data.Slice(offset, 4)) : BinaryPrimitives.ReadSingleLittleEndian(data.Slice(offset, 4));

    private static string ReadFixedString(ReadOnlySpan<byte> data, int offset, int maxLen)
    {
        var slice = data.Slice(offset, maxLen);
        int nul = slice.IndexOf((byte)0);
        if (nul >= 0) slice = slice.Slice(0, nul);
        return Encoding.UTF8.GetString(slice).Trim();
    }
}
