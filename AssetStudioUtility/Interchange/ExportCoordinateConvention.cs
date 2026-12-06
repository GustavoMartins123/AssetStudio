using System;
using System.Numerics;

namespace AssetStudio.Interchange
{
    public enum CoordinateHandedness
    {
        LeftHanded = 0,
        RightHanded = 1
    }

    public enum UpAxisKind
    {
        YUp = 0,
        ZUp = 1
    }

    public enum ExportUnitScale
    {
        Meters = 0,
        Centimeters = 1,
        Millimeters = 2
    }

    public readonly record struct FbxAxisMetadata(
        int UpAxis,
        int UpAxisSign,
        int FrontAxis,
        int FrontAxisSign,
        int CoordAxis,
        int CoordAxisSign,
        double UnitScaleFactor);

    /// <summary>
    /// Explicit, deterministic coordinate system, handedness, up-axis, and unit-scale conversion
    /// from Unity space (left-handed, Y-up, +Z forward, meters) to target 3D interchange formats.
    /// </summary>
    public sealed class ExportCoordinateConvention
    {
        /// <summary>
        /// Native Unity coordinate space (left-handed, Y-up, +Z forward, meters).
        /// </summary>
        public static ExportCoordinateConvention UnitySource { get; } = new(
            name: "Unity (LH, Y-Up, Meters)",
            handedness: CoordinateHandedness.LeftHanded,
            upAxis: UpAxisKind.YUp,
            unitScale: ExportUnitScale.Meters,
            additionalScale: 1f,
            applyUnitScaleToGeometry: true);

        /// <summary>
        /// glTF 2.0 / GLB canonical space (right-handed, Y-up, meters).
        /// Converts from Unity via X-axis reflection.
        /// </summary>
        public static ExportCoordinateConvention GltfRightHandedYUpMeters { get; } = new(
            name: "glTF 2.0 (RH, Y-Up, Meters)",
            handedness: CoordinateHandedness.RightHanded,
            upAxis: UpAxisKind.YUp,
            unitScale: ExportUnitScale.Meters,
            additionalScale: 1f,
            applyUnitScaleToGeometry: true);

        /// <summary>
        /// FBX right-handed Y-up in centimeters (standard Maya / Unity / Unreal Y-up interchange).
        /// Geometry remains in meters while FBX GlobalSettings.UnitScaleFactor is set to 100.0.
        /// </summary>
        public static ExportCoordinateConvention FbxRightHandedYUpCentimeters { get; } = new(
            name: "FBX (RH, Y-Up, Centimeters)",
            handedness: CoordinateHandedness.RightHanded,
            upAxis: UpAxisKind.YUp,
            unitScale: ExportUnitScale.Centimeters,
            additionalScale: 1f,
            applyUnitScaleToGeometry: false);

        /// <summary>
        /// FBX right-handed Y-up in meters (FBX GlobalSettings.UnitScaleFactor = 1.0).
        /// </summary>
        public static ExportCoordinateConvention FbxRightHandedYUpMeters { get; } = new(
            name: "FBX (RH, Y-Up, Meters)",
            handedness: CoordinateHandedness.RightHanded,
            upAxis: UpAxisKind.YUp,
            unitScale: ExportUnitScale.Meters,
            additionalScale: 1f,
            applyUnitScaleToGeometry: false);

        /// <summary>
        /// FBX right-handed Z-up in centimeters (standard Blender / 3ds Max / Unreal Z-up interchange).
        /// </summary>
        public static ExportCoordinateConvention FbxRightHandedZUpCentimeters { get; } = new(
            name: "FBX (RH, Z-Up, Centimeters)",
            handedness: CoordinateHandedness.RightHanded,
            upAxis: UpAxisKind.ZUp,
            unitScale: ExportUnitScale.Centimeters,
            additionalScale: 1f,
            applyUnitScaleToGeometry: false);

        /// <summary>
        /// FBX right-handed Z-up in meters (FBX GlobalSettings.UnitScaleFactor = 1.0).
        /// </summary>
        public static ExportCoordinateConvention FbxRightHandedZUpMeters { get; } = new(
            name: "FBX (RH, Z-Up, Meters)",
            handedness: CoordinateHandedness.RightHanded,
            upAxis: UpAxisKind.ZUp,
            unitScale: ExportUnitScale.Meters,
            additionalScale: 1f,
            applyUnitScaleToGeometry: false);

