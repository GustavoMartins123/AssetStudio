using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;

namespace AssetStudio
{
    /// <summary>
    /// Authoritative Unity Humanoid Mecanim slot metadata shared across AnimationClip YAML export
    /// and 3D Humanoid bone reconstruction (MotionT/Q, RootT/Q, IK Goals, 95/92 Muscles, and 21/7 TDoF channels).
    /// </summary>
    public static class AnimationClipHumanoidSlots
    {
        public const int MotionSlotOffset = 0;
        public const int RootSlotOffset = 7;
        public const int GoalSlotOffset = 14;
        public const int MuscleSlotOffset = 42;
        public const int ModernMuscleCount = 95;
        public const int LegacyMuscleCount = 92;
        public const int TdofSlotOffsetModern = MuscleSlotOffset + ModernMuscleCount; // 137
        public const int TdofSlotOffsetLegacy = MuscleSlotOffset + LegacyMuscleCount; // 134

        public readonly struct HumanTdofBoneDef
        {
            public readonly int BodyIndex56;
            public readonly int BodyIndexLegacy;
            public readonly string AttributePrefix;

            public HumanTdofBoneDef(int bodyIndex56, int bodyIndexLegacy, string attributePrefix)
            {
                BodyIndex56 = bodyIndex56;
                BodyIndexLegacy = bodyIndexLegacy;
                AttributePrefix = attributePrefix;
            }

            public int GetBodyBoneIndex(bool isLegacyAvatar24) => isLegacyAvatar24 ? BodyIndexLegacy : BodyIndex56;
        }

        // Slots 0..41: MotionT/Q (0..6), RootT/Q (7..13), 4 IK Goals (14..41)
        public static readonly string[] PrefixSlotNames =
        {
            "MotionT.x", "MotionT.y", "MotionT.z",
            "MotionQ.x", "MotionQ.y", "MotionQ.z", "MotionQ.w",
            "RootT.x", "RootT.y", "RootT.z",
            "RootQ.x", "RootQ.y", "RootQ.z", "RootQ.w",
            "LeftFootT.x", "LeftFootT.y", "LeftFootT.z",
            "LeftFootQ.x", "LeftFootQ.y", "LeftFootQ.z", "LeftFootQ.w",
            "RightFootT.x", "RightFootT.y", "RightFootT.z",
            "RightFootQ.x", "RightFootQ.y", "RightFootQ.z", "RightFootQ.w",
            "LeftHandT.x", "LeftHandT.y", "LeftHandT.z",
            "LeftHandQ.x", "LeftHandQ.y", "LeftHandQ.z", "LeftHandQ.w",
            "RightHandT.x", "RightHandT.y", "RightHandT.z",
            "RightHandQ.x", "RightHandQ.y", "RightHandQ.z", "RightHandQ.w"
        };

