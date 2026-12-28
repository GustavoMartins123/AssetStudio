#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;

namespace AssetStudio
{
    public sealed class LightProbeProxyVolume : Behaviour
    {
        public long PayloadOffset { get; }

        public LightProbeProxyVolume(ObjectReader reader) : base(reader)
        {
            PayloadOffset = reader.Position - reader.byteStart;
        }
    }

    public sealed class LightProbeOcclusion
    {
        public int[] m_ProbeOcclusionLightIndex = new int[4];
        public float[] m_Occlusion = new float[4];
        public sbyte[] m_OcclusionMaskChannel = new sbyte[4];
    }

    public sealed class LightProbeTetrahedron
    {
        public int[] indices = new int[4];
        public int[] neighbors = new int[4];
        public float[] matrix = new float[12];
    }

    public sealed class ProbeSetIndex
    {
        public byte[] m_Hash = new byte[16];
        public int m_Offset;
        public int m_Size;
    }

    public sealed class NonTetrahedralizedProbeSetIndexEntry
    {
        public byte[] m_Hash = new byte[16];
        public int m_Index;
    }

    public sealed class LightProbes : NamedObject
    {
        public LightProbeTetrahedron[] m_Tetrahedra = Array.Empty<LightProbeTetrahedron>();
        public Vector3[] m_HullRays = Array.Empty<Vector3>();
        public ProbeSetIndex[] m_ProbeSets = Array.Empty<ProbeSetIndex>();
        public NonTetrahedralizedProbeSetIndexEntry[] m_NonTetrahedralizedProbeSetIndexMap = Array.Empty<NonTetrahedralizedProbeSetIndexEntry>();
        public Vector3[] m_Positions = Array.Empty<Vector3>();
        public SphericalHarmonicsL2[] m_BakedCoefficients = Array.Empty<SphericalHarmonicsL2>();
        public LightProbeOcclusion[] m_BakedLightOcclusion = Array.Empty<LightProbeOcclusion>();
        public bool IsTruncated { get; private set; }

        public LightProbes(ObjectReader reader) : base(reader)
        {
            if (TryReadFromTypeTree(reader))
            {
                return;
            }

            ReadBinary(reader);
        }