        public string Name { get; }
        public CoordinateHandedness Handedness { get; }
        public UpAxisKind UpAxis { get; }
        public ExportUnitScale UnitScale { get; }
        public float AdditionalScale { get; }
        public bool ApplyUnitScaleToGeometry { get; }

        /// <summary>
        /// Orthonormal basis transform matrix (row-vector convention: v' = v * BasisMatrix)
        /// mapping Unity (LH, Y-up) vectors into this target convention.
        /// </summary>
        public System.Numerics.Matrix4x4 BasisMatrix { get; }

        /// <summary>
        /// Inverse of <see cref="BasisMatrix"/> (equal to its transpose since BasisMatrix is orthogonal).
        /// </summary>
        public System.Numerics.Matrix4x4 InverseBasisMatrix { get; }

        /// <summary>
        /// True when the conversion reverses handedness (det(BasisMatrix) &lt; 0),
        /// requiring triangle winding flip and tangent W-sign negation.
        /// </summary>
        public bool IsHandednessFlipped { get; }

        /// <summary>
        /// Scale multiplier from Unity meters to the target <see cref="UnitScale"/>.
        /// Meters = 1, Centimeters = 100, Millimeters = 1000.
        /// </summary>
        public float UnitMetersToTargetFactor { get; }

        /// <summary>
        /// Effective position scale applied to vertex/translation coordinates.
        /// </summary>
        public float EffectivePositionScale { get; }

        public ExportCoordinateConvention(
            string name,
            CoordinateHandedness handedness,
            UpAxisKind upAxis,
            ExportUnitScale unitScale,
            float additionalScale = 1f,
            bool applyUnitScaleToGeometry = true)
        {
            Name = string.IsNullOrWhiteSpace(name) ? $"{handedness}_{upAxis}_{unitScale}" : name;
            Handedness = handedness;
            UpAxis = upAxis;
            UnitScale = unitScale;
            AdditionalScale = float.IsFinite(additionalScale) && additionalScale > 0f ? additionalScale : 1f;
            ApplyUnitScaleToGeometry = applyUnitScaleToGeometry;

            UnitMetersToTargetFactor = unitScale switch
            {
                ExportUnitScale.Centimeters => 100f,
                ExportUnitScale.Millimeters => 1000f,
                _ => 1f
            };

            EffectivePositionScale = ApplyUnitScaleToGeometry
                ? UnitMetersToTargetFactor * AdditionalScale
                : AdditionalScale;

            // Step 1: Handedness conversion from Unity LH to RH uses X reflection: (x, y, z) -> (-x, y, z).
            var handMat = handedness == CoordinateHandedness.RightHanded
                ? new System.Numerics.Matrix4x4(
                    -1f, 0f, 0f, 0f,
                     0f, 1f, 0f, 0f,
                     0f, 0f, 1f, 0f,
                     0f, 0f, 0f, 1f)
                : System.Numerics.Matrix4x4.Identity;

            // Step 2: Up-axis rotation from Y-up to Z-up: +90 deg around X in RH maps:
            // (x, y, z) -> (x, -z, y) so +Y (up) maps to +Z (up), +Z (forward) maps to -Y (forward), det = +1.
            var upMat = upAxis == UpAxisKind.ZUp
                ? new System.Numerics.Matrix4x4(
                    1f,  0f, 0f, 0f,
                    0f,  0f, 1f, 0f,
                    0f, -1f, 0f, 0f,
                    0f,  0f, 0f, 1f)
                : System.Numerics.Matrix4x4.Identity;

            BasisMatrix = handMat * upMat;
            InverseBasisMatrix = System.Numerics.Matrix4x4.Transpose(BasisMatrix);
            IsHandednessFlipped = BasisMatrix.GetDeterminant() < 0f;
        }

        public ExportCoordinateConvention WithScale(float scale)
        {
            return new ExportCoordinateConvention(
                Name,
                Handedness,
                UpAxis,
                UnitScale,
                scale,
                ApplyUnitScaleToGeometry);
        }

