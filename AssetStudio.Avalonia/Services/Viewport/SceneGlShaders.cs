#nullable enable
using System;

namespace AssetStudio.Avalonia.Services.Viewport;

internal static class SceneGlShaders
{
    internal const string vsScenePbrInstancedSource = @"
layout(location = 0) in vec3 vertexPosition;
layout(location = 1) in vec3 normalDirection;
layout(location = 2) in vec2 vertexTexCoord;
layout(location = 3) in vec4 aDebugAttr;
layout(location = 4) in vec4 iModelCol0;
layout(location = 5) in vec4 iModelCol1;
layout(location = 6) in vec4 iModelCol2;
layout(location = 7) in vec4 iModelCol3;
layout(location = 8) in vec4 iTint;
layout(location = 9) in vec4 iUvScaleOffset;
layout(location = 10) in vec4 iPbrParams;
layout(location = 11) in vec4 iEmissionAndMode;
uniform mat4 viewMatrix;
uniform mat4 projMatrix;
out vec3 vWorldPos;
out vec3 vWorldNormal;
out vec2 vTexCoord;
out vec4 vTint;
out vec4 vUvScaleOffset;
out vec4 vPbrParams;
out vec4 vEmissionAndMode;
out float vDetSign;
out vec4 vDebugAttr;
out vec3 vWorldTangentDebug;
void main()
{
	mat4 modelMat = mat4(iModelCol0, iModelCol1, iModelCol2, iModelCol3);
	vec4 worldPos = modelMat * vec4(vertexPosition, 1.0);
	gl_Position = projMatrix * viewMatrix * worldPos;
	vWorldPos = worldPos.xyz;
	mat3 m3 = mat3(modelMat);
	float det = determinant(m3);
	mat3 normalMat = abs(det) > 1e-8 ? transpose(inverse(m3)) : m3;
	vec3 wn = normalMat * normalDirection;
	vWorldNormal = length(wn) > 1e-5 ? normalize(wn) : vec3(0.0, 1.0, 0.0);
	vDetSign = det < 0.0 ? -1.0 : 1.0;
	vTexCoord = vec2(vertexTexCoord.x, 1.0 - vertexTexCoord.y);
	vTint = iTint;
	vUvScaleOffset = iUvScaleOffset;
	vPbrParams = iPbrParams;
	vEmissionAndMode = iEmissionAndMode;
	vDebugAttr = aDebugAttr;
	vec3 wt = m3 * aDebugAttr.xyz;
	vWorldTangentDebug = length(wt) > 1e-5 ? normalize(wt) : vec3(0.0);
}";