        private bool TryReadFromTypeTree(ObjectReader reader)
        {
            var typeTree = serializedType?.m_Type;
            if (typeTree?.m_Nodes == null || typeTree.m_Nodes.Count == 0)
            {
                return false;
            }

            if (!TypeTreeHelper.TryReadType(typeTree, reader, out OrderedDictionary? dict, out var error) || dict == null)
            {
                throw new InvalidDataException($"Cannot read LightProbes type tree for object {m_PathID}: {error}");
            }

            try
            {
                if (dict.Contains("m_Name") && dict["m_Name"] is string parsedName)
                {
                    m_Name = parsedName;
                }

                // Positions and tetrahedralization reside inside m_Data (Unity 5.0+) or top-level dict
                IDictionary? dataDict = dict.Contains("m_Data") ? dict["m_Data"] as IDictionary : null;
                IDictionary? tetDict = null;
                if (dataDict != null && dataDict.Contains("m_Tetrahedralization") && dataDict["m_Tetrahedralization"] is IDictionary dataTet)
                {
                    tetDict = dataTet;
                }
                else if (dict.Contains("m_Tetrahedralization") && dict["m_Tetrahedralization"] is IDictionary topTet)
                {
                    tetDict = topTet;
                }
                else
                {
                    tetDict = dataDict ?? dict;
                }

                if (tetDict.Contains("m_Tetrahedra") && tetDict["m_Tetrahedra"] is IEnumerable tetSeq && tetDict["m_Tetrahedra"] is not string)
                {
                    var tetrahedra = new List<LightProbeTetrahedron>();
                    foreach (var item in tetSeq)
                    {
                        if (item is not IDictionary tDict)
                        {
                            continue;
                        }

                        var tet = new LightProbeTetrahedron
                        {
                            indices = ReadFixedIntArray(tDict, "indices", 4),
                            neighbors = ReadFixedIntArray(tDict, "neighbors", 4),
                            matrix = ReadMatrix3x4(tDict, "matrix")
                        };
                        tetrahedra.Add(tet);
                    }
                    m_Tetrahedra = tetrahedra.Count > 0 ? tetrahedra.ToArray() : Array.Empty<LightProbeTetrahedron>();
                }

                if (tetDict.Contains("m_HullRays") && tetDict["m_HullRays"] is IEnumerable hullSeq && tetDict["m_HullRays"] is not string)
                {
                    m_HullRays = ReadVector3Array(hullSeq);
                }

                IEnumerable? probeSetsSeq = null;
                if (dataDict != null && dataDict.Contains("m_ProbeSets") && dataDict["m_ProbeSets"] is IEnumerable dataSets && dataDict["m_ProbeSets"] is not string)
                {
                    probeSetsSeq = dataSets;
                }
                else if (dict.Contains("m_ProbeSets") && dict["m_ProbeSets"] is IEnumerable topSets && dict["m_ProbeSets"] is not string)
                {
                    probeSetsSeq = topSets;
                }

                if (probeSetsSeq != null)
                {
                    var sets = new List<ProbeSetIndex>();
                    foreach (var item in probeSetsSeq)
                    {
                        if (item is not IDictionary sDict)
                        {
                            continue;
                        }

                        var entry = new ProbeSetIndex
                        {
                            m_Hash = ReadHash128Bytes(sDict, "m_Hash")
                        };
                        TypeTreeHelper.TryExtractInt32(sDict, "m_Offset", out entry.m_Offset);
                        TypeTreeHelper.TryExtractInt32(sDict, "m_Size", out entry.m_Size);
                        sets.Add(entry);
                    }
                    m_ProbeSets = sets.Count > 0 ? sets.ToArray() : Array.Empty<ProbeSetIndex>();
                }

                IEnumerable? positionsSeq = null;
                if (dataDict != null && dataDict.Contains("m_Positions") && dataDict["m_Positions"] is IEnumerable dataPos && dataDict["m_Positions"] is not string)
                {
                    positionsSeq = dataPos;
                }
                else if (dict.Contains("m_Positions") && dict["m_Positions"] is IEnumerable topPos && dict["m_Positions"] is not string)
                {
                    positionsSeq = topPos;
                }

                if (positionsSeq != null)
                {
                    m_Positions = ReadVector3Array(positionsSeq);
                }

                IEnumerable? nonTetSeq = null;
                if (dataDict != null && dataDict.Contains("m_NonTetrahedralizedProbeSetIndexMap") && dataDict["m_NonTetrahedralizedProbeSetIndexMap"] is IEnumerable dataNonTet && dataDict["m_NonTetrahedralizedProbeSetIndexMap"] is not string)
                {
                    nonTetSeq = dataNonTet;
                }
                else if (dict.Contains("m_NonTetrahedralizedProbeSetIndexMap") && dict["m_NonTetrahedralizedProbeSetIndexMap"] is IEnumerable topNonTet && dict["m_NonTetrahedralizedProbeSetIndexMap"] is not string)
                {
                    nonTetSeq = topNonTet;
                }

                if (nonTetSeq != null)
                {
                    var entries = new List<NonTetrahedralizedProbeSetIndexEntry>();
                    foreach (var item in nonTetSeq)
                    {
                        if (item is not IDictionary pairDict)
                        {
                            continue;
                        }

                        var entry = new NonTetrahedralizedProbeSetIndexEntry
                        {
                            m_Hash = ReadHash128Bytes(pairDict, "first")
                        };
                        TypeTreeHelper.TryExtractInt32(pairDict, "second", out entry.m_Index);
                        entries.Add(entry);
                    }
                    m_NonTetrahedralizedProbeSetIndexMap = entries.Count > 0 ? entries.ToArray() : Array.Empty<NonTetrahedralizedProbeSetIndexEntry>();
                }

                if (dict.Contains("m_BakedCoefficients") && dict["m_BakedCoefficients"] is IEnumerable coeffSeq && dict["m_BakedCoefficients"] is not string)
                {
                    var coeffs = new List<SphericalHarmonicsL2>();
                    foreach (var item in coeffSeq)
                    {
                        if (item is IDictionary shDict && SphericalHarmonicsL2.TryReadFromTypeTree(shDict, out var sh))
                        {
                            coeffs.Add(sh);
                        }
                    }
                    m_BakedCoefficients = coeffs.Count > 0 ? coeffs.ToArray() : Array.Empty<SphericalHarmonicsL2>();
                }

                if (dict.Contains("m_BakedLightOcclusion") && dict["m_BakedLightOcclusion"] is IEnumerable occSeq && dict["m_BakedLightOcclusion"] is not string)
                {
                    var occlusions = new List<LightProbeOcclusion>();
                    foreach (var item in occSeq)
                    {
                        if (item is not IDictionary occDict)
                        {
                            continue;
                        }

                        var occ = new LightProbeOcclusion();
                        if (occDict.Contains("m_ProbeOcclusionLightIndex") && occDict["m_ProbeOcclusionLightIndex"] is IEnumerable idxSeq && occDict["m_ProbeOcclusionLightIndex"] is not string)
                        {
                            occ.m_ProbeOcclusionLightIndex = ReadIntArray(idxSeq);
                        }
                        if (occDict.Contains("m_Occlusion") && occDict["m_Occlusion"] is IEnumerable valSeq && occDict["m_Occlusion"] is not string)
                        {
                            occ.m_Occlusion = ReadFloatArray(valSeq);
                        }
                        if (occDict.Contains("m_OcclusionMaskChannel") && occDict["m_OcclusionMaskChannel"] is IEnumerable chSeq && occDict["m_OcclusionMaskChannel"] is not string)
                        {
                            occ.m_OcclusionMaskChannel = ReadSByteArray(chSeq);
                        }
                        occlusions.Add(occ);
                    }
                    m_BakedLightOcclusion = occlusions.Count > 0 ? occlusions.ToArray() : Array.Empty<LightProbeOcclusion>();
                }

                return true;
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                IsTruncated = true;
                Logger.Warning($"LightProbes '{m_Name}' (PathID {m_PathID}): TypeTree read failed ({ex.GetType().Name}: {ex.Message}).");
                return true;
            }
        }

