#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;

namespace AssetStudio
{
    public sealed class LightProbeOcclusion
    {
        public int[] m_ProbeOcclusionLightIndex = new int[4];
        public float[] m_Occlusion = new float[4];
        public sbyte[] m_OcclusionMaskChannel = new sbyte[4];
    }

    public sealed class LightProbes : NamedObject
    {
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

            ReadBinaryFallback(reader);
        }

        private bool TryReadFromTypeTree(ObjectReader reader)
        {
            var typeTree = serializedType?.m_Type;
            if (typeTree?.m_Nodes == null || typeTree.m_Nodes.Count == 0)
            {
                return false;
            }

            var savedPosition = reader.Position;
            if (!TypeTreeHelper.TryReadType(typeTree, reader, out OrderedDictionary? dict, out _) || dict == null)
            {
                reader.Position = savedPosition;
                return false;
            }

            try
            {
                if (dict.Contains("m_Name") && dict["m_Name"] is string parsedName)
                {
                    m_Name = parsedName;
                }

                // Positions reside inside m_Data.m_Positions (Unity 5.0+) or top-level m_Positions
                IDictionary? dataDict = dict.Contains("m_Data") ? dict["m_Data"] as IDictionary : null;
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
                    var positions = new List<Vector3>();
                    foreach (var item in positionsSeq)
                    {
                        if (item is IDictionary vDict)
                        {
                            TypeTreeHelper.TryExtractSingle(vDict, "x", out float x);
                            TypeTreeHelper.TryExtractSingle(vDict, "y", out float y);
                            TypeTreeHelper.TryExtractSingle(vDict, "z", out float z);
                            positions.Add(new Vector3(x, y, z));
                        }
                    }
                    m_Positions = positions.Count > 0 ? positions.ToArray() : Array.Empty<Vector3>();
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

        private void ReadBinaryFallback(ObjectReader reader)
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
                    SkipCheckedBytes(reader, checked(tetCount * 80L));

                    // LightProbeData.m_Tetrahedralization.m_HullRays: Vector3f[] (12B each)
                    if (RemainingObjectBytes(reader) < 4) return;
                    int hullRayCount = reader.ReadInt32();
                    reader.CheckArrayLength(hullRayCount);
                    SkipCheckedBytes(reader, checked(hullRayCount * 12L));

                    // LightProbeData.m_ProbeSets: ProbeSetIndex[] (Hash128 16B + m_Offset 4B + m_Size 4B = 24B each)
                    if (RemainingObjectBytes(reader) < 4) return;
                    int probeSetCount = reader.ReadInt32();
                    reader.CheckArrayLength(probeSetCount);
                    SkipCheckedBytes(reader, checked(probeSetCount * 24L));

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
                        SkipCheckedBytes(reader, checked(nonTetCount * 20L));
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
                        var occlusions = new LightProbeOcclusion[occCount];
                        for (int i = 0; i < occCount; i++)
                        {
                            var occ = new LightProbeOcclusion();
                            int idxLen = reader.ReadInt32();
                            reader.CheckArrayLength(idxLen);
                            EnsureRemainingBytes(reader, checked(idxLen * 4L));
                            occ.m_ProbeOcclusionLightIndex = new int[idxLen];
                            for (int j = 0; j < idxLen; j++)
                            {
                                occ.m_ProbeOcclusionLightIndex[j] = reader.ReadInt32();
                            }

                            int valLen = reader.ReadInt32();
                            reader.CheckArrayLength(valLen);
                            EnsureRemainingBytes(reader, checked(valLen * 4L));
                            occ.m_Occlusion = new float[valLen];
                            for (int j = 0; j < valLen; j++)
                            {
                                occ.m_Occlusion[j] = reader.ReadSingle();
                            }

                            int chLen = reader.ReadInt32();
                            reader.CheckArrayLength(chLen);
                            EnsureRemainingBytes(reader, chLen);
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

        private static void SkipCheckedBytes(ObjectReader reader, long byteCount)
        {
            if (byteCount <= 0) return;
            EnsureRemainingBytes(reader, byteCount);
            reader.Position += byteCount;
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