        // Exact Unity 5.6+ HumanTrait.MuscleName[0..94] (slots 42..136)
        public static readonly string[] ModernMuscleNames =
        {
            // Spine / Torso / Head (0..20)
            "Spine Front-Back",
            "Spine Left-Right",
            "Spine Twist Left-Right",
            "Chest Front-Back",
            "Chest Left-Right",
            "Chest Twist Left-Right",
            "UpperChest Front-Back",
            "UpperChest Left-Right",
            "UpperChest Twist Left-Right",
            "Neck Nod Down-Up",
            "Neck Tilt Left-Right",
            "Neck Turn Left-Right",
            "Head Nod Down-Up",
            "Head Tilt Left-Right",
            "Head Turn Left-Right",
            "Left Eye Down-Up",
            "Left Eye In-Out",
            "Right Eye Down-Up",
            "Right Eye In-Out",
            "Jaw Close",
            "Jaw Left-Right",

            // Left Leg (21..28)
            "Left Upper Leg Front-Back",
            "Left Upper Leg In-Out",
            "Left Upper Leg Twist In-Out",
            "Left Lower Leg Stretch",
            "Left Lower Leg Twist In-Out",
            "Left Foot Up-Down",
            "Left Foot Twist In-Out",
            "Left Toes Up-Down",

            // Right Leg (29..36)
            "Right Upper Leg Front-Back",
            "Right Upper Leg In-Out",
            "Right Upper Leg Twist In-Out",
            "Right Lower Leg Stretch",
            "Right Lower Leg Twist In-Out",
            "Right Foot Up-Down",
            "Right Foot Twist In-Out",
            "Right Toes Up-Down",

            // Left Arm (37..45)
            "Left Shoulder Down-Up",
            "Left Shoulder Front-Back",
            "Left Arm Down-Up",
            "Left Arm Front-Back",
            "Left Arm Twist In-Out",
            "Left Forearm Stretch",
            "Left Forearm Twist In-Out",
            "Left Hand Down-Up",
            "Left Hand In-Out",

            // Right Arm (46..54)
            "Right Shoulder Down-Up",
            "Right Shoulder Front-Back",
            "Right Arm Down-Up",
            "Right Arm Front-Back",
            "Right Arm Twist In-Out",
            "Right Forearm Stretch",
            "Right Forearm Twist In-Out",
            "Right Hand Down-Up",
            "Right Hand In-Out",

            // Left Hand Fingers (55..74)
            "LeftHand.Thumb.1 Stretched",
            "LeftHand.Thumb.Spread",
            "LeftHand.Thumb.2 Stretched",
            "LeftHand.Thumb.3 Stretched",
            "LeftHand.Index.1 Stretched",
            "LeftHand.Index.Spread",
            "LeftHand.Index.2 Stretched",
            "LeftHand.Index.3 Stretched",
            "LeftHand.Middle.1 Stretched",
            "LeftHand.Middle.Spread",
            "LeftHand.Middle.2 Stretched",
            "LeftHand.Middle.3 Stretched",
            "LeftHand.Ring.1 Stretched",
            "LeftHand.Ring.Spread",
            "LeftHand.Ring.2 Stretched",
            "LeftHand.Ring.3 Stretched",
            "LeftHand.Little.1 Stretched",
            "LeftHand.Little.Spread",
            "LeftHand.Little.2 Stretched",
            "LeftHand.Little.3 Stretched",

            // Right Hand Fingers (75..94)
            "RightHand.Thumb.1 Stretched",
            "RightHand.Thumb.Spread",
            "RightHand.Thumb.2 Stretched",
            "RightHand.Thumb.3 Stretched",
            "RightHand.Index.1 Stretched",
            "RightHand.Index.Spread",
            "RightHand.Index.2 Stretched",
            "RightHand.Index.3 Stretched",
            "RightHand.Middle.1 Stretched",
            "RightHand.Middle.Spread",
            "RightHand.Middle.2 Stretched",
            "RightHand.Middle.3 Stretched",
            "RightHand.Ring.1 Stretched",
            "RightHand.Ring.Spread",
            "RightHand.Ring.2 Stretched",
            "RightHand.Ring.3 Stretched",
            "RightHand.Little.1 Stretched",
            "RightHand.Little.Spread",
            "RightHand.Little.2 Stretched",
            "RightHand.Little.3 Stretched"
        };

        // Unity 5.6+ 21 TDoF bones (63 channels, slots 137..199): "<BoneName>TDOF.{x,y,z}"
        // Each entry pairs Unity 5.6+ 25-bone Avatar m_HumanBoneIndex (BodyIndex56) with legacy <5.6 24-bone Avatar index (BodyIndexLegacy).
        public static readonly HumanTdofBoneDef[] ModernTdofBones =
        {
            new(7,  7,  "SpineTDOF"),
            new(8,  8,  "ChestTDOF"),
            new(9,  -1, "UpperChestTDOF"),
            new(10, 9,  "NeckTDOF"),
            new(11, 10, "HeadTDOF"),
            new(1,  1,  "LeftUpperLegTDOF"),
            new(3,  3,  "LeftLowerLegTDOF"),
            new(5,  5,  "LeftFootTDOF"),
            new(20, 19, "LeftToesTDOF"),
            new(2,  2,  "RightUpperLegTDOF"),
            new(4,  4,  "RightLowerLegTDOF"),
            new(6,  6,  "RightFootTDOF"),
            new(21, 20, "RightToesTDOF"),
            new(12, 11, "LeftShoulderTDOF"),
            new(14, 13, "LeftUpperArmTDOF"),
            new(16, 15, "LeftLowerArmTDOF"),
            new(18, 17, "LeftHandTDOF"),
            new(13, 12, "RightShoulderTDOF"),
            new(15, 14, "RightUpperArmTDOF"),
            new(17, 16, "RightLowerArmTDOF"),
            new(19, 18, "RightHandTDOF")
        };