    internal const string fsScenePbrInstancedSource = @"
in vec3 vWorldPos;
in vec3 vWorldNormal;
in vec2 vTexCoord;
in vec4 vTint;
in vec4 vUvScaleOffset;
in vec4 vPbrParams;
in vec4 vEmissionAndMode;
in float vDetSign;
in vec4 vDebugAttr;
in vec3 vWorldTangentDebug;
uniform sampler2D uBaseMap;
uniform sampler2D uNormalMap;
uniform sampler2D uMaskMap;
uniform sampler2D uEmissionMap;
uniform int uHasTexture;
uniform int uAlphaTest;
uniform float uHasNormalMap;
uniform float uNormalScale;
uniform float uHasMaskMap;
uniform int uMaskPackingKind;
uniform float uHasEmissionMap;
uniform float uIsDoubleSided;
uniform float uIsToon;
uniform int uDisplayMode;
uniform int uMeshDebugMode;
uniform int uShadingMode;
uniform vec3 uKeyLightDir;
uniform vec3 uKeyLightColor;
uniform vec3 uFillLightDir;
uniform vec3 uFillLightColor;
uniform vec3 uAmbientColor;
uniform vec3 uCameraPos;
layout(location = 0) out vec4 outputColor;

const float SCENE_PI = 3.14159265359;

vec3 sceneSrgbToLinear(vec3 c)
{
	vec3 x = max(c, vec3(0.0));
	vec3 lo = x / 12.92;
	vec3 hi = pow(max((x + 0.055) / 1.055, vec3(0.0)), vec3(2.4));
	return mix(lo, hi, step(vec3(0.04045), x));
}

vec3 sceneLinearToSrgb(vec3 c)
{
	vec3 x = clamp(c, 0.0, 1.0);
	vec3 lo = x * 12.92;
	vec3 hi = 1.055 * pow(max(x, vec3(1e-6)), vec3(1.0 / 2.4)) - 0.055;
	return mix(lo, hi, step(vec3(0.0031308), x));
}

vec3 sceneAcesToneMap(vec3 x)
{
	return clamp((x * (2.51 * x + 0.03)) / max(x * (2.43 * x + 0.59) + 0.14, vec3(1e-5)), 0.0, 1.0);
}

vec3 scenePerturbNormal(vec3 N, vec3 worldPos, vec2 uv, vec3 mapN)
{
	vec3 dp1 = dFdx(worldPos);
	vec3 dp2 = dFdy(worldPos);
	vec2 duv1 = dFdx(uv);
	vec2 duv2 = dFdy(uv);
	vec3 dp2perp = cross(dp2, N);
	vec3 dp1perp = cross(N, dp1);
	vec3 T = dp2perp * duv1.x + dp1perp * duv2.x;
	vec3 B = dp2perp * duv1.y + dp1perp * duv2.y;
	float maxLenSq = max(dot(T, T), dot(B, B));
	if (maxLenSq < 1e-10)
	{
		return N;
	}
	float invmax = inversesqrt(maxLenSq);
	mat3 TBN = mat3(T * invmax, B * invmax, N);
	vec3 perturbed = TBN * mapN;
	return length(perturbed) > 1e-5 ? normalize(perturbed) : N;
}

float sceneDistGgx(float ndoth, float roughness)
{
	float a = roughness * roughness;
	float a2 = a * a;
	float d = ndoth * ndoth * (a2 - 1.0) + 1.0;
	return a2 / max(SCENE_PI * d * d, 1e-6);
}

float sceneGeomSmith(float ndotv, float ndotl, float roughness)
{
	float r = roughness + 1.0;
	float k = (r * r) * 0.125;
	float gv = ndotv / max(ndotv * (1.0 - k) + k, 1e-5);
	float gl = ndotl / max(ndotl * (1.0 - k) + k, 1e-5);
	return gv * gl;
}

vec3 sceneEvalLight(vec3 N, vec3 V, vec3 L, vec3 radiance, vec3 kdBase, vec3 f0, float roughness)
{
	float ndotl = max(dot(N, L), 0.0);
	if (ndotl <= 1e-5) return vec3(0.0);
	float ndotv = max(dot(N, V), 0.001);
	vec3 H = normalize(V + L);
	float ndoth = max(dot(N, H), 0.0);
	float vdoth = max(dot(V, H), 0.0);
	float D = sceneDistGgx(ndoth, roughness);
	float G = sceneGeomSmith(ndotv, ndotl, roughness);
	vec3 F = f0 + (1.0 - f0) * pow(clamp(1.0 - vdoth, 0.0, 1.0), 5.0);
	vec3 spec = (D * G * F) / max(4.0 * ndotv * ndotl, 0.0001);
	vec3 diff = (vec3(1.0) - F) * kdBase / SCENE_PI;
	return (diff + spec) * radiance * ndotl;
}

void main()
{
	vec2 uv = vec2(
		vTexCoord.x * vUvScaleOffset.x + vUvScaleOffset.z,
		1.0 - ((1.0 - vTexCoord.y) * vUvScaleOffset.y + vUvScaleOffset.w));

	vec3 albedo = sceneSrgbToLinear(vTint.rgb);
	float alpha = vTint.a;
	if (uHasTexture == 1)
	{
		vec4 texColor = texture(uBaseMap, uv);
		albedo *= sceneSrgbToLinear(texColor.rgb);
		alpha *= texColor.a;
	}

	float metallic = clamp(vPbrParams.x, 0.0, 1.0);
	float roughness = clamp(vPbrParams.y, 0.04, 1.0);
	float alphaCutoff = clamp(vPbrParams.z, 0.02, 0.98);
	int isUnlit = vPbrParams.w > 0.5 ? 1 : 0;
	int alphaMode = int(vEmissionAndMode.w + 0.5);

	float outAlpha = 1.0;
	if (alphaMode == 1)
	{
		if (alpha < alphaCutoff)
		{
			discard;
		}
		outAlpha = 1.0;
	}
	else if (uAlphaTest == 1 && alphaMode == 0)
	{
		if (alpha < max(alphaCutoff, 0.35))
		{
			discard;
		}
		outAlpha = 1.0;
	}
	else if (alphaMode == 2 || vTint.a < 0.99)
	{
		outAlpha = clamp(alpha, 0.0, 1.0);
	}

	float ao = 1.0;
	if (uHasMaskMap > 0.5)
	{
		vec4 mask = texture(uMaskMap, uv);
		if (uMaskPackingKind == 1)
		{
			metallic = clamp(mask.r, 0.0, 1.0);
			roughness = clamp(1.0 - mask.a, 0.04, 1.0);
		}
		else if (uMaskPackingKind == 2)
		{
			metallic = clamp(mask.r, 0.0, 1.0);
			ao = clamp(mask.g, 0.0, 1.0);
			roughness = clamp(1.0 - mask.a, 0.04, 1.0);
		}
		else if (uMaskPackingKind == 3)
		{
			roughness = clamp(mask.g, 0.04, 1.0);
			metallic = clamp(mask.b, 0.0, 1.0);
		}
		else if (uMaskPackingKind == 4)
		{
			ao = clamp(mask.g, 0.0, 1.0);
		}
	}

	if (uDisplayMode == 1)
	{
		vec3 diffuseAlbedo = albedo * (1.0 - metallic);
		outputColor = vec4(sceneLinearToSrgb(clamp(diffuseAlbedo, 0.0, 1.0)), outAlpha);
		return;
	}

	if (uDisplayMode == 5)
	{
		outputColor = vec4(sceneLinearToSrgb(clamp(albedo, 0.0, 1.0)), outAlpha);
		return;
	}

	if (uDisplayMode == 2)
	{
		vec3 wireColor = mix(sceneLinearToSrgb(clamp(albedo, 0.0, 1.0)), vec3(0.85, 0.92, 1.0), 0.35);
		outputColor = vec4(wireColor, outAlpha);
		return;
	}

	vec3 Ngeom = normalize(vWorldNormal);
	float facingSign = (gl_FrontFacing ? 1.0 : -1.0) * vDetSign;
	if (uIsDoubleSided > 0.5 && facingSign < 0.0)
	{
		Ngeom = -Ngeom;
	}
	vec3 N = Ngeom;

	if (uHasNormalMap > 0.5)
	{
		vec4 ns = texture(uNormalMap, uv);
		vec2 nxy = (ns.rg * 2.0 - 1.0) * uNormalScale;
		float nz = sqrt(max(0.001, 1.0 - min(0.999, dot(nxy, nxy))));
		N = scenePerturbNormal(N, vWorldPos, uv, normalize(vec3(nxy, nz)));
	}

	if (uDisplayMode == 3)
	{
		N = vec3(-N.x, N.y, N.z);
		outputColor = vec4(clamp(N * 0.5 + 0.5, 0.0, 1.0), outAlpha);
		return;
	}

	vec3 keyDir = length(uKeyLightDir) > 1e-5 ? normalize(uKeyLightDir) : normalize(vec3(0.50, 0.78, 0.38));

	if (uMeshDebugMode != 0)
	{
		if (uMeshDebugMode == 1)
		{
			outputColor = vec4(fract(vTexCoord.x), fract(1.0 - vTexCoord.y), 0.0, outAlpha);
			return;
		}
		else if (uMeshDebugMode == 2)
		{
			vec3 T = vWorldTangentDebug;
			if (length(T) < 0.1)
			{
				vec3 dp1 = dFdx(vWorldPos);
				vec3 dp2 = dFdy(vWorldPos);
				vec2 duv1 = dFdx(uv);
				vec2 duv2 = dFdy(uv);
				vec3 dp2perp = cross(dp2, Ngeom);
				vec3 dp1perp = cross(Ngeom, dp1);
				vec3 tDeriv = dp2perp * duv1.x + dp1perp * duv2.x;
				vec3 tOrtho = tDeriv - Ngeom * dot(Ngeom, tDeriv);
				float tOrthoLenSq = dot(tOrtho, tOrtho);
				if (tOrthoLenSq > 1e-8)
				{
					T = tOrtho * inversesqrt(tOrthoLenSq);
				}
				else
				{
					vec3 refAxis = abs(Ngeom.y) < 0.95 ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0);
					T = normalize(cross(refAxis, Ngeom));
				}
			}
			else
			{
				vec3 tOrtho = T - Ngeom * dot(Ngeom, T);
				float tOrthoLenSq = dot(tOrtho, tOrtho);
				if (tOrthoLenSq > 1e-8)
				{
					T = tOrtho * inversesqrt(tOrthoLenSq);
				}
				else
				{
					vec3 refAxis = abs(Ngeom.y) < 0.95 ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0);
					T = normalize(cross(refAxis, Ngeom));
				}
			}
			vec3 tUnity = vec3(-T.x, T.y, T.z);
			outputColor = vec4(clamp(tUnity * 0.5 + 0.5, 0.0, 1.0), outAlpha);
			return;
		}
		else if (uMeshDebugMode == 3)
		{
			float soft = 0.42 + 0.58 * max(dot(N, keyDir), 0.0);
			if (vDebugAttr.w > 0.01)
			{
				vec3 boneCol = clamp(vDebugAttr.rgb, 0.0, 1.0) * (0.58 + 0.42 * soft);
				outputColor = vec4(clamp(boneCol, 0.0, 1.0), outAlpha);
			}
			else
			{
				outputColor = vec4(vec3(0.22, 0.25, 0.30) * soft, outAlpha);
			}
			return;
		}
	}

	if (uDisplayMode == 4)
	{
		vec3 heatColor = vec3(0.18, 0.78, 0.42);
		if (uShadingMode == 1)
		{
			heatColor = vec3(0.20, 0.72, 0.95);
		}
		else if (uShadingMode == 2)
		{
			heatColor = vec3(0.95, 0.72, 0.18);
		}
		else if (uShadingMode == 3)
		{
			heatColor = vec3(0.92, 0.24, 0.44);
		}
		float softLight = 0.45 + 0.55 * max(dot(N, keyDir), 0.0);
		outputColor = vec4(clamp(heatColor * softLight, 0.0, 1.0), outAlpha);
		return;
	}

	vec3 emission = max(vEmissionAndMode.rgb, vec3(0.0));
	if (uHasEmissionMap > 0.5)
	{
		vec3 emTex = sceneSrgbToLinear(texture(uEmissionMap, uv).rgb);
		vec3 emScale = (emission.r + emission.g + emission.b) > 1e-4 ? emission : vec3(1.0);
		emission = emScale * emTex;
	}

	if (isUnlit == 1)
	{
		vec3 unlit = albedo + emission;
		outputColor = vec4(sceneLinearToSrgb(sceneAcesToneMap(unlit)), outAlpha);
		return;
	}

	vec3 toCam = uCameraPos - vWorldPos;
	vec3 V = length(toCam) > 1e-5 ? normalize(toCam) : vec3(0.0, 0.0, 1.0);

	if (uIsToon > 0.5)
	{
		float ndotl = dot(N, keyDir);
		float cel = smoothstep(0.02, 0.12, ndotl);
		vec3 keyTint = clamp(uKeyLightColor * 0.52 + vec3(0.45), vec3(0.45), vec3(1.35));
		vec3 shadowTint = clamp(uAmbientColor * 1.9 + uFillLightColor * 0.25, vec3(0.42), vec3(0.88));
		vec3 shadowAlbedo = albedo * shadowTint;
		vec3 litColor = mix(shadowAlbedo, albedo * keyTint, cel);
		float ndotvToon = max(dot(N, V), 0.0);
		float rim = pow(clamp(1.0 - ndotvToon, 0.0, 1.0), 3.2) * smoothstep(0.0, 0.45, ndotl + 0.35) * 0.22;
		vec3 toonHdr = litColor * ao + albedo * rim + emission;
		outputColor = vec4(sceneLinearToSrgb(sceneAcesToneMap(toonHdr)), outAlpha);
		return;
	}

	vec3 f0 = mix(vec3(0.04), albedo, metallic);
	vec3 kdBase = albedo * (1.0 - metallic);

	vec3 fillDir = length(uFillLightDir) > 1e-5 ? normalize(uFillLightDir) : normalize(vec3(-0.62, 0.45, -0.58));
	vec3 bounceDir = normalize(vec3(0.15, -0.85, -0.25));
	vec3 bounceColor = uAmbientColor * 0.72;

	vec3 direct = sceneEvalLight(N, V, keyDir, uKeyLightColor, kdBase, f0, roughness)
		+ sceneEvalLight(N, V, fillDir, uFillLightColor, kdBase, f0, roughness)
		+ sceneEvalLight(N, V, bounceDir, bounceColor, kdBase, f0, roughness);

	float ndotv = max(dot(N, V), 0.001);
	float hemi = N.y * 0.5 + 0.5;
	vec3 envDiff = mix(uAmbientColor * 0.60, uAmbientColor * 1.28, hemi);
	vec3 R = reflect(-V, N);
	float reflHemi = clamp(R.y * 0.5 + 0.5, 0.0, 1.0);
	float smoothFactor = 1.0 - roughness;
	vec3 envSpec = mix(uAmbientColor * 0.30, uAmbientColor * 1.55, reflHemi) * (smoothFactor * smoothFactor);
	float fresnelPow = pow(clamp(1.0 - ndotv, 0.0, 1.0), 5.0);
	vec3 fIbl = f0 + (max(vec3(smoothFactor * 0.5), f0) - f0) * fresnelPow;
	vec3 ambient = ((vec3(1.0) - fIbl) * kdBase * envDiff + fIbl * envSpec) * ao;

	vec3 hdr = ambient + direct + emission;
	outputColor = vec4(sceneLinearToSrgb(sceneAcesToneMap(hdr)), outAlpha);
}";

    internal const string vsSceneOverlayLinesSource = @"
