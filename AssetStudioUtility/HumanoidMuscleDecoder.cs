using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AssetStudio
{
    /// <summary>
    /// Shared Unity animation math & Humanoid MuscleClip decoder used by both
    /// <see cref="ModelConverter"/> (FBX/.anim export) and the 3D preview evaluator.
    /// </summary>
    public static class HumanoidMuscleDecoder
    {
        public const int MotionSlotOffset = 0;
        public const int RootSlotOffset = 7;
        public const int GoalSlotOffset = 14;
        public const int MuscleSlotOffset = 42;
        public const int ModernMuscleCount = 95;
        public const int LegacyMuscleCount = 92;

        public sealed class DecodedBoneTrack
        {
            public int AvatarNodeIndex { get; init; }
            public string BonePath { get; init; } = string.Empty;
            public List<ImportedKeyframe<Vector3>> Translations { get; } = new();
            public List<ImportedKeyframe<Quaternion>> Rotations { get; } = new();
        }

        public readonly struct HumanBodyBoneDef
        {
            public readonly int BodyIndex56;
            public readonly int BodyIndexLegacy; // -1 if bone did not exist before Unity 5.6 (UpperChest)
            public readonly int MuscleStart56;
            public readonly int[] DofAxes; // 0 = X (twist), 1 = Y (in-out/spread), 2 = Z (front-back/stretch)
            public readonly string UnityName;

            public HumanBodyBoneDef(int bodyIndex56, int bodyIndexLegacy, int muscleStart56, int[] dofAxes, string unityName)
            {
                BodyIndex56 = bodyIndex56;
                BodyIndexLegacy = bodyIndexLegacy;
                MuscleStart56 = muscleStart56;
                DofAxes = dofAxes;
                UnityName = unityName;
            }
        }

        // Exact Unity 5.6+ Human.m_HumanBoneIndex[0..24] and legacy < 5.6 [0..23] layout,
        // paired with exact Unity HumanTrait muscle offsets (0..54) and Mecanim DoF axes (Z=2, Y=1, X=0).
        public static readonly HumanBodyBoneDef[] BodyBoneDefs =
        {
            // Spine / Torso / Head (m0..m20)
            new(7,  7,  0,  new[] { 2, 1, 0 }, "Spine"),
            new(8,  8,  3,  new[] { 2, 1, 0 }, "Chest"),
            new(9,  -1, 6,  new[] { 2, 1, 0 }, "UpperChest"),
            new(10, 9,  9,  new[] { 2, 1, 0 }, "Neck"),
            new(11, 10, 12, new[] { 2, 1, 0 }, "Head"),
            new(22, 21, 15, new[] { 2, 1 },    "LeftEye"),
            new(23, 22, 17, new[] { 2, 1 },    "RightEye"),
            new(24, 23, 19, new[] { 2, 1 },    "Jaw"),

            // Left Leg (m21..m28)
            new(1,  1,  21, new[] { 2, 1, 0 }, "LeftUpperLeg"),
            new(3,  3,  24, new[] { 2, 0 },    "LeftLowerLeg"),
            new(5,  5,  26, new[] { 2, 1 },    "LeftFoot"),
            new(20, 19, 28, new[] { 2 },       "LeftToes"),

            // Right Leg (m29..m36)
            new(2,  2,  29, new[] { 2, 1, 0 }, "RightUpperLeg"),
            new(4,  4,  32, new[] { 2, 0 },    "RightLowerLeg"),
            new(6,  6,  34, new[] { 2, 1 },    "RightFoot"),
            new(21, 20, 36, new[] { 2 },       "RightToes"),

            // Left Arm (m37..m45)
            new(12, 11, 37, new[] { 2, 1 },    "LeftShoulder"),
            new(14, 13, 39, new[] { 2, 1, 0 }, "LeftUpperArm"),
            new(16, 15, 42, new[] { 2, 0 },    "LeftLowerArm"),
            new(18, 17, 44, new[] { 2, 1 },    "LeftHand"),

            // Right Arm (m46..m54)
            new(13, 12, 46, new[] { 2, 1 },    "RightShoulder"),
            new(15, 14, 48, new[] { 2, 1, 0 }, "RightUpperArm"),
            new(17, 16, 51, new[] { 2, 0 },    "RightLowerArm"),
            new(19, 18, 53, new[] { 2, 1 },    "RightHand"),
        };

        public static readonly string[] LeftHandBoneNames =
        {
            "Left Thumb Proximal", "Left Thumb Intermediate", "Left Thumb Distal",
            "Left Index Proximal", "Left Index Intermediate", "Left Index Distal",
            "Left Middle Proximal", "Left Middle Intermediate", "Left Middle Distal",
            "Left Ring Proximal", "Left Ring Intermediate", "Left Ring Distal",
            "Left Little Proximal", "Left Little Intermediate", "Left Little Distal",
        };

        public static readonly string[] RightHandBoneNames =
        {
            "Right Thumb Proximal", "Right Thumb Intermediate", "Right Thumb Distal",
            "Right Index Proximal", "Right Index Intermediate", "Right Index Distal",
            "Right Middle Proximal", "Right Middle Intermediate", "Right Middle Distal",
            "Right Ring Proximal", "Right Ring Intermediate", "Right Ring Distal",
            "Right Little Proximal", "Right Little Intermediate", "Right Little Distal",
        };

        private static readonly int[] FingerProximalDofAxes = { 2, 1 }; // Stretched (Z), Spread (Y)
        private static readonly int[] FingerHingeDofAxes = { 2 };       // Stretched (Z)

        /// <summary>
        /// Pre-indexed cubic Hermite evaluator for a Unity <see cref="StreamedClip"/>.
        /// Strictly skips sentinel frames 0 (-3.4e38) and Count-1 (+Infinity).
        /// </summary>
        public sealed class StreamedCurveEvaluator
        {
            public readonly struct Key
            {
                public readonly float Time;
                public readonly float Value;
                public readonly float C0;
                public readonly float C1;
                public readonly float C2;
                public readonly float C3;
                public readonly bool IsStepped;

                public Key(float time, float c0, float c1, float c2, float c3)
                {
                    Time = time;
                    Value = c3;
                    C0 = c0;
                    C1 = c1;
                    C2 = c2;
                    C3 = c3;
                    IsStepped = c0 == 0f && c1 == 0f && c2 == 0f;
                }

                public Key(float time, StreamedClip.StreamedCurveKey raw)
                {
                    Time = time;
                    Value = raw.value;
                    var cf = raw.coeff;
                    if (cf != null && cf.Length >= 4)
                    {
                        C0 = cf[0];
                        C1 = cf[1];
                        C2 = cf[2];
                        C3 = cf[3];
                        IsStepped = C0 == 0f && C1 == 0f && C2 == 0f;
                    }
                    else
                    {
                        C0 = 0f;
                        C1 = 0f;
                        C2 = 0f;
                        C3 = raw.value;
                        IsStepped = true;
                    }
                }

                public float Evaluate(float dt)
                {
                    if (IsStepped || dt <= 0f)
                    {
                        return C3;
                    }
                    float v = ((C0 * dt + C1) * dt + C2) * dt + C3;
                    return float.IsFinite(v) ? v : C3;
                }
            }

            public sealed class SingleCurveEvaluator
            {
                private readonly Key[] _keys;
                private readonly float _defaultValue;
                private int _lastSeg;

                public SingleCurveEvaluator(Key[] keys, float defaultValue = 0f)
                {
                    _keys = keys ?? Array.Empty<Key>();
                    _defaultValue = defaultValue;
                }

                public int KeyCount => _keys.Length;
                public float EndTime => _keys.Length > 0 ? _keys[^1].Time : 0f;
                public long EstimatedBytes => 32L + (long)_keys.Length * Unsafe.SizeOf<Key>();

                public float Evaluate(float time)
                {
                    var keys = _keys;
                    if (keys.Length == 0)
                    {
                        return _defaultValue;
                    }

                    if (keys.Length == 1 || time <= keys[0].Time)
                    {
                        return keys[0].Value;
                    }

                    if (time >= keys[^1].Time)
                    {
                        return keys[^1].Value;
                    }

                    int hint = _lastSeg;
                    int seg = FindSegmentWithHint(keys.AsSpan(), time, ref hint);
                    _lastSeg = seg;
                    var k0 = keys[seg];
                    return k0.Evaluate(time - k0.Time);
                }

                public float Evaluate(float time, ref int segmentHint)
                {
                    var keys = _keys;
                    if (keys.Length == 0)
                    {
                        return _defaultValue;
                    }

                    if (keys.Length == 1 || time <= keys[0].Time)
                    {
                        segmentHint = 0;
                        return keys[0].Value;
                    }

                    if (time >= keys[^1].Time)
                    {
                        segmentHint = keys.Length - 2;
                        return keys[^1].Value;
                    }

                    int seg = FindSegmentWithHint(keys.AsSpan(), time, ref segmentHint);
                    var k0 = keys[seg];
                    return k0.Evaluate(time - k0.Time);
                }
            }

            private sealed class CurveEntry
            {
                public readonly List<Key> Keys = new();
                public int LastSeg;
            }

            private readonly Dictionary<int, CurveEntry> _curves = new();
            private readonly List<float> _interiorTimes = new();

            public IReadOnlyList<float> InteriorTimes => _interiorTimes;
            public bool HasAnyKeys => _curves.Count > 0;
            public int CurveCount => _curves.Count;

            public StreamedCurveEvaluator(StreamedClip? streamedClip, Func<int, bool>? curveIndexFilter = null)
            {
                var data = streamedClip?.data;
                if (data == null || data.Length < 6)
                {
                    return;
                }

                int len = data.Length;
                int pos = 0;
                int frameIndex = 0;

                // Direct zero-copy decode over StreamedClip.data (uint[]).
                // Layout per frame: [float time, int numKeys, numKeys * (int curveIndex, float c0, float c1, float c2, float c3)].
                // Strictly skips sentinel frame 0 (-3.4e38) and final sentinel frame (+Infinity, ending at len).
                while (pos < len)
                {
                    if (len - pos < 2)
                    {
                        _curves.Clear();
                        _interiorTimes.Clear();
                        return;
                    }

                    float frameTime = BitConverter.UInt32BitsToSingle(data[pos]);
                    int numKeys = unchecked((int)data[pos + 1]);
                    if (numKeys < 0)
                    {
                        _curves.Clear();
                        _interiorTimes.Clear();
                        return;
                    }

                    long nextPosLong = (long)pos + 2L + (long)numKeys * 5L;
                    if (nextPosLong > len)
                    {
                        _curves.Clear();
                        _interiorTimes.Clear();
                        return;
                    }

                    int nextPos = (int)nextPosLong;
                    bool isFirstFrame = frameIndex == 0;
                    bool isLastFrame = nextPos == len;
                    frameIndex++;

                    if (!isFirstFrame && !isLastFrame
                        && float.IsFinite(frameTime) && frameTime >= -1e6f && frameTime <= 1e6f)
                    {
                        float t = frameTime < 0f ? 0f : frameTime;
                        if (_interiorTimes.Count == 0 || Math.Abs(t - _interiorTimes[^1]) > 1e-6f)
                        {
                            _interiorTimes.Add(t);
                        }

                        int keyPos = pos + 2;
                        for (int k = 0; k < numKeys; k++, keyPos += 5)
                        {
                            int curveIndex = unchecked((int)data[keyPos]);
                            if (curveIndexFilter != null && !curveIndexFilter(curveIndex))
                            {
                                continue;
                            }

                            float c3 = BitConverter.UInt32BitsToSingle(data[keyPos + 4]);
                            if (!float.IsFinite(c3))
                            {
                                continue;
                            }

                            float c0 = BitConverter.UInt32BitsToSingle(data[keyPos + 1]);
                            float c1 = BitConverter.UInt32BitsToSingle(data[keyPos + 2]);
                            float c2 = BitConverter.UInt32BitsToSingle(data[keyPos + 3]);

                            if (!_curves.TryGetValue(curveIndex, out var curveEntry))
                            {
                                curveEntry = new CurveEntry();
                                _curves[curveIndex] = curveEntry;
                            }

                            var list = curveEntry.Keys;
                            var entry = new Key(t, c0, c1, c2, c3);
                            if (list.Count > 0 && Math.Abs(list[^1].Time - t) <= 1e-6f)
                            {
                                list[^1] = entry;
                            }
                            else
                            {
                                list.Add(entry);
                            }
                        }
                    }

                    pos = nextPos;
                }
            }

            public StreamedCurveEvaluator(List<StreamedClip.StreamedFrame>? frames)
            {
                if (frames == null || frames.Count < 3)
                {
                    return;
                }

                // Frame 0 is sentinel (-3.4e38) and Frame Count-1 is sentinel (+Infinity)
                for (int fi = 1; fi < frames.Count - 1; fi++)
                {
                    var fr = frames[fi];
                    if (fr == null || !float.IsFinite(fr.time) || fr.time < -1e6f || fr.time > 1e6f)
                    {
                        continue;
                    }

                    float t = fr.time < 0f ? 0f : fr.time;
                    if (_interiorTimes.Count == 0 || Math.Abs(t - _interiorTimes[^1]) > 1e-6f)
                    {
                        _interiorTimes.Add(t);
                    }

                    var keyList = fr.keyList;
                    if (keyList == null || keyList.Length == 0)
                    {
                        continue;
                    }

                    for (int k = 0; k < keyList.Length; k++)
                    {
                        var rk = keyList[k];
                        if (rk == null || !float.IsFinite(rk.value))
                        {
                            continue;
                        }

                        if (!_curves.TryGetValue(rk.index, out var curveEntry))
                        {
                            curveEntry = new CurveEntry();
                            _curves[rk.index] = curveEntry;
                        }

                        var list = curveEntry.Keys;
                        var entry = new Key(t, rk);
                        if (list.Count > 0 && Math.Abs(list[^1].Time - t) <= 1e-6f)
                        {
                            list[^1] = entry;
                        }
                        else
                        {
                            list.Add(entry);
                        }
                    }
                }
            }

            public bool TryGetCurveKeys(int curveIndex, out List<Key> keys)
            {
                if (_curves.TryGetValue(curveIndex, out var entry))
                {
                    keys = entry.Keys;
                    return true;
                }

                keys = null!;
                return false;
            }

            public bool HasCurve(int curveIndex) => _curves.ContainsKey(curveIndex);

            public bool TryEvaluate(int curveIndex, float time, out float value, out bool isStepped)
            {
                if (!_curves.TryGetValue(curveIndex, out var entry) || entry.Keys.Count == 0)
                {
                    value = 0f;
                    isStepped = false;
                    return false;
                }

                var keys = entry.Keys;
                if (keys.Count == 1 || time <= keys[0].Time)
                {
                    value = keys[0].Value;
                    isStepped = keys[0].IsStepped;
                    return true;
                }

                if (time >= keys[^1].Time)
                {
                    value = keys[^1].Value;
                    isStepped = keys[^1].IsStepped;
                    return true;
                }

                int hint = entry.LastSeg;
                int seg = FindSegmentWithHint(CollectionsMarshal.AsSpan(keys), time, ref hint);
                entry.LastSeg = seg;
                var k0 = keys[seg];
                isStepped = k0.IsStepped;
                value = k0.Evaluate(time - k0.Time);
                return true;
            }

            public bool TryEvaluate(int curveIndex, float time, ref int segmentHint, out float value, out bool isStepped)
            {
                if (!_curves.TryGetValue(curveIndex, out var entry) || entry.Keys.Count == 0)
                {
                    value = 0f;
                    isStepped = false;
                    return false;
                }

                var keys = entry.Keys;
                if (keys.Count == 1 || time <= keys[0].Time)
                {
                    segmentHint = 0;
                    value = keys[0].Value;
                    isStepped = keys[0].IsStepped;
                    return true;
                }

                if (time >= keys[^1].Time)
                {
                    segmentHint = keys.Count - 2;
                    value = keys[^1].Value;
                    isStepped = keys[^1].IsStepped;
                    return true;
                }

                int seg = FindSegmentWithHint(CollectionsMarshal.AsSpan(keys), time, ref segmentHint);
                var k0 = keys[seg];
                isStepped = k0.IsStepped;
                value = k0.Evaluate(time - k0.Time);
                return true;
            }

            public float EvaluateOrDefault(int curveIndex, float time, float defaultValue = 0f)
            {
                return TryEvaluate(curveIndex, time, out var v, out _) ? v : defaultValue;
            }

            public float EvaluateOrDefault(int curveIndex, float time, ref int segmentHint, float defaultValue = 0f)
            {
                return TryEvaluate(curveIndex, time, ref segmentHint, out var v, out _) ? v : defaultValue;
            }

            /// <summary>
            /// Creates a standalone single-curve evaluator backed ONLY by a compact copy of this curve's keys,
            /// retaining zero reference to this <see cref="StreamedCurveEvaluator"/> or any other curves.
            /// </summary>
            public Func<float, float>? CreateSingleCurveEvaluator(int curveIndex, float defaultValue = 0f)
            {
                if (!_curves.TryGetValue(curveIndex, out var entry) || entry.Keys.Count == 0)
                {
                    return null;
                }

                return new SingleCurveEvaluator(entry.Keys.ToArray(), defaultValue).Evaluate;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static int FindSegmentWithHint(ReadOnlySpan<Key> keys, float time, ref int hint)
            {
                int maxSeg = keys.Length - 2;
                int h = Math.Clamp(hint, 0, maxSeg);
                if (keys[h].Time <= time)
                {
                    if (time < keys[h + 1].Time)
                    {
                        hint = h;
                        return h;
                    }

                    if (h < maxSeg && keys[h + 1].Time <= time && time < keys[h + 2].Time)
                    {
                        hint = h + 1;
                        return h + 1;
                    }
                }
                else if (h > 0 && keys[h - 1].Time <= time && time < keys[h].Time)
                {
                    hint = h - 1;
                    return h - 1;
                }

                int seg = FindSegment(keys, time);
                hint = seg;
                return seg;
            }

            private static int FindSegment(ReadOnlySpan<Key> keys, float time)
            {
                int lo = 0;
                int hi = keys.Length - 2;
                while (lo <= hi)
                {
                    int mid = (lo + hi) >>> 1;
                    if (keys[mid + 1].Time <= time)
                    {
                        lo = mid + 1;
                    }
                    else if (keys[mid].Time > time)
                    {
                        hi = mid - 1;
                    }
                    else
                    {
                        return mid;
                    }
                }
                return Math.Clamp(lo, 0, keys.Length - 2);
            }
        }

        /// <summary>
        /// Converts Unity Euler angles (degrees) into a Unity left-handed quaternion,
        /// respecting Unity's <c>RotationOrder</c> enum (default 4 = OrderZXY: qY * qX * qZ).
        /// </summary>
        public static Quaternion UnityEulerDegreesToQuaternion(float exDeg, float eyDeg, float ezDeg, int rotationOrder = 4)
        {
            const float deg2rad = (float)(Math.PI / 180.0);
            float hx = exDeg * deg2rad * 0.5f;
            float hy = eyDeg * deg2rad * 0.5f;
            float hz = ezDeg * deg2rad * 0.5f;

            var qx = new Quaternion(MathF.Sin(hx), 0f, 0f, MathF.Cos(hx));
            var qy = new Quaternion(0f, MathF.Sin(hy), 0f, MathF.Cos(hy));
            var qz = new Quaternion(0f, 0f, MathF.Sin(hz), MathF.Cos(hz));

            // Unity RotationOrder: 0=XYZ (qZ*qY*qX), 1=XZY (qY*qZ*qX), 2=YZX (qX*qZ*qY),
            // 3=YXZ (qZ*qX*qY), 4=ZXY (qY*qX*qZ - Unity default), 5=ZYX (qX*qY*qZ).
            Quaternion q = rotationOrder switch
            {
                0 => MultiplyQuat(MultiplyQuat(qz, qy), qx),
                1 => MultiplyQuat(MultiplyQuat(qy, qz), qx),
                2 => MultiplyQuat(MultiplyQuat(qx, qz), qy),
                3 => MultiplyQuat(MultiplyQuat(qz, qx), qy),
                5 => MultiplyQuat(MultiplyQuat(qx, qy), qz),
                _ => MultiplyQuat(MultiplyQuat(qy, qx), qz),
            };
            return NormalizeQuat(q);
        }

        /// <summary>
        /// Converts FBX right-handed eEulerXYZ (degrees, Rz * Ry * Rx) back to a Unity left-handed quaternion.
        /// Exact inverse of ModelConverter's LH-&gt;RH reflection + QuaternionToEuler.
        /// </summary>
        public static Quaternion FbxEulerXYZDegreesToUnityQuaternion(Vector3 fbxEulerDeg)
        {
            const float deg2rad = (float)(Math.PI / 180.0);
            float hx = fbxEulerDeg.X * deg2rad * 0.5f;
            float hy = fbxEulerDeg.Y * deg2rad * 0.5f;
            float hz = fbxEulerDeg.Z * deg2rad * 0.5f;

            var qx = new Quaternion(MathF.Sin(hx), 0f, 0f, MathF.Cos(hx));
            var qy = new Quaternion(0f, MathF.Sin(hy), 0f, MathF.Cos(hy));
            var qz = new Quaternion(0f, 0f, MathF.Sin(hz), MathF.Cos(hz));

            // FBX eEulerXYZ: column-vector R = Rz * Ry * Rx -> Hamilton quaternion qF = qz * qy * qx
            var qF = NormalizeQuat(MultiplyQuat(MultiplyQuat(qz, qy), qx));
            // Reflect RH -> Unity LH: (qF.X, -qF.Y, -qF.Z, qF.W)
            return NormalizeQuat(new Quaternion(qF.X, -qF.Y, -qF.Z, qF.W));
        }

        /// <summary>
        /// Computes the signed Mecanim muscle rotation angle (radians) for a single DoF axis,
        /// handling asymmetric min/max limits and mirror limit signs safely without NaN.
        /// </summary>
        public static float ComputeMuscleAxisAngleRad(
            float muscleValue,
            float limitMinRad,
            float limitMaxRad,
            float limitSign)
        {
            float v = float.IsFinite(muscleValue) ? muscleValue : 0f;
            float minVal = float.IsFinite(limitMinRad) ? limitMinRad : 0f;
            float maxVal = float.IsFinite(limitMaxRad) ? limitMaxRad : 0f;
            float sgnVal = float.IsFinite(limitSign) ? limitSign : 1f;
            float angle = (v >= 0f ? v * maxVal : -v * minVal) * sgnVal;
            return float.IsFinite(angle) ? angle : 0f;
        }

        /// <summary>
        /// Computes the local Mecanim muscle quaternion in Unity ZYX DoF order:
        /// <c>qMuscle = qZ * qY * qX</c>, followed by <c>qLocal = preQ * qMuscle * Conjugate(postQ)</c>.
        /// </summary>
        public static Quaternion ComputeMecanimMuscleLocalRotation(
            Quaternion preQ,
            Quaternion postQ,
            float thetaXRad,
            float thetaYRad,
            float thetaZRad)
        {
            float tx = float.IsFinite(thetaXRad) ? thetaXRad : 0f;
            float ty = float.IsFinite(thetaYRad) ? thetaYRad : 0f;
            float tz = float.IsFinite(thetaZRad) ? thetaZRad : 0f;

            float hx = tx * 0.5f;
            float hy = ty * 0.5f;
            float hz = tz * 0.5f;

            var qx = new Quaternion(MathF.Sin(hx), 0f, 0f, MathF.Cos(hx));
            var qy = new Quaternion(0f, MathF.Sin(hy), 0f, MathF.Cos(hy));
            var qz = new Quaternion(0f, 0f, MathF.Sin(hz), MathF.Cos(hz));

            // Unity Mecanim Limit::ToQuat / ZYX2Q: qZ * qY * qX
            var qMuscle = MultiplyQuat(MultiplyQuat(qz, qy), qx);
            var preNorm = NormalizeQuat(preQ);
            var postInv = ConjugateQuat(NormalizeQuat(postQ));
            return NormalizeQuat(MultiplyQuat(MultiplyQuat(preNorm, qMuscle), postInv));
        }

        /// <summary>
        /// Exact inverse of Unity Mecanim's <c>qMuscle = qZ(z) * qY(y) * qX(x)</c> composition.
        /// Returns <c>(thetaXRad, thetaYRad, thetaZRad)</c> with gimbal-lock protection and finite output.
        /// </summary>
        public static Vector3 DecomposeMecanimZYXAngles(Quaternion qMuscle)
        {
            var q = NormalizeQuat(qMuscle);
            float x = q.X, y = q.Y, z = q.Z, w = q.W;

            // Matrix of q = Rz(tz) * Ry(ty) * Rx(tx): m20 = -sin(ty) = 2*(x*z - w*y)
            float sinY = Math.Clamp(2f * (w * y - x * z), -1f, 1f);
            float thetaX, thetaY, thetaZ;

            if (MathF.Abs(sinY) < 0.999999f)
            {
                thetaY = MathF.Asin(sinY);
                float m21 = 2f * (y * z + w * x);
                float m22 = 1f - 2f * (x * x + y * y);
                float m10 = 2f * (x * y + w * z);
                float m00 = 1f - 2f * (y * y + z * z);
                thetaX = MathF.Atan2(m21, m22);
                thetaZ = MathF.Atan2(m10, m00);
            }
            else
            {
                thetaY = MathF.CopySign(MathF.PI * 0.5f, sinY);
                thetaX = 0f;
                float m01 = 2f * (x * y - w * z);
                float m11 = 1f - 2f * (x * x + z * z);
                thetaZ = MathF.Atan2(-m01, m11);
            }

            return new Vector3(
                float.IsFinite(thetaX) ? thetaX : 0f,
                float.IsFinite(thetaY) ? thetaY : 0f,
                float.IsFinite(thetaZ) ? thetaZ : 0f);
        }

        /// <summary>
        /// Computes the local-frame residual twist quaternion <c>postQ * qX(residualTwistRad) * Conjugate(postQ)</c>
        /// such that <c>qParentSplit * qResidual == qParentFull</c> identically regardless of parent swing or PreQ/PostQ.
        /// </summary>
        public static Quaternion ComputeResidualTwistQuaternion(Quaternion postQ, float residualTwistRad)
        {
            if (!float.IsFinite(residualTwistRad) || MathF.Abs(residualTwistRad) <= 1e-7f)
            {
                return new Quaternion(0f, 0f, 0f, 1f);
            }

            var postNorm = NormalizeQuat(postQ);
            float h = residualTwistRad * 0.5f;
            var qTwist = new Quaternion(MathF.Sin(h), 0f, 0f, MathF.Cos(h));
            return NormalizeQuat(MultiplyQuat(MultiplyQuat(postNorm, qTwist), ConjugateQuat(postNorm)));
        }

        /// <summary>
        /// Resolves the effective Human scale for an Avatar, falling back to HumanDescription.m_GlobalScale
        /// and RootX scale when Human.m_Scale is unset or non-finite.
        /// </summary>
        public static float ResolveHumanScale(Avatar? avatar)
        {
            var human = avatar?.m_Avatar?.m_Human;
            if (human != null && human.m_Scale > 1e-5f && float.IsFinite(human.m_Scale))
            {
                return human.m_Scale;
            }
            var desc = avatar?.m_HumanDescription;
            if (desc != null && desc.m_GlobalScale > 1e-5f && float.IsFinite(desc.m_GlobalScale))
            {
                return desc.m_GlobalScale;
            }
            if (human?.m_RootX != null && human.m_RootX.s.Y > 1e-5f && float.IsFinite(human.m_RootX.s.Y))
            {
                return human.m_RootX.s.Y;
            }
            return 1f;
        }

        /// <summary>
        /// Normalizes all quaternion keyframes and flips hemispheres as needed to enforce shortest-arc continuity.
        /// </summary>
        public static void EnsureShortestArcContinuity(List<ImportedKeyframe<Quaternion>>? rotations)
        {
            if (rotations == null || rotations.Count == 0)
            {
                return;
            }

            var prev = NormalizeQuat(rotations[0].value);
            rotations[0].value = prev;

            for (int i = 1; i < rotations.Count; i++)
            {
                var cur = NormalizeQuat(rotations[i].value);
                float dot = prev.X * cur.X + prev.Y * cur.Y + prev.Z * cur.Z + prev.W * cur.W;
                if (dot < 0f)
                {
                    cur = new Quaternion(-cur.X, -cur.Y, -cur.Z, -cur.W);
                }
                rotations[i].value = cur;
                prev = cur;
            }
        }

        /// <summary>
        /// Continuous Euler unwrapper (EulerFilter) for FBX eEulerXYZ rotation tracks.
        /// For each frame k &gt; 0, evaluates both direct branch <c>e1</c> and exact gimbal-dual
        /// branch <c>e2 = (rx + 180, 180 - ry, rz + 180)</c>, unwrapping each axis by multiples of
        /// 360 degrees closest to the previous keyframe and picking the branch minimizing ||e - prev||^2.
        /// Eliminates all 180-degree gimbal branch flips and 360-degree wrap limb spins.
        /// </summary>
        public static void UnwrapEulerKeyframes(List<ImportedKeyframe<Vector3>>? rotations)
        {
            if (rotations == null || rotations.Count < 2)
            {
                return;
            }

            var prev = rotations[0].value;
            if (!IsFiniteVec(prev))
            {
                prev = Vector3.Zero;
                rotations[0].value = prev;
            }

            for (int i = 1; i < rotations.Count; i++)
            {
                var cur = rotations[i].value;
                if (!IsFiniteVec(cur))
                {
                    rotations[i].value = prev;
                    continue;
                }

                // Branch 1: direct wrap
                float x1 = UnwrapAngleDeg(cur.X, prev.X);
                float y1 = UnwrapAngleDeg(cur.Y, prev.Y);
                float z1 = UnwrapAngleDeg(cur.Z, prev.Z);
                float dx1 = x1 - prev.X, dy1 = y1 - prev.Y, dz1 = z1 - prev.Z;
                float dist1 = dx1 * dx1 + dy1 * dy1 + dz1 * dz1;

                // Branch 2: exact eEulerXYZ dual (Rx(x+180) * Ry(180-y) * Rz(z+180) == Rx(x)*Ry(y)*Rz(z))
                float x2 = UnwrapAngleDeg(cur.X + 180f, prev.X);
                float y2 = UnwrapAngleDeg(180f - cur.Y, prev.Y);
                float z2 = UnwrapAngleDeg(cur.Z + 180f, prev.Z);
                float dx2 = x2 - prev.X, dy2 = y2 - prev.Y, dz2 = z2 - prev.Z;
                float dist2 = dx2 * dx2 + dy2 * dy2 + dz2 * dz2;

                var best = dist2 < dist1 ? new Vector3(x2, y2, z2) : new Vector3(x1, y1, z1);
                rotations[i].value = best;
                prev = best;
            }
        }

        private static float UnwrapAngleDeg(float angle, float reference)
        {
            float delta = angle - reference;
            delta -= 360f * MathF.Round(delta / 360f);
            return reference + delta;
        }

        /// <summary>
        /// Decodes a Unity Humanoid <see cref="AnimationClip"/> against an <see cref="Avatar"/> into
        /// Unity left-handed local bone tracks (Pelvis Translation+Rotation and all animated body &amp; finger bone Rotations).
        /// </summary>
        public static List<DecodedBoneTrack> DecodeHumanoidClip(AnimationClip animationClip, Avatar avatar)
            => DecodeHumanoidClip(animationClip, avatar, out _);

        internal static List<DecodedBoneTrack> DecodeHumanoidClip(
            AnimationClip animationClip,
            Avatar avatar,
            out StreamedCurveEvaluator? parsedStreamedEval)
        {
            parsedStreamedEval = null;
            var result = new List<DecodedBoneTrack>();
            if (animationClip == null || avatar?.m_Avatar == null)
            {
                return result;
            }

            var avConst = avatar.m_Avatar;
            var human = avConst.m_Human;
            var avSkel = avConst.m_AvatarSkeleton;
            var hSkel = human?.m_Skeleton;
            var hIdxArr = avConst.m_HumanSkeletonIndexArray;
            var muscleClip = animationClip.m_MuscleClip;
            var innerClip = muscleClip?.m_Clip;
            var indexArray = muscleClip?.m_IndexArray;

            if (human == null
                || avSkel?.m_Node == null || avSkel.m_ID == null
                || hSkel?.m_Node == null || hSkel.m_AxesArray == null
                || human.m_HumanBoneIndex == null || human.m_HumanBoneIndex.Length == 0
                || hIdxArr == null || hIdxArr.Length == 0
                || muscleClip == null || innerClip == null
                || indexArray == null || indexArray.Length <= RootSlotOffset)
            {
                return result;
            }

            // Determine clip muscle layout (95 muscles in Unity 5.6+, 92 muscles in legacy Unity < 5.6 without UpperChest)
            bool isLegacyClip92 = IsLegacy92MuscleClip(animationClip, indexArray.Length);
            bool isLegacyAvatar24 = human.m_HumanBoneIndex.Length < 25;

            var streamedClip = innerClip.m_StreamedClip;
            var denseClip = innerClip.m_DenseClip;
            var constantClip = innerClip.m_ConstantClip;
            uint streamCount = streamedClip?.curveCount ?? 0;
            uint denseCount = denseClip?.m_CurveCount ?? 0;

            StreamedCurveEvaluator? streamedEval = null;
            if (streamedClip != null && streamCount > 0 && streamedClip.data != null && streamedClip.data.Length > 0)
            {
                int maxNeededCurve = -1;
                for (int slot = 0; slot < indexArray.Length; slot++)
                {
                    int cIdx = indexArray[slot];
                    if (cIdx >= 0 && (uint)cIdx < streamCount && cIdx > maxNeededCurve)
                    {
                        maxNeededCurve = cIdx;
                    }
                }

                bool[]? neededMask = null;
                HashSet<int>? neededSet = null;
                if (maxNeededCurve >= 0)
                {
                    if (maxNeededCurve < 65_536)
                    {
                        neededMask = new bool[maxNeededCurve + 1];
                        for (int slot = 0; slot < indexArray.Length; slot++)
                        {
                            int cIdx = indexArray[slot];
                            if (cIdx >= 0 && cIdx <= maxNeededCurve)
                            {
                                neededMask[cIdx] = true;
                            }
                        }
                    }
                    else
                    {
                        neededSet = new HashSet<int>();
                        for (int slot = 0; slot < indexArray.Length; slot++)
                        {
                            int cIdx = indexArray[slot];
                            if (cIdx >= 0 && (uint)cIdx < streamCount)
                            {
                                neededSet.Add(cIdx);
                            }
                        }
                    }
                }

                Func<int, bool> curveFilter = neededMask != null
                    ? idx => (uint)idx < (uint)neededMask.Length && neededMask[idx]
                    : (neededSet != null
                        ? neededSet.Contains
                        : static _ => false);

                streamedEval = new StreamedCurveEvaluator(streamedClip, curveFilter);
                parsedStreamedEval = streamedEval;
            }

            bool hasDense = denseClip != null && denseClip.m_FrameCount > 0 && denseCount > 0 && denseClip.m_SampleArray != null && denseClip.m_SampleArray.Length > 0;
            float clipSampleRate = animationClip.m_SampleRate > 0f && float.IsFinite(animationClip.m_SampleRate)
                ? animationClip.m_SampleRate
                : 30f;
            float denseSampleRate = hasDense && denseClip!.m_SampleRate > 0f && float.IsFinite(denseClip.m_SampleRate)
                ? denseClip.m_SampleRate
                : clipSampleRate;

            // Build sorted, finite sample timestamps covering the clip cleanly
            var sampleTimes = BuildSampleTimestamps(muscleClip, denseClip, hasDense, denseSampleRate, clipSampleRate, streamedEval);
            if (sampleTimes.Length == 0)
            {
                return result;
            }

            bool IsSlotAnimated(int slot)
            {
                if (slot < 0 || slot >= indexArray.Length)
                {
                    return false;
                }
                int curveIdx = indexArray[slot];
                if (curveIdx < 0)
                {
                    return false;
                }
                if (curveIdx < streamCount)
                {
                    return streamedEval != null && streamedEval.HasCurve(curveIdx);
                }
                if (curveIdx < streamCount + denseCount)
                {
                    return hasDense;
                }
                int constIdx = (int)(curveIdx - (streamCount + denseCount));
                return constantClip?.data != null && constIdx >= 0 && constIdx < constantClip.data.Length;
            }

            float EvalSlot(int slot, float time)
            {
                if (slot < 0 || slot >= indexArray.Length)
                {
                    return 0f;
                }
                int curveIdx = indexArray[slot];
                if (curveIdx < 0)
                {
                    return 0f;
                }

                if (curveIdx < streamCount)
                {
                    return streamedEval != null ? streamedEval.EvaluateOrDefault(curveIdx, time, 0f) : 0f;
                }

                if (curveIdx < streamCount + denseCount)
                {
                    if (!hasDense)
                    {
                        return 0f;
                    }
                    int denseIdx = (int)(curveIdx - streamCount);
                    float fPos = (time - denseClip!.m_BeginTime) * denseSampleRate;
                    if (!float.IsFinite(fPos))
                    {
                        fPos = 0f;
                    }
                    fPos = Math.Clamp(fPos, 0f, Math.Max(0, denseClip.m_FrameCount - 1));
                    int f0 = (int)MathF.Floor(fPos);
                    int f1 = Math.Min(f0 + 1, denseClip.m_FrameCount - 1);
                    float frac = fPos - f0;
                    int off0 = f0 * (int)denseCount + denseIdx;
                    int off1 = f1 * (int)denseCount + denseIdx;
                    var samples = denseClip.m_SampleArray;
                    if (samples == null || (uint)off0 >= (uint)samples.Length)
                    {
                        return 0f;
                    }
                    float v0 = samples[off0];
                    if (f0 == f1 || (uint)off1 >= (uint)samples.Length)
                    {
                        return float.IsFinite(v0) ? v0 : 0f;
                    }
                    float v1 = samples[off1];
                    float interp = v0 + (v1 - v0) * frac;
                    return float.IsFinite(interp) ? interp : (float.IsFinite(v0) ? v0 : 0f);
                }

                int constIdx = (int)(curveIdx - (streamCount + denseCount));
                if (constantClip?.data != null && (uint)constIdx < (uint)constantClip.data.Length)
                {
                    float v = constantClip.data[constIdx];
                    return float.IsFinite(v) ? v : 0f;
                }
                return 0f;
            }

            // Collect active bone bindings (body + 30 fingers)
            var activeBones = new List<ActiveBoneBinding>();
            var visitedAvNodes = new HashSet<int>();
            var activeIndexByAvNode = new Dictionary<int, int>();

            int pelvisHSkel = human.m_HumanBoneIndex[0];
            int pelvisAvNode = (pelvisHSkel >= 0 && pelvisHSkel < hIdxArr.Length) ? hIdxArr[pelvisHSkel] : -1;
            if (pelvisAvNode >= 0)
            {
                visitedAvNodes.Add(pelvisAvNode);
            }

            var avPose = avConst.m_AvatarSkeletonPose?.m_X ?? avConst.m_DefaultPose?.m_X;
            var defPose = avConst.m_DefaultPose?.m_X ?? avConst.m_AvatarSkeletonPose?.m_X;
            var hPose = human.m_SkeletonPose?.m_X;

            // Track all human-mapped avatar node indices so twist-bone lookup knows which intermediate nodes are unmapped.
            var humanMappedAvNodes = new HashSet<int>();
            for (int i = 0; i < human.m_HumanBoneIndex.Length; i++)
            {
                int hs = human.m_HumanBoneIndex[i];
                if (hs >= 0 && hs < hIdxArr.Length && hIdxArr[hs] >= 0)
                {
                    humanMappedAvNodes.Add(hIdxArr[hs]);
                }
            }

            void TryAddBone(int hSkelIdx, int muscleStart56, int[] dofAxes, float twistCarryFraction, int twistChildHSkelIdx)
            {
                if (hSkelIdx < 0 || hSkelIdx >= hSkel.m_Node.Length || hSkelIdx >= hIdxArr.Length)
                {
                    return;
                }
                int avNode = hIdxArr[hSkelIdx];
                if (avNode < 0 || avNode >= avSkel.m_Node.Length || avNode >= avSkel.m_ID.Length)
                {
                    return;
                }
                if (!visitedAvNodes.Add(avNode))
                {
                    return;
                }

                var hNode = hSkel.m_Node[hSkelIdx];
                if (hNode.m_AxesId < 0 || hNode.m_AxesId >= hSkel.m_AxesArray.Length)
                {
                    return;
                }
                var axes = hSkel.m_AxesArray[hNode.m_AxesId];
                if (axes == null)
                {
                    return;
                }

                // Shift muscle index down by 3 for legacy < 5.6 92-muscle clips (which lacked UpperChest m6..m8)
                int effectiveStart = isLegacyClip92 && muscleStart56 >= 9 ? muscleStart56 - 3 : muscleStart56;
                var slots = new int[dofAxes.Length];
                var slotAnimated = new bool[dofAxes.Length];
                bool anyAnimated = false;
                for (int i = 0; i < dofAxes.Length; i++)
                {
                    int slot = MuscleSlotOffset + effectiveStart + i;
                    slots[i] = slot;
                    bool anim = IsSlotAnimated(slot);
                    slotAnimated[i] = anim;
                    if (anim)
                    {
                        anyAnimated = true;
                    }
                }
                if (!anyAnimated)
                {
                    return;
                }

                // Compensate for any intermediate unmapped bones between this bone's avNode and its Human parent's avNode
                var interInvQ = ComputeIntermediateParentInverseQ(avSkel, avPose, hSkel, hIdxArr, hSkelIdx, avNode);
                var preQ = NormalizeQuat(new Quaternion(axes.m_PreQ.X, axes.m_PreQ.Y, axes.m_PreQ.Z, axes.m_PreQ.W));
                var postQ = NormalizeQuat(new Quaternion(axes.m_PostQ.X, axes.m_PostQ.Y, axes.m_PostQ.Z, axes.m_PostQ.W));
                var min = ToVec3(axes.m_Limit?.m_Min);
                var max = ToVec3(axes.m_Limit?.m_Max);
                var sgn = axes.m_Sgn != null ? ToVec3(axes.m_Sgn) : Vector3.One;

                // Decompose rest-pose muscle angles so partial-DoF clips preserve un-animated axes instead of snapping to T-pose 0.
                Quaternion qRestAvLocal = (defPose != null && avNode < defPose.Length)
                    ? NormalizeQuat(defPose[avNode].q)
                    : ((hPose != null && hSkelIdx < hPose.Length) ? NormalizeQuat(hPose[hSkelIdx].q) : new Quaternion(0f, 0f, 0f, 1f));
                Quaternion qRestHuman = NormalizeQuat(MultiplyQuat(ConjugateQuat(interInvQ), qRestAvLocal));
                Quaternion qRestMuscle = NormalizeQuat(MultiplyQuat(MultiplyQuat(ConjugateQuat(preQ), qRestHuman), postQ));
                Vector3 restMuscleAngles = DecomposeMecanimZYXAngles(qRestMuscle);

                int idx = activeBones.Count;
                activeBones.Add(new ActiveBoneBinding
                {
                    HSkelIdx = hSkelIdx,
                    AvNodeIdx = avNode,
                    PreQ = preQ,
                    PostQ = postQ,
                    Min = min,
                    Max = max,
                    Sgn = sgn,
                    IntermediateInvQ = interInvQ,
                    RestAvLocalQ = qRestAvLocal,
                    RestMuscleAngles = restMuscleAngles,
                    MuscleSlots = slots,
                    SlotAnimated = slotAnimated,
                    DofAxes = dofAxes,
                    TwistCarryFraction = float.IsFinite(twistCarryFraction) ? Math.Clamp(twistCarryFraction, 0f, 1f) : 0f,
                    TwistChildHSkelIdx = twistChildHSkelIdx,
                    TwistReceiverActiveIdx = -1,
                    TwistReceiverIsIntermediate = false,
                    IsCarryOnly = false
                });
                activeIndexByAvNode[avNode] = idx;
            }

            // Body bones
            foreach (var def in BodyBoneDefs)
            {
                if (isLegacyClip92 && def.BodyIndexLegacy < 0)
                {
                    continue; // UpperChest did not exist in legacy 92-muscle clips
                }
                int bodyIdx = isLegacyAvatar24 ? def.BodyIndexLegacy : def.BodyIndex56;
                if (bodyIdx < 0 || bodyIdx >= human.m_HumanBoneIndex.Length)
                {
                    continue;
                }
                GetLimbTwistConfig(human, def.BodyIndex56, isLegacyAvatar24, out float twistCarry, out int twistChildHSkel);
                TryAddBone(human.m_HumanBoneIndex[bodyIdx], def.MuscleStart56, def.DofAxes, twistCarry, twistChildHSkel);
            }

            // Left hand (15 bones -> 20 muscles at m55..m74 in 5.6+)
            if (human.m_LeftHand?.m_HandBoneIndex != null)
            {
                AddHandBones(human.m_LeftHand.m_HandBoneIndex, 55, (hIdx, mStart, dof) => TryAddBone(hIdx, mStart, dof, 0f, -1));
            }

            // Right hand (15 bones -> 20 muscles at m75..m94 in 5.6+)
            if (human.m_RightHand?.m_HandBoneIndex != null)
            {
                AddHandBones(human.m_RightHand.m_HandBoneIndex, 75, (hIdx, mStart, dof) => TryAddBone(hIdx, mStart, dof, 0f, -1));
            }

            // Wire limb twist distribution receivers (intermediate twist bone if present, else direct mapped distal bone).
            // Capture initial count because carry-only receiver bones may be appended below.
            int initialActiveCount = activeBones.Count;
            for (int b = 0; b < initialActiveCount; b++)
            {
                var bone = activeBones[b];
                if (bone.TwistCarryFraction <= 1e-5f || bone.TwistChildHSkelIdx < 0 || bone.TwistChildHSkelIdx >= hIdxArr.Length)
                {
                    continue;
                }
                int childAvNode = hIdxArr[bone.TwistChildHSkelIdx];
                if (childAvNode < 0 || childAvNode >= avSkel.m_Node.Length || childAvNode >= avSkel.m_ID.Length)
                {
                    continue;
                }

                // Prefer an unmapped intermediate twist bone directly parented to this limb bone.
                int twistAvNode = FindDirectTwistChildNode(avSkel, bone.AvNodeIdx, childAvNode, humanMappedAvNodes);
                if (twistAvNode >= 0 && twistAvNode < avSkel.m_ID.Length)
                {
                    if (!activeIndexByAvNode.TryGetValue(twistAvNode, out int receiverIdx))
                    {
                        Quaternion qTwistRest = (avPose != null && twistAvNode < avPose.Length)
                            ? NormalizeQuat(avPose[twistAvNode].q)
                            : new Quaternion(0f, 0f, 0f, 1f);
                        receiverIdx = activeBones.Count;
                        activeBones.Add(new ActiveBoneBinding
                        {
                            HSkelIdx = -1,
                            AvNodeIdx = twistAvNode,
                            RestAvLocalQ = qTwistRest,
                            TwistReceiverActiveIdx = -1,
                            IsCarryOnly = true
                        });
                        activeIndexByAvNode[twistAvNode] = receiverIdx;
                        visitedAvNodes.Add(twistAvNode);
                    }
                    bone.TwistReceiverActiveIdx = receiverIdx;
                    bone.TwistReceiverIsIntermediate = true;
                    activeBones[b] = bone;
                }
                else
                {
                    // Direct child bone receives the residual twist (pre-multiplied before its local rotation).
                    if (!activeIndexByAvNode.TryGetValue(childAvNode, out int receiverIdx))
                    {
                        Quaternion qChildRest = (defPose != null && childAvNode < defPose.Length)
                            ? NormalizeQuat(defPose[childAvNode].q)
                            : ((hPose != null && bone.TwistChildHSkelIdx < hPose.Length) ? NormalizeQuat(hPose[bone.TwistChildHSkelIdx].q) : new Quaternion(0f, 0f, 0f, 1f));
                        receiverIdx = activeBones.Count;
                        activeBones.Add(new ActiveBoneBinding
                        {
                            HSkelIdx = bone.TwistChildHSkelIdx,
                            AvNodeIdx = childAvNode,
                            RestAvLocalQ = qChildRest,
                            TwistReceiverActiveIdx = -1,
                            IsCarryOnly = true
                        });
                        activeIndexByAvNode[childAvNode] = receiverIdx;
                        visitedAvNodes.Add(childAvNode);
                    }
                    bone.TwistReceiverActiveIdx = receiverIdx;
                    bone.TwistReceiverIsIntermediate = false;
                    activeBones[b] = bone;
                }
            }

            // Check RootT / RootQ channels at m_IndexArray[7..13]
            bool hasRootTx = IsSlotAnimated(RootSlotOffset);
            bool hasRootTy = IsSlotAnimated(RootSlotOffset + 1);
            bool hasRootTz = IsSlotAnimated(RootSlotOffset + 2);
            bool hasRootT = hasRootTx || hasRootTy || hasRootTz;

            bool hasRootQx = IsSlotAnimated(RootSlotOffset + 3);
            bool hasRootQy = IsSlotAnimated(RootSlotOffset + 4);
            bool hasRootQz = IsSlotAnimated(RootSlotOffset + 5);
            bool hasRootQw = IsSlotAnimated(RootSlotOffset + 6);
            bool hasRootQ = hasRootQx || hasRootQy || hasRootQz || hasRootQw;

            if (!hasRootT && !hasRootQ && activeBones.Count == 0)
            {
                return result;
            }

            // Pre-allocate bone tracks
            var boneTracks = new DecodedBoneTrack[activeBones.Count];
            for (int b = 0; b < activeBones.Count; b++)
            {
                int avNode = activeBones[b].AvNodeIdx;
                string path = avatar.FindBonePath(avSkel.m_ID[avNode]) ?? $"Bone_{avSkel.m_ID[avNode]}";
                boneTracks[b] = new DecodedBoneTrack
                {
                    AvatarNodeIndex = avNode,
                    BonePath = path
                };
            }

            // Prepare Pelvis track and Avatar-space <-> Parent-local-space transform
            DecodedBoneTrack? pelvisTrack = null;
            bool canComputePelvis = pelvisAvNode >= 0 && pelvisAvNode < avSkel.m_ID.Length && (hasRootT || hasRootQ);
            float humanScale = ResolveHumanScale(avatar);
            Vector3 pelvisHumanT = (hPose != null && pelvisHSkel >= 0 && pelvisHSkel < hPose.Length) ? SanitizeVec3(hPose[pelvisHSkel].t) : Vector3.Zero;
            Quaternion pelvisHumanQ = (hPose != null && pelvisHSkel >= 0 && pelvisHSkel < hPose.Length)
                ? NormalizeQuat(hPose[pelvisHSkel].q)
                : new Quaternion(0f, 0f, 0f, 1f);
            Vector3 rootXt = human.m_RootX != null ? SanitizeVec3(human.m_RootX.t) : Vector3.Zero;
            Quaternion rootXq = human.m_RootX != null ? NormalizeQuat(human.m_RootX.q) : new Quaternion(0f, 0f, 0f, 1f);
            Quaternion rootXqInv = ConjugateQuat(rootXq);
            Quaternion pelvisRelToRootQ = NormalizeQuat(MultiplyQuat(rootXqInv, pelvisHumanQ));
            Vector3 staticPelvisOffsetFromCom = RotateVec(rootXqInv, pelvisHumanT - rootXt);

            Vector3 parentAvT = Vector3.Zero;
            Quaternion parentAvQ = new Quaternion(0f, 0f, 0f, 1f);
            Vector3 parentAvS = Vector3.One;
            Quaternion parentAvQInv = new Quaternion(0f, 0f, 0f, 1f);

            if (canComputePelvis)
            {
                string pelvisPath = avatar.FindBonePath(avSkel.m_ID[pelvisAvNode]) ?? $"Bone_{avSkel.m_ID[pelvisAvNode]}";
                pelvisTrack = new DecodedBoneTrack
                {
                    AvatarNodeIndex = pelvisAvNode,
                    BonePath = pelvisPath
                };
                ComputeAncestorAvatarTransform(avSkel, defPose, pelvisAvNode, out parentAvT, out parentAvQ, out parentAvS);
                parentAvQInv = ConjugateQuat(parentAvQ);
            }

            // Precompute whether we can compute dynamic pose Center of Mass via m_HumanBoneMass
            bool canComputeMassCom = canComputePelvis
                && hasRootT
                && hPose != null && hPose.Length >= hSkel.m_Node.Length
                && human.m_HumanBoneMass != null && human.m_HumanBoneMass.Length > 0;
            float totalMass = 0f;
            if (canComputeMassCom)
            {
                int massLen = Math.Min(human.m_HumanBoneMass!.Length, human.m_HumanBoneIndex.Length);
                for (int i = 0; i < massLen; i++)
                {
                    int hs = human.m_HumanBoneIndex[i];
                    if (hs >= 0 && hs < hSkel.m_Node.Length && human.m_HumanBoneMass[i] > 0f)
                    {
                        totalMass += human.m_HumanBoneMass[i];
                    }
                }
                if (totalMass <= 1e-5f)
                {
                    canComputeMassCom = false;
                }
            }

            Quaternion[]? frameHumanLocalQ = canComputeMassCom ? new Quaternion[hSkel.m_Node.Length] : null;
            Vector3[]? frameRelT = canComputeMassCom ? new Vector3[hSkel.m_Node.Length] : null;
            Quaternion[]? frameRelQ = canComputeMassCom ? new Quaternion[hSkel.m_Node.Length] : null;
            var incomingTwistQ = activeBones.Count > 0 ? new Quaternion[activeBones.Count] : null;
            var hasIncomingTwist = activeBones.Count > 0 ? new bool[activeBones.Count] : null;
            var identityQ = new Quaternion(0f, 0f, 0f, 1f);

            for (int f = 0; f < sampleTimes.Length; f++)
            {
                float time = sampleTimes[f];

                if (frameHumanLocalQ != null && hPose != null)
                {
                    for (int i = 0; i < frameHumanLocalQ.Length; i++)
                    {
                        frameHumanLocalQ[i] = NormalizeQuat(hPose[i].q);
                    }
                }

                if (hasIncomingTwist != null)
                {
                    Array.Clear(hasIncomingTwist, 0, hasIncomingTwist.Length);
                }

                // 1. Evaluate all animated muscle bones & carry-over twist receivers
                for (int b = 0; b < activeBones.Count; b++)
                {
                    var bone = activeBones[b];
                    Quaternion qAvLocal;

                    if (bone.IsCarryOnly)
                    {
                        qAvLocal = bone.RestAvLocalQ;
                        if (hasIncomingTwist != null && hasIncomingTwist[b] && incomingTwistQ != null)
                        {
                            qAvLocal = NormalizeQuat(MultiplyQuat(incomingTwistQ[b], qAvLocal));
                        }
                        if (frameHumanLocalQ != null && bone.HSkelIdx >= 0 && bone.HSkelIdx < frameHumanLocalQ.Length)
                        {
                            frameHumanLocalQ[bone.HSkelIdx] = qAvLocal;
                        }
                        boneTracks[b].Rotations.Add(new ImportedKeyframe<Quaternion>(time, qAvLocal));
                        continue;
                    }

                    var min = bone.Min;
                    var max = bone.Max;
                    var sgn = bone.Sgn;
                    var rest = bone.RestMuscleAngles;

                    float thetaX = 0f, thetaY = 0f, thetaZ = 0f;
                    for (int k = 0; k < bone.DofAxes.Length; k++)
                    {
                        int axis = bone.DofAxes[k];
                        float angle;
                        if (bone.SlotAnimated[k])
                        {
                            float val = EvalSlot(bone.MuscleSlots[k], time);
                            float minVal = axis == 0 ? min.X : (axis == 1 ? min.Y : min.Z);
                            float maxVal = axis == 0 ? max.X : (axis == 1 ? max.Y : max.Z);
                            float sgnVal = axis == 0 ? sgn.X : (axis == 1 ? sgn.Y : sgn.Z);
                            angle = ComputeMuscleAxisAngleRad(val, minVal, maxVal, sgnVal);
                        }
                        else
                        {
                            angle = axis == 0 ? rest.X : (axis == 1 ? rest.Y : rest.Z);
                        }

                        if (axis == 0) thetaX = angle;
                        else if (axis == 1) thetaY = angle;
                        else thetaZ = angle;
                    }

                    // Split limb twist onto intermediate twist bone or distal child bone while keeping distal world orientation exact.
                    float appliedThetaX = thetaX;
                    if (bone.TwistReceiverActiveIdx >= 0 && bone.TwistCarryFraction > 1e-5f && MathF.Abs(thetaX) > 1e-7f)
                    {
                        float carriedTwist = thetaX * bone.TwistCarryFraction;
                        appliedThetaX = thetaX - carriedTwist;
                        var qResidual = ComputeResidualTwistQuaternion(bone.PostQ, carriedTwist);
                        if (incomingTwistQ != null && hasIncomingTwist != null)
                        {
                            int dst = bone.TwistReceiverActiveIdx;
                            incomingTwistQ[dst] = hasIncomingTwist[dst]
                                ? NormalizeQuat(MultiplyQuat(incomingTwistQ[dst], qResidual))
                                : qResidual;
                            hasIncomingTwist[dst] = true;
                        }
                    }

                    var qHumanLocal = ComputeMecanimMuscleLocalRotation(bone.PreQ, bone.PostQ, appliedThetaX, thetaY, thetaZ);
                    if (hasIncomingTwist != null && hasIncomingTwist[b] && incomingTwistQ != null)
                    {
                        qHumanLocal = NormalizeQuat(MultiplyQuat(incomingTwistQ[b], qHumanLocal));
                    }

                    if (frameHumanLocalQ != null && bone.HSkelIdx >= 0 && bone.HSkelIdx < frameHumanLocalQ.Length)
                    {
                        frameHumanLocalQ[bone.HSkelIdx] = qHumanLocal;
                    }

                    qAvLocal = NormalizeQuat(MultiplyQuat(bone.IntermediateInvQ, qHumanLocal));
                    boneTracks[b].Rotations.Add(new ImportedKeyframe<Quaternion>(time, qAvLocal));
                }

                // 2. Evaluate Pelvis RootT / RootQ in Avatar space -> transform to Pelvis parent-local space
                if (pelvisTrack != null)
                {
                    var rootQ = hasRootQ
                        ? NormalizeQuat(new Quaternion(
                            hasRootQx ? EvalSlot(RootSlotOffset + 3, time) : rootXq.X,
                            hasRootQy ? EvalSlot(RootSlotOffset + 4, time) : rootXq.Y,
                            hasRootQz ? EvalSlot(RootSlotOffset + 5, time) : rootXq.Z,
                            hasRootQw ? EvalSlot(RootSlotOffset + 6, time) : rootXq.W))
                        : rootXq;

                    var qPelvisAvatar = NormalizeQuat(MultiplyQuat(rootQ, pelvisRelToRootQ));
                    var qPelvisLocal = NormalizeQuat(MultiplyQuat(parentAvQInv, qPelvisAvatar));

                    if (hasRootQ)
                    {
                        pelvisTrack.Rotations.Add(new ImportedKeyframe<Quaternion>(time, qPelvisLocal));
                    }

                    if (hasRootT)
                    {
                        var rootT = new Vector3(
                            hasRootTx ? EvalSlot(RootSlotOffset, time) * humanScale : rootXt.X,
                            hasRootTy ? EvalSlot(RootSlotOffset + 1, time) * humanScale : rootXt.Y,
                            hasRootTz ? EvalSlot(RootSlotOffset + 2, time) * humanScale : rootXt.Z);

                        Vector3 pelvisAvatarT;
                        if (canComputeMassCom && human.m_HumanBoneMass != null && frameHumanLocalQ != null && frameRelT != null && frameRelQ != null && hPose != null)
                        {
                            // Compute instantaneous pose Center of Mass relative to Pelvis in RootX frame using m_HumanBoneMass
                            frameRelT[0] = Vector3.Zero;
                            frameRelQ[0] = identityQ;
                            for (int i = 1; i < hSkel.m_Node.Length; i++)
                            {
                                if (i == pelvisHSkel)
                                {
                                    frameRelT[i] = Vector3.Zero;
                                    frameRelQ[i] = pelvisRelToRootQ;
                                }
                                else
                                {
                                    int p = hSkel.m_Node[i].m_ParentId;
                                    if (p < 0 || p >= i) p = 0;
                                    frameRelT[i] = frameRelT[p] + RotateVec(frameRelQ[p], hPose[i].t);
                                    frameRelQ[i] = NormalizeQuat(MultiplyQuat(frameRelQ[p], frameHumanLocalQ[i]));
                                }
                            }

                            var comRel = Vector3.Zero;
                            int massLen = Math.Min(human.m_HumanBoneMass!.Length, human.m_HumanBoneIndex.Length);
                            for (int i = 0; i < massLen; i++)
                            {
                                float m = human.m_HumanBoneMass[i];
                                int hs = human.m_HumanBoneIndex[i];
                                if (m <= 0f || hs < 0 || hs >= hSkel.m_Node.Length)
                                {
                                    continue;
                                }
                                var pPos = frameRelT[hs];
                                int axId = hSkel.m_Node[hs].m_AxesId;
                                if (axId >= 0 && axId < hSkel.m_AxesArray.Length)
                                {
                                    var ax = hSkel.m_AxesArray[axId];
                                    var postQ = NormalizeQuat(new Quaternion(ax.m_PostQ.X, ax.m_PostQ.Y, ax.m_PostQ.Z, ax.m_PostQ.W));
                                    var canQ = NormalizeQuat(MultiplyQuat(frameRelQ[hs], postQ));
                                    pPos += RotateVec(canQ, new Vector3(ax.m_Length * 0.5f, 0f, 0f));
                                }
                                comRel += pPos * m;
                            }
                            comRel = new Vector3(comRel.X / totalMass, comRel.Y / totalMass, comRel.Z / totalMass);
                            pelvisAvatarT = rootT - RotateVec(rootQ, comRel);
                        }
                        else
                        {
                            pelvisAvatarT = rootT + RotateVec(rootQ, staticPelvisOffsetFromCom);
                        }

                        var deltaInParent = RotateVec(parentAvQInv, pelvisAvatarT - parentAvT);
                        var tPelvisLocal = new Vector3(
                            MathF.Abs(parentAvS.X) > 1e-6f ? deltaInParent.X / parentAvS.X : deltaInParent.X,
                            MathF.Abs(parentAvS.Y) > 1e-6f ? deltaInParent.Y / parentAvS.Y : deltaInParent.Y,
                            MathF.Abs(parentAvS.Z) > 1e-6f ? deltaInParent.Z / parentAvS.Z : deltaInParent.Z);

                        pelvisTrack.Translations.Add(new ImportedKeyframe<Vector3>(time, tPelvisLocal));
                    }
                }
            }

            if (pelvisTrack != null && (pelvisTrack.Translations.Count > 0 || pelvisTrack.Rotations.Count > 0))
            {
                EnsureShortestArcContinuity(pelvisTrack.Rotations);
                result.Add(pelvisTrack);
            }
            for (int b = 0; b < boneTracks.Length; b++)
            {
                if (boneTracks[b].Rotations.Count > 0)
                {
                    EnsureShortestArcContinuity(boneTracks[b].Rotations);
                    result.Add(boneTracks[b]);
                }
            }
            return result;
        }

        private struct ActiveBoneBinding
        {
            public int HSkelIdx;
            public int AvNodeIdx;
            public Quaternion PreQ;
            public Quaternion PostQ;
            public Vector3 Min;
            public Vector3 Max;
            public Vector3 Sgn;
            public Quaternion IntermediateInvQ;
            public Quaternion RestAvLocalQ;
            public Vector3 RestMuscleAngles;
            public int[] MuscleSlots;
            public bool[] SlotAnimated;
            public int[] DofAxes;
            public float TwistCarryFraction;
            public int TwistChildHSkelIdx;
            public int TwistReceiverActiveIdx;
            public bool TwistReceiverIsIntermediate;
            public bool IsCarryOnly;
        }

        private static void GetLimbTwistConfig(
            Human human,
            int bodyIndex56,
            bool isLegacyAvatar24,
            out float twistCarryFraction,
            out int childHSkelIdx)
        {
            twistCarryFraction = 0f;
            childHSkelIdx = -1;

            int childBody56;
            int childBodyLegacy;
            switch (bodyIndex56)
            {
                case 14: // LeftUpperArm -> LeftLowerArm
                    twistCarryFraction = human.m_ArmTwist;
                    childBody56 = 16;
                    childBodyLegacy = 15;
                    break;
                case 15: // RightUpperArm -> RightLowerArm
                    twistCarryFraction = human.m_ArmTwist;
                    childBody56 = 17;
                    childBodyLegacy = 16;
                    break;
                case 16: // LeftLowerArm -> LeftHand
                    twistCarryFraction = human.m_ForeArmTwist;
                    childBody56 = 18;
                    childBodyLegacy = 17;
                    break;
                case 17: // RightLowerArm -> RightHand
                    twistCarryFraction = human.m_ForeArmTwist;
                    childBody56 = 19;
                    childBodyLegacy = 18;
                    break;
                case 1: // LeftUpperLeg -> LeftLowerLeg
                    twistCarryFraction = human.m_UpperLegTwist;
                    childBody56 = 3;
                    childBodyLegacy = 3;
                    break;
                case 2: // RightUpperLeg -> RightLowerLeg
                    twistCarryFraction = human.m_UpperLegTwist;
                    childBody56 = 4;
                    childBodyLegacy = 4;
                    break;
                case 3: // LeftLowerLeg -> LeftFoot
                    twistCarryFraction = human.m_LegTwist;
                    childBody56 = 5;
                    childBodyLegacy = 5;
                    break;
                case 4: // RightLowerLeg -> RightFoot
                    twistCarryFraction = human.m_LegTwist;
                    childBody56 = 6;
                    childBodyLegacy = 6;
                    break;
                default:
                    return;
            }

            int childBodyIdx = isLegacyAvatar24 ? childBodyLegacy : childBody56;
            if (childBodyIdx >= 0 && childBodyIdx < human.m_HumanBoneIndex.Length)
            {
                childHSkelIdx = human.m_HumanBoneIndex[childBodyIdx];
            }
        }

        private static int FindDirectTwistChildNode(
            Skeleton avSkel,
            int parentAvNode,
            int childAvNode,
            HashSet<int> humanMappedAvNodes)
        {
            if (avSkel.m_Node == null || childAvNode < 0 || childAvNode >= avSkel.m_Node.Length)
            {
                return -1;
            }

            int cur = avSkel.m_Node[childAvNode].m_ParentId;
            int prev = childAvNode;
            int guard = 0;
            while (cur >= 0 && cur < avSkel.m_Node.Length && guard++ < 64)
            {
                if (cur == parentAvNode)
                {
                    if (prev != childAvNode && !humanMappedAvNodes.Contains(prev))
                    {
                        return prev;
                    }
                    return -1;
                }
                prev = cur;
                cur = avSkel.m_Node[cur].m_ParentId;
            }
            return -1;
        }

        private static Vector3 SanitizeVec3(Vector3 v)
        {
            return new Vector3(
                float.IsFinite(v.X) ? v.X : 0f,
                float.IsFinite(v.Y) ? v.Y : 0f,
                float.IsFinite(v.Z) ? v.Z : 0f);
        }

        private static void AddHandBones(int[] handBoneIndex, int handMuscleBase56, Action<int, int, int[]> addBone)
        {
            int count = Math.Min(15, handBoneIndex.Length);
            for (int i = 0; i < count; i++)
            {
                int hSkelIdx = handBoneIndex[i];
                if (hSkelIdx < 0)
                {
                    continue;
                }

                int finger = i / 3;  // 0=Thumb, 1=Index, 2=Middle, 3=Ring, 4=Little
                int segment = i % 3; // 0=Proximal (2 DoF), 1=Intermediate (1 DoF), 2=Distal (1 DoF)
                int mStart = handMuscleBase56 + finger * 4 + (segment == 0 ? 0 : segment + 1);
                var dofAxes = segment == 0 ? FingerProximalDofAxes : FingerHingeDofAxes;
                addBone(hSkelIdx, mStart, dofAxes);
            }
        }

        private static bool IsLegacy92MuscleClip(AnimationClip clip, int indexArrayLength)
        {
            if (clip.version != null && clip.version.Length >= 2 && clip.version[0] > 0)
            {
                return clip.version[0] < 5 || (clip.version[0] == 5 && clip.version[1] < 6);
            }
            // Fallback for synthetic clips where version isn't initialized:
            // Unity 5.6+ has 95 muscles (42+95 = 137 minimum, typically 200 with TDoF); legacy 5.3 has 155 (42+92+21).
            return indexArrayLength < MuscleSlotOffset + ModernMuscleCount || indexArrayLength == 155;
        }

        private static float[] BuildSampleTimestamps(
            ClipMuscleConstant muscleClip,
            DenseClip? denseClip,
            bool hasDense,
            float denseSampleRate,
            float clipSampleRate,
            StreamedCurveEvaluator? streamedEval)
        {
            if (hasDense && denseClip != null)
            {
                int count = denseClip.m_FrameCount;
                var times = new float[count];
                float begin = float.IsFinite(denseClip.m_BeginTime) ? denseClip.m_BeginTime : 0f;
                for (int f = 0; f < count; f++)
                {
                    float t = begin + f / denseSampleRate;
                    times[f] = t < 0f ? 0f : t;
                }
                return times;
            }

            float start = float.IsFinite(muscleClip.m_StartTime) && muscleClip.m_StartTime > 0f ? muscleClip.m_StartTime : 0f;
            float stop = float.IsFinite(muscleClip.m_StopTime) && muscleClip.m_StopTime > start ? muscleClip.m_StopTime : start;

            if (streamedEval != null && streamedEval.InteriorTimes.Count > 0)
            {
                float sMin = streamedEval.InteriorTimes[0];
                float sMax = streamedEval.InteriorTimes[^1];
                if (stop <= start)
                {
                    start = sMin;
                    stop = sMax;
                }
                else
                {
                    start = Math.Min(start, sMin);
                    stop = Math.Max(stop, sMax);
                }

                float span = stop - start;
                if (span <= 1e-6f)
                {
                    return new[] { start };
                }

                // Sample uniformly at clipSampleRate so cubic Hermite curves are faithfully
                // reproduced across all bones without artificial clip-length truncation, and include exact streamed key times.
                float rate = Math.Clamp(clipSampleRate, 1f, 120f);
                int steps = Math.Max(1, (int)MathF.Ceiling(span * rate));
                var merged = new List<float>(steps + 1 + streamedEval.InteriorTimes.Count);
                for (int i = 0; i <= steps; i++)
                {
                    float t = i == steps ? stop : start + i / rate;
                    if (t > stop) t = stop;
                    merged.Add(t);
                }
                for (int i = 0; i < streamedEval.InteriorTimes.Count; i++)
                {
                    float st = streamedEval.InteriorTimes[i];
                    if (st >= start - 1e-5f && st <= stop + 1e-5f)
                    {
                        merged.Add(Math.Clamp(st, start, stop));
                    }
                }
                merged.Sort();

                var dedup = new List<float>(merged.Count);
                for (int i = 0; i < merged.Count; i++)
                {
                    if (dedup.Count == 0 || merged[i] - dedup[^1] > 1e-5f)
                    {
                        dedup.Add(merged[i]);
                    }
                }
                return dedup.ToArray();
            }

            // Constant-only clip: avoid duplicate t=0 key when stop == start
            if (stop > start + 1e-6f)
            {
                return new[] { start, stop };
            }
            return new[] { start };
        }

        private static Quaternion ComputeIntermediateParentInverseQ(
            Skeleton avSkel,
            XForm[]? avPose,
            Skeleton hSkel,
            int[] hIdxArr,
            int hSkelIdx,
            int avNode)
        {
            if (avPose == null || avSkel.m_Node == null)
            {
                return new Quaternion(0f, 0f, 0f, 1f);
            }

            int hParent = hSkel.m_Node[hSkelIdx].m_ParentId;
            if (hParent < 0 || hParent >= hIdxArr.Length)
            {
                return new Quaternion(0f, 0f, 0f, 1f);
            }
            int humanParentAvNode = hIdxArr[hParent];
            int directParentAvNode = avSkel.m_Node[avNode].m_ParentId;
            if (directParentAvNode == humanParentAvNode || directParentAvNode < 0)
            {
                return new Quaternion(0f, 0f, 0f, 1f);
            }

            Span<int> stackChain = stackalloc int[64];
            int[]? pooledChain = null;
            Span<int> chain = stackChain;
            int chainCount = 0;
            try
            {
                int nodeCount = avSkel.m_Node.Length;
                int cur = directParentAvNode;
                int guard = 0;
                while (cur >= 0 && cur < nodeCount && cur != humanParentAvNode && guard++ < nodeCount)
                {
                    if (chainCount >= chain.Length)
                    {
                        var grown = ArrayPool<int>.Shared.Rent(chain.Length * 2);
                        chain.Slice(0, chainCount).CopyTo(grown);
                        if (pooledChain != null)
                        {
                            ArrayPool<int>.Shared.Return(pooledChain, clearArray: false);
                        }
                        pooledChain = grown;
                        chain = grown;
                    }
                    chain[chainCount++] = cur;
                    cur = avSkel.m_Node[cur].m_ParentId;
                }
                if (cur != humanParentAvNode || chainCount == 0)
                {
                    return new Quaternion(0f, 0f, 0f, 1f);
                }

                var qInter = new Quaternion(0f, 0f, 0f, 1f);
                for (int i = chainCount - 1; i >= 0; i--)
                {
                    int idx = chain[i];
                    if (idx >= 0 && idx < avPose.Length)
                    {
                        qInter = NormalizeQuat(MultiplyQuat(qInter, NormalizeQuat(avPose[idx].q)));
                    }
                }
                return ConjugateQuat(qInter);
            }
            finally
            {
                if (pooledChain != null)
                {
                    ArrayPool<int>.Shared.Return(pooledChain, clearArray: false);
                }
            }
        }

        private static void ComputeAncestorAvatarTransform(
            Skeleton avSkel,
            XForm[]? pose,
            int targetNode,
            out Vector3 parentT,
            out Quaternion parentQ,
            out Vector3 parentS)
        {
            parentT = Vector3.Zero;
            parentQ = new Quaternion(0f, 0f, 0f, 1f);
            parentS = Vector3.One;

            if (pose == null || avSkel.m_Node == null || targetNode < 0 || targetNode >= avSkel.m_Node.Length)
            {
                return;
            }

            Span<int> stackChain = stackalloc int[64];
            int[]? pooledChain = null;
            Span<int> chain = stackChain;
            int chainCount = 0;
            try
            {
                int nodeCount = avSkel.m_Node.Length;
                int cur = avSkel.m_Node[targetNode].m_ParentId;
                int guard = 0;
                while (cur >= 0 && cur < nodeCount && guard++ < nodeCount)
                {
                    if (chainCount >= chain.Length)
                    {
                        var grown = ArrayPool<int>.Shared.Rent(chain.Length * 2);
                        chain.Slice(0, chainCount).CopyTo(grown);
                        if (pooledChain != null)
                        {
                            ArrayPool<int>.Shared.Return(pooledChain, clearArray: false);
                        }
                        pooledChain = grown;
                        chain = grown;
                    }
                    chain[chainCount++] = cur;
                    cur = avSkel.m_Node[cur].m_ParentId;
                }

                for (int i = chainCount - 1; i >= 0; i--)
                {
                    int idx = chain[i];
                    if (idx < 0 || idx >= pose.Length)
                    {
                        continue;
                    }
                    var xf = pose[idx];
                    var scaledT = new Vector3(xf.t.X * parentS.X, xf.t.Y * parentS.Y, xf.t.Z * parentS.Z);
                    parentT += RotateVec(parentQ, scaledT);
                    parentQ = NormalizeQuat(MultiplyQuat(parentQ, NormalizeQuat(xf.q)));
                    float sx = (float.IsFinite(xf.s.X) && MathF.Abs(xf.s.X) > 1e-6f) ? xf.s.X : 1f;
                    float sy = (float.IsFinite(xf.s.Y) && MathF.Abs(xf.s.Y) > 1e-6f) ? xf.s.Y : 1f;
                    float sz = (float.IsFinite(xf.s.Z) && MathF.Abs(xf.s.Z) > 1e-6f) ? xf.s.Z : 1f;
                    parentS = new Vector3(parentS.X * sx, parentS.Y * sy, parentS.Z * sz);
                }
            }
            finally
            {
                if (pooledChain != null)
                {
                    ArrayPool<int>.Shared.Return(pooledChain, clearArray: false);
                }
            }
        }

        public static Quaternion MultiplyQuat(Quaternion p, Quaternion q)
        {
            return new Quaternion(
                p.W * q.X + p.X * q.W + p.Y * q.Z - p.Z * q.Y,
                p.W * q.Y - p.X * q.Z + p.Y * q.W + p.Z * q.X,
                p.W * q.Z + p.X * q.Y - p.Y * q.X + p.Z * q.W,
                p.W * q.W - p.X * q.X - p.Y * q.Y - p.Z * q.Z);
        }

        public static Quaternion ConjugateQuat(Quaternion q)
        {
            return new Quaternion(-q.X, -q.Y, -q.Z, q.W);
        }

        public static Quaternion NormalizeQuat(Quaternion q)
        {
            float n2 = q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W;
            if (!float.IsFinite(n2) || n2 <= 1e-12f)
            {
                return new Quaternion(0f, 0f, 0f, 1f);
            }
            float inv = 1f / MathF.Sqrt(n2);
            return new Quaternion(q.X * inv, q.Y * inv, q.Z * inv, q.W * inv);
        }

        public static Vector3 RotateVec(Quaternion q, Vector3 v)
        {
            float tx = 2f * (q.Y * v.Z - q.Z * v.Y);
            float ty = 2f * (q.Z * v.X - q.X * v.Z);
            float tz = 2f * (q.X * v.Y - q.Y * v.X);
            return new Vector3(
                v.X + q.W * tx + (q.Y * tz - q.Z * ty),
                v.Y + q.W * ty + (q.Z * tx - q.X * tz),
                v.Z + q.W * tz + (q.X * ty - q.Y * tx));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector3 ToVec3(Vector3 v) => v;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector3 ToVec3(Vector4 v) => new Vector3(v.X, v.Y, v.Z);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Vector3 ToVec3(object? obj)
        {
            if (obj is Vector3 v3) return v3;
            if (obj is Vector4 v4) return new Vector3(v4.X, v4.Y, v4.Z);
            return Vector3.Zero;
        }

        private static bool IsFiniteVec(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    }
}