        // Unity 5.2..5.5 7 TDoF bones (21 channels, slots 134..154): "<BoneName>TDOF.{x,y,z}"
        public static readonly HumanTdofBoneDef[] LegacyTdofBones =
        {
            new(7,  7,  "SpineTDOF"),
            new(8,  8,  "ChestTDOF"),
            new(10, 9,  "NeckTDOF"),
            new(1,  1,  "LeftUpperLegTDOF"),
            new(2,  2,  "RightUpperLegTDOF"),
            new(12, 11, "LeftShoulderTDOF"),
            new(13, 12, "RightShoulderTDOF")
        };

        private static readonly string[] AxisSuffixes = { ".x", ".y", ".z" };
        private static readonly Lazy<Dictionary<uint, (int Slot, string Name)>> ModernCrcLookup = new(() => BuildCrcLookup(isLegacy92: false));
        private static readonly Lazy<Dictionary<uint, (int Slot, string Name)>> LegacyCrcLookup = new(() => BuildCrcLookup(isLegacy92: true));
        private static readonly Lazy<Dictionary<string, int>> ModernNameLookup = new(() => BuildNameLookup(isLegacy92: false));
        private static readonly Lazy<Dictionary<string, int>> LegacyNameLookup = new(() => BuildNameLookup(isLegacy92: true));

        public static int GetTotalSlotCount(bool isLegacy92)
        {
            return isLegacy92
                ? TdofSlotOffsetLegacy + LegacyTdofBones.Length * 3
                : TdofSlotOffsetModern + ModernTdofBones.Length * 3;
        }

        public static bool IsMotionSlot(int slotIndex) => slotIndex >= MotionSlotOffset && slotIndex < RootSlotOffset;

        public static bool IsRootSlot(int slotIndex) => slotIndex >= RootSlotOffset && slotIndex < GoalSlotOffset;

        public static bool IsGoalSlot(int slotIndex) => slotIndex >= GoalSlotOffset && slotIndex < MuscleSlotOffset;

        public static bool IsMuscleSlot(int slotIndex, bool isLegacy92)
        {
            int count = isLegacy92 ? LegacyMuscleCount : ModernMuscleCount;
            return slotIndex >= MuscleSlotOffset && slotIndex < MuscleSlotOffset + count;
        }

        public static bool IsTdofSlot(int slotIndex, bool isLegacy92)
        {
            int start = isLegacy92 ? TdofSlotOffsetLegacy : TdofSlotOffsetModern;
            return slotIndex >= start && slotIndex < GetTotalSlotCount(isLegacy92);
        }

        public static bool TryGetSlotByAttributeName(string attributeName, bool isLegacy92, out int slotIndex)
        {
            if (string.IsNullOrEmpty(attributeName))
            {
                slotIndex = -1;
                return false;
            }
            var dict = isLegacy92 ? LegacyNameLookup.Value : ModernNameLookup.Value;
            return dict.TryGetValue(attributeName, out slotIndex);
        }

        public static bool IsLegacy92MuscleClip(AnimationClip clip)
        {
            if (clip == null) return false;
            if (clip.version != null && clip.version.Length >= 2 && clip.version[0] > 0)
            {
                return clip.version[0] < 5 || (clip.version[0] == 5 && clip.version[1] < 6);
            }

            int idxLen = clip.m_MuscleClip?.m_IndexArray?.Length ?? 0;
            return idxLen > 0 && (idxLen < MuscleSlotOffset + ModernMuscleCount || idxLen == 155);
        }

