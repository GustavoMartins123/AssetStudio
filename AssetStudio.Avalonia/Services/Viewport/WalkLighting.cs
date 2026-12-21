#nullable enable
using System;
using System.Collections.Generic;

namespace AssetStudio.Avalonia.Services.Viewport;

internal static class WalkLighting
{
    internal const int MaxWalkCharacterLocalLights = 4;

    /// <summary>
    /// Zero-allocation collection of up to <see cref="MaxWalkCharacterLocalLights"/> strongest/nearest
    /// active Point or Spot scene lights affecting <paramref name="sampleWorldPos"/>.
    /// Writes packed <c>(pos.x, pos.y, pos.z, range)</c> and <c>(color.r, color.g, color.b)</c> directly into caller spans.
    /// </summary>
    internal static int CollectWalkCharacterLocalLights(
        System.Collections.Generic.IReadOnlyList<Scene3DLightInfo>? lights,
        System.Numerics.Vector3 sampleWorldPos,
        Span<float> outPosRange4,
        Span<float> outColor3)
    {
        if (lights == null || lights.Count == 0
            || outPosRange4.Length < MaxWalkCharacterLocalLights * 4
            || outColor3.Length < MaxWalkCharacterLocalLights * 3)
        {
            return 0;
        }

        Span<float> bestScores = stackalloc float[MaxWalkCharacterLocalLights];
        int count = 0;

        int totalLights = lights.Count;
        for (int i = 0; i < totalLights; i++)
        {
            var l = lights[i];
            if (l == null || !l.IsEnabled || !l.IsRealtimeContributor)
            {
                continue;
            }
            if (l.Kind != LightType.Point && l.Kind != LightType.Spot)
            {
                continue;
            }

            float range = l.Range;
            float intensity = l.Intensity;
            if (!float.IsFinite(range) || range <= 0.05f || !float.IsFinite(intensity) || intensity <= 1e-4f)
            {
                continue;
            }

            var pos = l.DirectionOrPositionRH;
            var col = l.ColorRgb;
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
                var spotDir = l.EffectiveDirectionRH;
                float sLenSq = spotDir.LengthSquared();
                if (sLenSq > 1e-6f)
                {
                    spotDir /= MathF.Sqrt(sLenSq);
                    float outerDeg = Math.Clamp(float.IsFinite(l.SpotAngle) ? l.SpotAngle : 45f, 2f, 178f);
                    float innerDeg = (float.IsFinite(l.InnerSpotAngle) && l.InnerSpotAngle > 0f)
                        ? MathF.Min(l.InnerSpotAngle, outerDeg)
                        : outerDeg * 0.72f;
                    float cosOuter = MathF.Cos(outerDeg * 0.5f * (MathF.PI / 180f));
                    float cosInner = MathF.Cos(Math.Clamp(innerDeg, 1f, 177f) * 0.5f * (MathF.PI / 180f));
                    float cosTheta = System.Numerics.Vector3.Dot(toSample / dist, spotDir);
                    if (cosTheta <= cosOuter)
                    {
                        continue;
                    }
                    spotFactor = cosInner > cosOuter + 1e-4f
                        ? Math.Clamp((cosTheta - cosOuter) / (cosInner - cosOuter), 0f, 1f)
                        : 1f;
                }
            }

            float effIntensity = Math.Clamp(intensity, 0f, 8f);
            float colR = Math.Clamp(col.X, 0f, 4f);
            float colG = Math.Clamp(col.Y, 0f, 4f);
            float colB = Math.Clamp(col.Z, 0f, 4f);
            float luma = colR * 0.2126f + colG * 0.7152f + colB * 0.0722f;
            if (luma <= 1e-4f)
            {
                continue;
            }

            float ratio = dist / range;
            float r2 = ratio * ratio;
            float win = Math.Clamp(1f - r2 * r2, 0f, 1f);
            float atten = (win * win) / (1f + distSq * 0.25f);
            float score = effIntensity * luma * atten * spotFactor;
            if (score <= 1e-5f)
            {
                continue;
            }

            if (count == MaxWalkCharacterLocalLights && score <= bestScores[MaxWalkCharacterLocalLights - 1])
            {
                continue;
            }

            int insertAt = count < MaxWalkCharacterLocalLights ? count : (MaxWalkCharacterLocalLights - 1);
            if (count < MaxWalkCharacterLocalLights)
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

            float scale = effIntensity * spotFactor;
            int cOff = insertAt * 3;
            outColor3[cOff + 0] = Math.Clamp(colR * scale, 0f, 3.5f);
            outColor3[cOff + 1] = Math.Clamp(colG * scale, 0f, 3.5f);
            outColor3[cOff + 2] = Math.Clamp(colB * scale, 0f, 3.5f);
        }