        private void ReadBinary(ObjectReader reader)
        {
            try
            {
                bool is5_0OrUp = IsVersionAtLeast(5, 0);
                bool is5_6OrUp = IsVersionAtLeast(5, 6);

                if (is5_0OrUp)
                {
                    // LightProbeData.m_Tetrahedralization.m_Tetrahedra: each Tetrahedron = indices[4] (16) + neighbors[4] (16) + Matrix3x4f (48) = 80B
                    if (RemainingObjectBytes(reader) < 4) return;
                    int tetCount = reader.ReadInt32();
                    reader.CheckArrayLength(tetCount);
                    EnsureRemainingBytes(reader, checked(tetCount * 80L));
                    if (tetCount > 0)
                    {
                        var tetrahedra = new LightProbeTetrahedron[tetCount];
                        for (int i = 0; i < tetCount; i++)
                        {
                            var tet = new LightProbeTetrahedron();
                            for (int j = 0; j < tet.indices.Length; j++) tet.indices[j] = reader.ReadInt32();
                            for (int j = 0; j < tet.neighbors.Length; j++) tet.neighbors[j] = reader.ReadInt32();
                            for (int j = 0; j < tet.matrix.Length; j++) tet.matrix[j] = reader.ReadSingle();
                            tetrahedra[i] = tet;
                        }
                        m_Tetrahedra = tetrahedra;
                    }

                    // LightProbeData.m_Tetrahedralization.m_HullRays: Vector3f[] (12B each)
                    if (RemainingObjectBytes(reader) < 4) return;
                    int hullRayCount = reader.ReadInt32();
                    reader.CheckArrayLength(hullRayCount);
                    EnsureRemainingBytes(reader, checked(hullRayCount * 12L));
                    if (hullRayCount > 0)
                    {
                        var hullRays = new Vector3[hullRayCount];
                        for (int i = 0; i < hullRayCount; i++)
                        {
                            hullRays[i] = reader.ReadVector3();
                        }
                        m_HullRays = hullRays;
                    }

                    // LightProbeData.m_ProbeSets: ProbeSetIndex[] (Hash128 16B + m_Offset 4B + m_Size 4B = 24B each)
                    if (RemainingObjectBytes(reader) < 4) return;
                    int probeSetCount = reader.ReadInt32();
                    reader.CheckArrayLength(probeSetCount);
                    EnsureRemainingBytes(reader, checked(probeSetCount * 24L));
                    if (probeSetCount > 0)
                    {
                        var sets = new ProbeSetIndex[probeSetCount];
                        for (int i = 0; i < probeSetCount; i++)
                        {
                            sets[i] = new ProbeSetIndex
                            {
                                m_Hash = reader.ReadBytes(16),
                                m_Offset = reader.ReadInt32(),
                                m_Size = reader.ReadInt32()
                            };
                        }
                        m_ProbeSets = sets;
                    }

                    // LightProbeData.m_Positions: Vector3f[] (12B each)
                    if (RemainingObjectBytes(reader) < 4) return;
                    int posCount = reader.ReadInt32();
                    reader.CheckArrayLength(posCount);
                    EnsureRemainingBytes(reader, checked(posCount * 12L));
                    if (posCount > 0)
                    {
                        var positions = new Vector3[posCount];
                        for (int i = 0; i < posCount; i++)
                        {
                            positions[i] = reader.ReadVector3();
                        }
                        m_Positions = positions;
                    }

                    // LightProbeData.m_NonTetrahedralizedProbeSetIndexMap: pair<Hash128 (16B), int (4B)>[] = 20B each
                    if (RemainingObjectBytes(reader) >= 4)
                    {
                        int nonTetCount = reader.ReadInt32();
                        reader.CheckArrayLength(nonTetCount);
                        EnsureRemainingBytes(reader, checked(nonTetCount * 20L));
                        if (nonTetCount > 0)
                        {
                            var entries = new NonTetrahedralizedProbeSetIndexEntry[nonTetCount];
                            for (int i = 0; i < nonTetCount; i++)
                            {
                                entries[i] = new NonTetrahedralizedProbeSetIndexEntry
                                {
                                    m_Hash = reader.ReadBytes(16),
                                    m_Index = reader.ReadInt32()
                                };
                            }
                            m_NonTetrahedralizedProbeSetIndexMap = entries;
                        }
                    }
                }

                // m_BakedCoefficients: SphericalHarmonicsL2[] (108B each)
                if (RemainingObjectBytes(reader) >= 4)
                {
                    int coeffCount = reader.ReadInt32();
                    reader.CheckArrayLength(coeffCount);
                    EnsureRemainingBytes(reader, checked(coeffCount * (long)SphericalHarmonicsL2.CoefficientCount * sizeof(float)));
                    if (coeffCount > 0)
                    {
                        var coeffs = new SphericalHarmonicsL2[coeffCount];
                        for (int i = 0; i < coeffCount; i++)
                        {
                            coeffs[i] = SphericalHarmonicsL2.ReadBinary(reader);
                        }
                        m_BakedCoefficients = coeffs;
                    }
                }

                // m_BakedLightOcclusion (Unity 5.6+)
                if (is5_6OrUp && RemainingObjectBytes(reader) >= 4)
                {
                    int occCount = reader.ReadInt32();
                    reader.CheckArrayLength(occCount);
                    if (occCount > 0)
                    {
                        EnsureRemainingBytes(reader, (long)occCount * 3 * sizeof(int));
                        var occlusions = new LightProbeOcclusion[occCount];
                        for (int i = 0; i < occCount; i++)
                        {
                            var occ = new LightProbeOcclusion();
                            int idxLen = reader.ReadInt32();
                            reader.CheckArrayLength(idxLen);
                            EnsureRemainingBytes(reader, checked(idxLen * 4L));
                            if (idxLen != occ.m_ProbeOcclusionLightIndex.Length)
                                occ.m_ProbeOcclusionLightIndex = new int[idxLen];
                            for (int j = 0; j < idxLen; j++)
                            {
                                occ.m_ProbeOcclusionLightIndex[j] = reader.ReadInt32();
                            }

                            int valLen = reader.ReadInt32();
                            reader.CheckArrayLength(valLen);
                            EnsureRemainingBytes(reader, checked(valLen * 4L));
                            if (valLen != occ.m_Occlusion.Length)
                                occ.m_Occlusion = new float[valLen];
                            for (int j = 0; j < valLen; j++)
                            {
                                occ.m_Occlusion[j] = reader.ReadSingle();
                            }

                            int chLen = reader.ReadInt32();
                            reader.CheckArrayLength(chLen);
                            EnsureRemainingBytes(reader, chLen);
                            if (chLen != occ.m_OcclusionMaskChannel.Length)
                                occ.m_OcclusionMaskChannel = new sbyte[chLen];
                            for (int j = 0; j < chLen; j++)
                            {
                                occ.m_OcclusionMaskChannel[j] = reader.ReadSByte();
                            }
                            reader.AlignStream();

                            occlusions[i] = occ;
                        }
                        m_BakedLightOcclusion = occlusions;
                    }
                }
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                IsTruncated = true;
                Logger.Warning($"LightProbes '{m_Name}' (PathID {m_PathID}): failed to read binary fields ({ex.GetType().Name}: {ex.Message}).");
            }
        }