        public static bool TryGetSlotAttributeName(int slotIndex, bool isLegacy92, out string attributeName)
        {
            attributeName = string.Empty;
            if (slotIndex < 0)
            {
                return false;
            }

            if (slotIndex < PrefixSlotNames.Length)
            {
                attributeName = PrefixSlotNames[slotIndex];
                return true;
            }

            int muscleCount = isLegacy92 ? LegacyMuscleCount : ModernMuscleCount;
            int muscleIdx = slotIndex - MuscleSlotOffset;
            if (muscleIdx >= 0 && muscleIdx < muscleCount)
            {
                // Legacy 92-muscle clips omit UpperChest muscles (modern indices 6, 7, 8).
                int modernIdx = isLegacy92 && muscleIdx >= 6 ? muscleIdx + 3 : muscleIdx;
                attributeName = ModernMuscleNames[modernIdx];
                return true;
            }

            int tdofBase = isLegacy92 ? TdofSlotOffsetLegacy : TdofSlotOffsetModern;
            var tdofBones = isLegacy92 ? LegacyTdofBones : ModernTdofBones;
            int tdofLocal = slotIndex - tdofBase;
            int boneIdx = tdofLocal / 3;
            int axis = tdofLocal % 3;
            if (tdofLocal >= 0 && boneIdx < tdofBones.Length)
            {
                attributeName = tdofBones[boneIdx].AttributePrefix + AxisSuffixes[axis];
                return true;
            }

            return false;
        }

        public static bool TryGetSlotFromAttributeCrc(uint crc, bool isLegacy92, out int slotIndex, out string attributeName)
        {
            var dict = isLegacy92 ? LegacyCrcLookup.Value : ModernCrcLookup.Value;
            if (dict.TryGetValue(crc, out var entry))
            {
                slotIndex = entry.Slot;
                attributeName = entry.Name;
                return true;
            }
            slotIndex = -1;
            attributeName = string.Empty;
            return false;
        }

        private static readonly Dictionary<int, int> EmptyCurveIndexToSlotMap = new();

        public static Dictionary<int, int> BuildCurveIndexToSlotMap(ClipMuscleConstant? muscleClip)
        {
            var indexArray = muscleClip?.m_IndexArray;
            if (indexArray == null || indexArray.Length == 0)
            {
                return EmptyCurveIndexToSlotMap;
            }

            var cached = muscleClip!._curveSlotMapCache;
            if (cached != null && ReferenceEquals(cached.Source, indexArray))
            {
                return cached.Map;
            }

            var map = new Dictionary<int, int>(indexArray.Length);
            for (int slot = 0; slot < indexArray.Length; slot++)
            {
                int curveIdx = indexArray[slot];
                if (curveIdx >= 0 && !map.ContainsKey(curveIdx))
                {
                    map[curveIdx] = slot;
                }
            }
            muscleClip._curveSlotMapCache = new ClipMuscleConstant.CurveSlotMapCache(indexArray, map);
            return map;
        }

        private static Dictionary<uint, (int Slot, string Name)> BuildCrcLookup(bool isLegacy92)
        {
            int maxSlots = GetTotalSlotCount(isLegacy92);
            var map = new Dictionary<uint, (int Slot, string Name)>(maxSlots);
            for (int slot = 0; slot < maxSlots; slot++)
            {
                if (TryGetSlotAttributeName(slot, isLegacy92, out var name))
                {
                    uint crc = ComputeCrc32(name);
                    if (!map.ContainsKey(crc))
                    {
                        map[crc] = (slot, name);
                    }
                }
            }
            return map;
        }

        private static Dictionary<string, int> BuildNameLookup(bool isLegacy92)
        {
            int maxSlots = GetTotalSlotCount(isLegacy92);
            var map = new Dictionary<string, int>(maxSlots, StringComparer.Ordinal);
            for (int slot = 0; slot < maxSlots; slot++)
            {
                if (TryGetSlotAttributeName(slot, isLegacy92, out var name) && !map.ContainsKey(name))
                {
                    map[name] = slot;
                }
            }
            return map;
        }

        private static uint ComputeCrc32(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;

            int maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
            if (maxBytes <= 256)
            {
                Span<byte> buffer = stackalloc byte[256];
                int written = Encoding.UTF8.GetBytes(text.AsSpan(), buffer);
                return SevenZip.CRC.CalculateDigest(buffer.Slice(0, written));
            }

            int exactBytes = Encoding.UTF8.GetByteCount(text);
            byte[] rented = ArrayPool<byte>.Shared.Rent(exactBytes);
            try
            {
                int written = Encoding.UTF8.GetBytes(text.AsSpan(), rented.AsSpan(0, exactBytes));
                return SevenZip.CRC.CalculateDigest(rented.AsSpan(0, written));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }
}