        return count;
    }

    internal static void ResolveWalkCharacterLighting(
        Scene3DPreviewSnapshot? snapshot, bool useSceneLights,
        out System.Numerics.Vector3 lightDir,
        out System.Numerics.Vector3 lightColor,
        out System.Numerics.Vector3 ambientSky,
        out System.Numerics.Vector3 ambientGround)
    {
        lightDir = System.Numerics.Vector3.Normalize(new System.Numerics.Vector3(0.45f, 0.80f, 0.40f));
        lightColor = new System.Numerics.Vector3(1.55f, 1.50f, 1.42f);
        ambientSky = new System.Numerics.Vector3(0.52f, 0.58f, 0.68f);
        ambientGround = new System.Numerics.Vector3(0.24f, 0.22f, 0.20f);

        if (snapshot == null || !useSceneLights)
        {
            return;
        }

        var lights = snapshot.SceneLights;
        Scene3DLightInfo? chosenDirLight = null;
        for (int i = 0; i < lights.Count; i++)
        {
            var l = lights[i];
            if (!l.IsEnabled || l.Kind != LightType.Directional) continue;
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
            if (d.LengthSquared() > 1e-6f)
            {
                lightDir = System.Numerics.Vector3.Normalize(d);
            }

            float intensity = float.IsFinite(chosenDirLight.Intensity) ? Math.Clamp(chosenDirLight.Intensity, 0.4f, 3.0f) : 1.2f;
            var c = chosenDirLight.ColorRgb;
            if (float.IsFinite(c.X) && float.IsFinite(c.Y) && float.IsFinite(c.Z) && (c.X + c.Y + c.Z) > 0.05f)
            {
                lightColor = new System.Numerics.Vector3(
                    Math.Clamp(c.X * intensity, 0.25f, 3.2f),
                    Math.Clamp(c.Y * intensity, 0.25f, 3.2f),
                    Math.Clamp(c.Z * intensity, 0.25f, 3.2f));
            }
        }

        var env = snapshot.Environment;
        if (env == null)
        {
            return;
        }

        float ambScale = float.IsFinite(env.AmbientIntensity) ? Math.Clamp(env.AmbientIntensity, 0.4f, 2.5f) : 1f;
        var sky = env.AmbientSkyColor * ambScale;
        if (float.IsFinite(sky.X) && float.IsFinite(sky.Y) && float.IsFinite(sky.Z) && (sky.X + sky.Y + sky.Z) > 0.05f)
        {
            ambientSky = new System.Numerics.Vector3(
                Math.Clamp(sky.X, 0.22f, 1.3f),
                Math.Clamp(sky.Y, 0.22f, 1.3f),
                Math.Clamp(sky.Z, 0.22f, 1.3f));
        }

        var ground = env.AmbientGroundColor * ambScale;
        if (float.IsFinite(ground.X) && float.IsFinite(ground.Y) && float.IsFinite(ground.Z) && (ground.X + ground.Y + ground.Z) > 0.02f)
        {
            ambientGround = new System.Numerics.Vector3(
                Math.Clamp(ground.X, 0.12f, 0.9f),
                Math.Clamp(ground.Y, 0.12f, 0.9f),
                Math.Clamp(ground.Z, 0.12f, 0.9f));
        }
    }
    internal static void ComputeDepthOcclusionCorridor(
        System.Numerics.Vector3 avatarFeet,
        System.Numerics.Vector3 cameraPos,
        out System.Numerics.Vector3 corridorCenter,
        out float corridorRadius)
    {
        var avatarCenter = avatarFeet + new System.Numerics.Vector3(0f, 0.85f, 0f);
        corridorCenter = (avatarCenter + cameraPos) * 0.5f;
        float halfCamToAvatarDist = System.Numerics.Vector3.Distance(avatarCenter, cameraPos) * 0.5f;
        corridorRadius = MathF.Max(10f, halfCamToAvatarDist + 6f);
    }
}