        private static Vector3[] ReadVector3Array(IEnumerable seq)
        {
            var list = new List<Vector3>();
            foreach (var item in seq)
            {
                if (item is IDictionary vDict)
                {
                    TypeTreeHelper.TryExtractSingle(vDict, "x", out float x);
                    TypeTreeHelper.TryExtractSingle(vDict, "y", out float y);
                    TypeTreeHelper.TryExtractSingle(vDict, "z", out float z);
                    list.Add(new Vector3(x, y, z));
                }
            }
            return list.Count > 0 ? list.ToArray() : Array.Empty<Vector3>();
        }

        private static int[] ReadFixedIntArray(IDictionary dict, string key, int length)
        {
            var result = new int[length];
            if (dict.Contains(key) && dict[key] is IEnumerable seq && dict[key] is not string)
            {
                int i = 0;
                foreach (var item in seq)
                {
                    if (i >= length) break;
                    if (item is IConvertible convertible)
                    {
                        try { result[i] = Convert.ToInt32(convertible, CultureInfo.InvariantCulture); }
                        catch { }
                    }
                    i++;
                }
                return result;
            }

            for (int i = 0; i < length; i++)
            {
                string elemKey = string.Create(CultureInfo.InvariantCulture, $"{key}[{i}]");
                TypeTreeHelper.TryExtractInt32(dict, elemKey, out result[i]);
            }
            return result;
        }

