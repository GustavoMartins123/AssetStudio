#nullable enable
using System;
using System.Collections.Generic;
using NumericsVector3 = System.Numerics.Vector3;

namespace AssetStudio.Avalonia.Services.Viewport;

internal static class WalkLighting
{
    private static float SrgbChannelToLinear(float c)
    {
        if (!float.IsFinite(c) || c <= 0f)
        {
            return 0f;
        }
        return c <= 0.04045f ? (c / 12.92f) : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
    }

    private static NumericsVector3 SrgbToLinear(NumericsVector3 srgb) => new(
        SrgbChannelToLinear(srgb.X),
        SrgbChannelToLinear(srgb.Y),
        SrgbChannelToLinear(srgb.Z));

    private static bool TryComputeSpotParams(
        Scene3DLightInfo light,
        out NumericsVector3 spotDirToLightRH,
        out float cosOuter,
        out float invCosRange)
    {
        spotDirToLightRH = NumericsVector3.UnitY;
        cosOuter = -1f;
        invCosRange = 0f;
        if (light.Kind != LightType.Spot)
        {
            return true;
        }

        var rawDir = light.EffectiveDirectionRH;
        float sLenSq = rawDir.LengthSquared();
        if (sLenSq <= 1e-8f)
        {
            return true;
        }

        spotDirToLightRH = -rawDir / MathF.Sqrt(sLenSq);
        float outerDeg = Math.Clamp(float.IsFinite(light.SpotAngle) ? light.SpotAngle : 45f, 0.1f, 179.9f);
        float innerDeg = (float.IsFinite(light.InnerSpotAngle) && light.InnerSpotAngle > 0f)
            ? MathF.Min(light.InnerSpotAngle, outerDeg)
            : outerDeg * 0.72f;
        cosOuter = MathF.Cos(outerDeg * 0.5f * (MathF.PI / 180f));
        float cosInner = MathF.Cos(Math.Clamp(innerDeg, 0f, outerDeg) * 0.5f * (MathF.PI / 180f));
        invCosRange = cosInner > cosOuter + 1e-6f ? (1f / (cosInner - cosOuter)) : 0f;
        return true;
    }

    internal static int CollectWalkCharacterLocalLights(
        IReadOnlyList<Scene3DLightInfo>? lights,
        NumericsVector3 sampleWorldPos,
        List<Scene3DWalkAvatarLocalLight> outLights,
        uint avatarLayerMask = uint.MaxValue)
    {
        outLights.Clear();
        if (lights == null || lights.Count == 0 || avatarLayerMask == 0u)
        {
            return 0;
        }

        int totalLights = lights.Count;
        for (int i = 0; i < totalLights; i++)
        {
            var l = lights[i];
            if (l == null || !l.IsEnabled || !l.IsRealtimeContributor)
            {
                continue;
            }
            if ((l.CullingMask & avatarLayerMask) == 0u)
            {
                continue;
            }
            if (l.Kind != LightType.Point && l.Kind != LightType.Spot)
            {
                continue;
            }

            float range = l.Range;
            float intensity = l.Intensity;
            if (!float.IsFinite(range) || range <= 0f || !float.IsFinite(intensity) || intensity <= 0f)
            {
                continue;
            }

            var pos = l.DirectionOrPositionRH;
            var col = l.EffectiveColorLinear;
            if (!float.IsFinite(pos.X) || !float.IsFinite(pos.Y) || !float.IsFinite(pos.Z)
                || !float.IsFinite(col.X) || !float.IsFinite(col.Y) || !float.IsFinite(col.Z))
            {
                continue;
            }

            var toSample = sampleWorldPos - pos;
            float distSq = toSample.LengthSquared();
            if (distSq >= range * range)
            {
                continue;
            }

            var radiance = new NumericsVector3(
                MathF.Max(0f, col.X * intensity),
                MathF.Max(0f, col.Y * intensity),
                MathF.Max(0f, col.Z * intensity));
            if (radiance.LengthSquared() <= 1e-12f)
            {
                continue;
            }

            TryComputeSpotParams(l, out var spotDirToLightRH, out float cosOuter, out float invCosRange);
            if (l.Kind == LightType.Spot && distSq > 1e-8f)
            {
                float cosTheta = NumericsVector3.Dot(-toSample / MathF.Sqrt(distSq), spotDirToLightRH);
                if (cosTheta <= cosOuter)
                {
                    continue;
                }
            }

            outLights.Add(new Scene3DWalkAvatarLocalLight(
                PositionLH: new NumericsVector3(-pos.X, pos.Y, pos.Z),
                Range: range,
                Color: radiance,
                Kind: l.Kind,
                DirectionToLightLH: new NumericsVector3(-spotDirToLightRH.X, spotDirToLightRH.Y, spotDirToLightRH.Z),
                CosOuter: cosOuter,
                InvCosRange: invCosRange));
        }

        return outLights.Count;
    }