        public System.Numerics.Vector3 ConvertPosition(System.Numerics.Vector3 unityPosition)
        {
            var rotated = System.Numerics.Vector3.Transform(SanitizeVector3(unityPosition), BasisMatrix);
            return rotated * EffectivePositionScale;
        }

        public System.Numerics.Vector3 ConvertPositionUnscaled(System.Numerics.Vector3 unityPosition)
        {
            return System.Numerics.Vector3.Transform(SanitizeVector3(unityPosition), BasisMatrix);
        }

        public System.Numerics.Vector3 ConvertNormal(System.Numerics.Vector3 unityNormal)
        {
            var transformed = System.Numerics.Vector3.TransformNormal(SanitizeVector3(unityNormal), BasisMatrix);
            return NormalizeSafe(transformed, UpAxis == UpAxisKind.ZUp ? System.Numerics.Vector3.UnitZ : System.Numerics.Vector3.UnitY);
        }

        public System.Numerics.Vector3 ConvertDirection(System.Numerics.Vector3 unityDirection)
        {
            return System.Numerics.Vector3.TransformNormal(SanitizeVector3(unityDirection), BasisMatrix);
        }

        public System.Numerics.Vector4 ConvertTangent(System.Numerics.Vector4 unityTangent)
        {
            var xyz = new System.Numerics.Vector3(
                SanitizeFloat(unityTangent.X),
                SanitizeFloat(unityTangent.Y),
                SanitizeFloat(unityTangent.Z));
            var transformed = NormalizeSafe(
                System.Numerics.Vector3.TransformNormal(xyz, BasisMatrix),
                System.Numerics.Vector3.UnitX);
            float w = SanitizeFloat(unityTangent.W, 1f) < 0f ? -1f : 1f;
            if (IsHandednessFlipped)
            {
                w = -w;
            }
            return new System.Numerics.Vector4(transformed.X, transformed.Y, transformed.Z, w);
        }

        public System.Numerics.Quaternion ConvertQuaternion(System.Numerics.Quaternion unityRotation)
        {
            var q = NormalizeSafe(unityRotation);
            // Similarity transform on rotation matrix: R' = B^-1 * R * B (row-vector convention: v' = v * B => v' * R' = v * R * B => R' = B^-1 * R * B).
            var rotMat = System.Numerics.Matrix4x4.CreateFromQuaternion(q);
            var convertedMat = InverseBasisMatrix * rotMat * BasisMatrix;
            return NormalizeSafe(System.Numerics.Quaternion.CreateFromRotationMatrix(convertedMat));
        }

        /// <summary>
        /// Converts a row-vector TRS matrix from Unity space to this convention.
        /// Satisfies: ConvertPosition(Transform(v, M_unity)) == Transform(ConvertPosition(v), ConvertMatrix(M_unity)).
        /// </summary>
        public System.Numerics.Matrix4x4 ConvertMatrix(System.Numerics.Matrix4x4 unityRowMatrix)
        {
            var converted = InverseBasisMatrix * unityRowMatrix * BasisMatrix;
            converted.M41 = SanitizeFloat(converted.M41 * EffectivePositionScale);
            converted.M42 = SanitizeFloat(converted.M42 * EffectivePositionScale);
            converted.M43 = SanitizeFloat(converted.M43 * EffectivePositionScale);
            converted.M44 = 1f;
            return converted;
        }

        /// <summary>
        /// Converts a skinning inverse-bind-pose matrix from Unity space to this convention.
        /// Preserves the skinning invariant:
        /// Transform(ConvertPosition(v), ConvertBindPose(B)) == ConvertPosition(Transform(v, B)).
        /// </summary>
        public System.Numerics.Matrix4x4 ConvertBindPose(System.Numerics.Matrix4x4 unityBindPoseRowMatrix)
        {
            var converted = InverseBasisMatrix * unityBindPoseRowMatrix * BasisMatrix;
            converted.M41 = SanitizeFloat(converted.M41 * EffectivePositionScale);
            converted.M42 = SanitizeFloat(converted.M42 * EffectivePositionScale);
            converted.M43 = SanitizeFloat(converted.M43 * EffectivePositionScale);
            converted.M44 = 1f;
            return converted;
        }

        /// <summary>
        /// Converts triangle indices, swapping winding order when handedness flips.
        /// </summary>
        public (int I0, int I1, int I2) ConvertTriangleWinding(int i0, int i1, int i2)
        {
            return IsHandednessFlipped ? (i0, i2, i1) : (i0, i1, i2);
        }