layout(location = 0) in vec3 aPos;
layout(location = 1) in vec3 aColor;
uniform mat4 viewMatrix;
uniform mat4 projMatrix;
out vec3 vColor;
void main()
{
	gl_Position = projMatrix * viewMatrix * vec4(aPos, 1.0);
	vColor = aColor;
}";

    internal const string fsSceneOverlayLinesSource = @"
in vec3 vColor;
layout(location = 0) out vec4 outputColor;
void main()
{
	outputColor = vec4(vColor, 0.92);
}";

    internal const string vsSceneWalkAvatarSource = @"
layout(location = 0) in vec3 aPos;
layout(location = 1) in vec3 aNormal;
uniform mat4 modelMatrix;
uniform mat4 viewMatrix;
uniform mat4 projMatrix;
out vec3 vWorldNormal;
out float vDetSign;
void main()
{
	vec4 wp = modelMatrix * vec4(aPos, 1.0);
	gl_Position = projMatrix * viewMatrix * wp;
	mat3 m3 = mat3(modelMatrix);
	float det = determinant(m3);
	mat3 normalMat = abs(det) > 1e-8 ? transpose(inverse(m3)) : m3;
	vec3 wn = normalMat * aNormal;
	vWorldNormal = length(wn) > 1e-5 ? normalize(wn) : vec3(0.0, 1.0, 0.0);
	vDetSign = det < 0.0 ? -1.0 : 1.0;
}";

    internal const string fsSceneWalkAvatarSource = @"
in vec3 vWorldNormal;
in float vDetSign;
uniform vec3 uColor;
layout(location = 0) out vec4 outputColor;
void main()
{
	vec3 n = length(vWorldNormal) > 1e-5 ? normalize(vWorldNormal) : vec3(0.0, 1.0, 0.0);
	float facingSign = (gl_FrontFacing ? 1.0 : -1.0) * vDetSign;
	if (facingSign < 0.0)
	{
		n = -n;
	}
	float key = max(dot(n, normalize(vec3(0.45, 0.80, 0.40))), 0.0);
	float hemi = n.y * 0.5 + 0.5;
	vec3 shade = uColor * (0.36 + 0.52 * key + 0.18 * hemi);
	outputColor = vec4(clamp(shade, 0.0, 1.0), 0.96);
}";
}