    internal static int CollectWalkCharacterLocalLights(
        IReadOnlyList<Scene3DLightInfo>? lights,
        NumericsVector3 sampleWorldPos,
        Span<float> outPosRange4,
        Span<float> outColor3,
        uint avatarLayerMask = uint.MaxValue)
    {
        int capacity = Math.Min(outPosRange4.Length / 4, outColor3.Length / 3);
        if (lights == null || lights.Count == 0 || capacity <= 0 || avatarLayerMask == 0u)
        {
            return 0;
        }

        float[]? rentedScores = capacity > 64 ? System.Buffers.ArrayPool<float>.Shared.Rent(capacity) : null;
        Span<float> bestScores = rentedScores != null ? rentedScores.AsSpan(0, capacity) : stackalloc float[capacity];
        try
        {
            int count = 0;
            int totalLights = lights.Count;
            for (int i = 0; i < totalLights; i++)
            {
                var l = lights[i];
                if (l == null || !l.IsEnabled || !l.IsRealtimeContributor)
                {
                    continue;
                }
                if ((l.CullingMask & avatarLayerMask) == 0u)
                {
                    continue;
                }
                if (l.Kind != LightType.Point && l.Kind != LightType.Spot)
                {
                    continue;
                }

                float range = l.Range;
                float intensity = l.Intensity;
                if (!float.IsFinite(range) || range <= 0f || !float.IsFinite(intensity) || intensity <= 0f)
                {
                    continue;
                }

                var pos = l.DirectionOrPositionRH;
                var col = l.EffectiveColorLinear;
                if (!float.IsFinite(pos.X) || !float.IsFinite(pos.Y) || !float.IsFinite(pos.Z)
                    || !float.IsFinite(col.X) || !float.IsFinite(col.Y) || !float.IsFinite(col.Z))
                {
                    continue;
                }

                var toSample = sampleWorldPos - pos;
                float distSq = toSample.LengthSquared();
                if (distSq >= range * range)
                {
                    continue;
                }

                float dist = MathF.Sqrt(MathF.Max(distSq, 1e-8f));
                float spotFactor = 1f;
                if (l.Kind == LightType.Spot && dist > 1e-4f)
                {
                    TryComputeSpotParams(l, out var spotDirToLightRH, out float cosOuter, out float invCosRange);
                    float cosTheta = NumericsVector3.Dot(-toSample / dist, spotDirToLightRH);
                    if (cosTheta <= cosOuter)
                    {
                        continue;
                    }
                    spotFactor = invCosRange > 0f ? Math.Clamp((cosTheta - cosOuter) * invCosRange, 0f, 1f) : 1f;
                }

                float colR = MathF.Max(0f, col.X);
                float colG = MathF.Max(0f, col.Y);
                float colB = MathF.Max(0f, col.Z);
                float luma = colR * 0.2126f + colG * 0.7152f + colB * 0.0722f;
                if (luma <= 1e-6f)
                {
                    continue;
                }

                float ratio = dist / range;
                float r2 = ratio * ratio;
                float win = Math.Clamp(1f - r2 * r2, 0f, 1f);
                float atten = (win * win) / MathF.Max(distSq, 0.01f);
                float score = intensity * luma * atten * spotFactor;
                if (score <= 1e-8f)
                {
                    continue;
                }

                if (count == capacity && score <= bestScores[capacity - 1])
                {
                    continue;
                }

                int insertAt = count < capacity ? count : (capacity - 1);
                if (count < capacity)
                {
                    count++;
                }

                while (insertAt > 0 && score > bestScores[insertAt - 1])
                {
                    bestScores[insertAt] = bestScores[insertAt - 1];

                    int dst4 = insertAt * 4;
                    int src4 = (insertAt - 1) * 4;
                    outPosRange4[dst4 + 0] = outPosRange4[src4 + 0];
                    outPosRange4[dst4 + 1] = outPosRange4[src4 + 1];
                    outPosRange4[dst4 + 2] = outPosRange4[src4 + 2];
                    outPosRange4[dst4 + 3] = outPosRange4[src4 + 3];

                    int dst3 = insertAt * 3;
                    int src3 = (insertAt - 1) * 3;
                    outColor3[dst3 + 0] = outColor3[src3 + 0];
                    outColor3[dst3 + 1] = outColor3[src3 + 1];
                    outColor3[dst3 + 2] = outColor3[src3 + 2];

                    insertAt--;
                }

                bestScores[insertAt] = score;
                int pOff = insertAt * 4;
                outPosRange4[pOff + 0] = pos.X;
                outPosRange4[pOff + 1] = pos.Y;
                outPosRange4[pOff + 2] = pos.Z;
                outPosRange4[pOff + 3] = range;

                float scale = intensity * spotFactor;
                int cOff = insertAt * 3;
                outColor3[cOff + 0] = colR * scale;
                outColor3[cOff + 1] = colG * scale;
                outColor3[cOff + 2] = colB * scale;
            }

            return count;
        }
        finally
        {
            if (rentedScores != null)
            {
                System.Buffers.ArrayPool<float>.Shared.Return(rentedScores);
            }
        }
    }