        private static float[] ReadMatrix3x4(IDictionary dict, string key)
        {
            var matrix = new float[12];
            if (!dict.Contains(key))
            {
                return matrix;
            }

            if (dict[key] is IDictionary mDict)
            {
                int idx = 0;
                for (int r = 0; r < 3; r++)
                {
                    for (int c = 0; c < 4; c++)
                    {
                        string elemKey = string.Create(CultureInfo.InvariantCulture, $"e{r}{c}");
                        TypeTreeHelper.TryExtractSingle(mDict, elemKey, out matrix[idx++]);
                    }
                }
                return matrix;
            }

            if (dict[key] is IEnumerable seq && dict[key] is not string)
            {
                int i = 0;
                foreach (var item in seq)
                {
                    if (i >= 12) break;
                    if (item is IConvertible convertible)
                    {
                        try { matrix[i] = Convert.ToSingle(convertible, CultureInfo.InvariantCulture); }
                        catch { }
                    }
                    i++;
                }
            }
            return matrix;
        }

        private static byte[] ReadHash128Bytes(IDictionary dict, string key)
        {
            var hash = new byte[16];
            if (!dict.Contains(key))
            {
                return hash;
            }

            object? raw = dict[key];
            if (raw is byte[] rawBytes)
            {
                Array.Copy(rawBytes, hash, Math.Min(rawBytes.Length, 16));
                return hash;
            }

            if (raw is IDictionary hDict)
            {
                if (hDict.Contains("bytes") && hDict["bytes"] is IEnumerable byteSeq && hDict["bytes"] is not string)
                {
                    CopyEnumerableBytes(byteSeq, hash);
                    return hash;
                }

                for (int i = 0; i < 16; i++)
                {
                    string paddedKey = i < 10
                        ? string.Create(CultureInfo.InvariantCulture, $"bytes[ {i}]")
                        : string.Create(CultureInfo.InvariantCulture, $"bytes[{i}]");
                    string compactKey = string.Create(CultureInfo.InvariantCulture, $"bytes[{i}]");
                    object? bVal = hDict.Contains(paddedKey) ? hDict[paddedKey] : (hDict.Contains(compactKey) ? hDict[compactKey] : null);
                    if (bVal is IConvertible convertible)
                    {
                        try { hash[i] = Convert.ToByte(convertible, CultureInfo.InvariantCulture); }
                        catch { }
                    }
                }
                return hash;
            }

            if (raw is IEnumerable seq && raw is not string)
            {
                CopyEnumerableBytes(seq, hash);
            }

            return hash;
        }