        /// <summary>
        /// Converts Unity bottom-left UV coordinates to target convention (flipping V for top-left formats like glTF).
        /// </summary>
        public static System.Numerics.Vector2 ConvertUv(System.Numerics.Vector2 unityUv, bool flipV)
        {
            float u = SanitizeFloat(unityUv.X);
            float v = SanitizeFloat(flipV ? 1f - unityUv.Y : unityUv.Y);
            return new System.Numerics.Vector2(u, v);
        }

        /// <summary>
        /// Returns FBX GlobalSettings axis and unit scale metadata for this convention.
        /// </summary>
        public FbxAxisMetadata GetFbxAxisMetadata()
        {
            double unitScaleFactor = UnitScale switch
            {
                ExportUnitScale.Centimeters => 100.0 * AdditionalScale,
                ExportUnitScale.Millimeters => 1000.0 * AdditionalScale,
                _ => 1.0 * AdditionalScale
            };

            if (UpAxis == UpAxisKind.ZUp)
            {
                // Right-handed Z-up (Blender / 3ds Max FBX convention):
                // Up = +Z (2, +1), Front = -Y (1, -1), Coord = +X (0, +1).
                return new FbxAxisMetadata(
                    UpAxis: 2,
                    UpAxisSign: 1,
                    FrontAxis: 1,
                    FrontAxisSign: -1,
                    CoordAxis: 0,
                    CoordAxisSign: 1,
                    UnitScaleFactor: unitScaleFactor);
            }

            // Right-handed Y-up (Autodesk / Maya / Unity FBX convention):
            // Up = +Y (1, +1), Front = +Z (2, +1), Coord = +X (0, +1).
            return new FbxAxisMetadata(
                UpAxis: 1,
                UpAxisSign: 1,
                FrontAxis: 2,
                FrontAxisSign: 1,
                CoordAxis: 0,
                CoordAxisSign: 1,
                UnitScaleFactor: unitScaleFactor);
        }

        /// <summary>
        /// Returns the relative rotation matrix from AssetStudio's canonical IImported space
        /// (right-handed, Y-up, meters) into this convention's up-axis.
        /// </summary>
        public System.Numerics.Matrix4x4 GetBasisFromImportedRhYUp()
        {
            if (UpAxis == UpAxisKind.ZUp)
            {
                return new System.Numerics.Matrix4x4(
                    1f,  0f, 0f, 0f,
                    0f,  0f, 1f, 0f,
                    0f, -1f, 0f, 0f,
                    0f,  0f, 0f, 1f);
            }

            return System.Numerics.Matrix4x4.Identity;
        }

        private static float SanitizeFloat(float value, float fallback = 0f)
        {
            return float.IsFinite(value) ? value : fallback;
        }

        private static System.Numerics.Vector3 SanitizeVector3(System.Numerics.Vector3 v)
        {
            return new System.Numerics.Vector3(
                SanitizeFloat(v.X),
                SanitizeFloat(v.Y),
                SanitizeFloat(v.Z));
        }

        private static System.Numerics.Vector3 NormalizeSafe(System.Numerics.Vector3 v, System.Numerics.Vector3 fallback)
        {
            float lenSq = v.LengthSquared();
            if (!float.IsFinite(lenSq) || lenSq <= 1e-12f)
            {
                return fallback;
            }
            return v / MathF.Sqrt(lenSq);
        }

        private static System.Numerics.Quaternion NormalizeSafe(System.Numerics.Quaternion q)
        {
            float lenSq = q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W;
            if (!float.IsFinite(lenSq) || lenSq <= 1e-12f)
            {
                return System.Numerics.Quaternion.Identity;
            }
            float inv = 1f / MathF.Sqrt(lenSq);
            var normalized = new System.Numerics.Quaternion(q.X * inv, q.Y * inv, q.Z * inv, q.W * inv);
            // Canonicalize quaternion hemisphere so q and -q produce identical output.
            if (normalized.W < 0f)
            {
                normalized = new System.Numerics.Quaternion(-normalized.X, -normalized.Y, -normalized.Z, -normalized.W);
            }
            return normalized;
        }
    }
}