    internal static void ResolveWalkCharacterLighting(
        Scene3DPreviewSnapshot? snapshot,
        bool useSceneLights,
        out NumericsVector3 lightDir,
        out NumericsVector3 lightColor,
        out NumericsVector3 ambientSky,
        out NumericsVector3 ambientGround,
        uint avatarLayerMask = uint.MaxValue)
        => ResolveWalkCharacterLighting(
            snapshot,
            useSceneLights,
            out lightDir,
            out lightColor,
            out ambientSky,
            out _,
            out ambientGround,
            avatarLayerMask);

    internal static void ResolveWalkCharacterLighting(
        Scene3DPreviewSnapshot? snapshot,
        bool useSceneLights,
        out NumericsVector3 lightDir,
        out NumericsVector3 lightColor,
        out NumericsVector3 ambientSky,
        out NumericsVector3 ambientEquator,
        out NumericsVector3 ambientGround,
        uint avatarLayerMask = uint.MaxValue)
    {
        lightDir = NumericsVector3.Normalize(new NumericsVector3(0.45f, 0.80f, 0.40f));
        lightColor = new NumericsVector3(1.55f, 1.50f, 1.42f);
        ambientSky = new NumericsVector3(0.52f, 0.58f, 0.68f);
        ambientEquator = new NumericsVector3(0.38f, 0.40f, 0.44f);
        ambientGround = new NumericsVector3(0.24f, 0.22f, 0.20f);

        if (snapshot == null || !useSceneLights)
        {
            return;
        }

        var lights = snapshot.SceneLights;
        Scene3DLightInfo? chosenDirLight = null;
        for (int i = 0; i < lights.Count; i++)
        {
            var l = lights[i];
            if (l == null || !l.IsEnabled || !l.IsRealtimeContributor || l.Kind != LightType.Directional)
            {
                continue;
            }
            if ((l.CullingMask & avatarLayerMask) == 0u)
            {
                continue;
            }
            chosenDirLight ??= l;
            if (l.IsSun)
            {
                chosenDirLight = l;
                break;
            }
        }

        if (chosenDirLight != null)
        {
            var d = -chosenDirLight.EffectiveDirectionRH;
            if (d.LengthSquared() > 1e-8f)
            {
                lightDir = NumericsVector3.Normalize(d);
            }

            float intensity = float.IsFinite(chosenDirLight.Intensity) ? MathF.Max(0f, chosenDirLight.Intensity) : 0f;
            var c = chosenDirLight.EffectiveColorLinear;
            if (float.IsFinite(c.X) && float.IsFinite(c.Y) && float.IsFinite(c.Z))
            {
                lightColor = new NumericsVector3(
                    MathF.Max(0f, c.X * intensity),
                    MathF.Max(0f, c.Y * intensity),
                    MathF.Max(0f, c.Z * intensity));
            }
        }
        else if (lights.Count > 0)
        {
            // No realtime directional light affects this layer mask (e.g., baked-only sun).
            lightColor = NumericsVector3.Zero;
        }

        var env = snapshot.Environment;
        if (env == null)
        {
            return;
        }

        float ambScale = float.IsFinite(env.AmbientIntensity) ? MathF.Max(0f, env.AmbientIntensity) : 1f;
        var skyLin = SrgbToLinear(env.AmbientSkyColor) * ambScale;
        if (float.IsFinite(skyLin.X) && float.IsFinite(skyLin.Y) && float.IsFinite(skyLin.Z))
        {
            ambientSky = skyLin;
        }

        var eqLin = SrgbToLinear(env.AmbientEquatorColor) * ambScale;
        if (float.IsFinite(eqLin.X) && float.IsFinite(eqLin.Y) && float.IsFinite(eqLin.Z))
        {
            ambientEquator = eqLin;
        }

        var groundLin = SrgbToLinear(env.AmbientGroundColor) * ambScale;
        if (float.IsFinite(groundLin.X) && float.IsFinite(groundLin.Y) && float.IsFinite(groundLin.Z))
        {
            ambientGround = groundLin;
        }
    }

    internal static void ComputeDepthOcclusionCorridor(
        NumericsVector3 avatarFeet,
        NumericsVector3 cameraPos,
        out NumericsVector3 corridorCenter,
        out float corridorRadius)
    {
        var avatarCenter = avatarFeet + new NumericsVector3(0f, 0.85f, 0f);
        corridorCenter = (avatarCenter + cameraPos) * 0.5f;
        float halfCamToAvatarDist = NumericsVector3.Distance(avatarCenter, cameraPos) * 0.5f;
        corridorRadius = MathF.Max(10f, halfCamToAvatarDist + 6f);
    }
}