        private static void CopyEnumerableBytes(IEnumerable seq, byte[] destination)
        {
            int i = 0;
            foreach (var item in seq)
            {
                if (i >= destination.Length) break;
                if (item is IConvertible convertible)
                {
                    try { destination[i] = Convert.ToByte(convertible, CultureInfo.InvariantCulture); }
                    catch { }
                }
                i++;
            }
        }

        private static int[] ReadIntArray(IEnumerable seq)
        {
            var list = new List<int>(4);
            foreach (var item in seq)
            {
                if (item is not IConvertible convertible) continue;
                try { list.Add(Convert.ToInt32(convertible, CultureInfo.InvariantCulture)); }
                catch { }
            }
            return list.ToArray();
        }

        private static float[] ReadFloatArray(IEnumerable seq)
        {
            var list = new List<float>(4);
            foreach (var item in seq)
            {
                if (item is not IConvertible convertible) continue;
                try { list.Add(Convert.ToSingle(convertible, CultureInfo.InvariantCulture)); }
                catch { }
            }
            return list.ToArray();
        }

        private static sbyte[] ReadSByteArray(IEnumerable seq)
        {
            var list = new List<sbyte>(4);
            foreach (var item in seq)
            {
                if (item is not IConvertible convertible) continue;
                try { list.Add(Convert.ToSByte(convertible, CultureInfo.InvariantCulture)); }
                catch { }
            }
            return list.ToArray();
        }

        private bool IsVersionAtLeast(int major, int minor)
        {
            if (version == null || version.Length == 0)
            {
                return false;
            }
            if (version[0] != major)
            {
                return version[0] > major;
            }
            return version.Length > 1 && version[1] >= minor;
        }

        private static void EnsureRemainingBytes(ObjectReader reader, long required)
        {
            long remaining = RemainingObjectBytes(reader);
            if (remaining < required)
            {
                throw new EndOfStreamException($"LightProbes requires {required} bytes, but only {remaining} remain.");
            }
        }

        private static long RemainingObjectBytes(ObjectReader reader)
        {
            long remainingInObject = (long)reader.byteSize - (reader.Position - reader.byteStart);
            long remainingInStream = reader.BaseStream.CanSeek
                ? reader.BaseStream.Length - reader.Position
                : remainingInObject;
            return Math.Min(remainingInObject, remainingInStream);
        }
    }
}
