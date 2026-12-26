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
layout(location = 12) in vec4 aTangent;
layout(location = 13) in vec2 aTexCoord1;
uniform mat4 viewMatrix;
uniform mat4 projMatrix;
uniform int uHasUv1;
out vec3 vWorldPos;
out vec4 vWorldNormal;
out vec4 vTexCoords;
out vec4 vTint;
out vec4 vUvScaleOffset;
out vec4 vPbrParams;
out vec4 vEmissionAndMode;
out vec4 vDebugAttr;
out vec3 vWorldTangentDebug;
out vec4 vWorldTangent;
out vec3 vNormalMat0;
out vec3 vNormalMat1;
out vec3 vNormalMat2;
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
	float detSign = det < 0.0 ? -1.0 : 1.0;
	vWorldNormal = vec4(length(wn) > 1e-5 ? normalize(wn) : vec3(0.0, 1.0, 0.0), detSign);
	vNormalMat0 = normalMat[0];
	vNormalMat1 = normalMat[1];
	vNormalMat2 = normalMat[2];
	vec2 uv0 = vec2(vertexTexCoord.x, 1.0 - vertexTexCoord.y);
	vec2 uv1 = uHasUv1 != 0 ? vec2(aTexCoord1.x, 1.0 - aTexCoord1.y) : uv0;
	vTexCoords = vec4(uv0, uv1);
	vTint = iTint;
	vUvScaleOffset = iUvScaleOffset;
	vPbrParams = iPbrParams;
	vEmissionAndMode = iEmissionAndMode;
	vDebugAttr = aDebugAttr;
	vec3 wtDebug = m3 * aDebugAttr.xyz;
	vWorldTangentDebug = length(wtDebug) > 1e-5 ? normalize(wtDebug) : vec3(0.0);
	vec3 wt = m3 * aTangent.xyz;
	float wtLen = length(wt);
	float handedness = abs(aTangent.w) > 1e-5 ? (aTangent.w < 0.0 ? -1.0 : 1.0) : 1.0;
	vWorldTangent = wtLen > 1e-5 ? vec4(wt / wtLen, handedness * detSign) : vec4(0.0);
}";

    internal const string fsScenePbrInstancedSource = @"
in vec3 vWorldPos;
in vec4 vWorldNormal;
in vec4 vTexCoords;
in vec4 vTint;
in vec4 vUvScaleOffset;
in vec4 vPbrParams;
in vec4 vEmissionAndMode;
in vec4 vDebugAttr;
in vec3 vWorldTangentDebug;
in vec4 vWorldTangent;
in vec3 vNormalMat0;
in vec3 vNormalMat1;
in vec3 vNormalMat2;
uniform sampler2D uBaseMap;
uniform sampler2D uNormalMap;
uniform sampler2D uMaskMap;
uniform sampler2D uEmissionMap;
uniform sampler2D uDetailAlbedoMap;
uniform sampler2D uDetailNormalMap;
uniform sampler2D uHeightMap;
uniform int uHasTexture;
uniform int uAlphaTest;
uniform int uBaseIsSrgbTex;
uniform int uMaskIsSrgbTex;
uniform int uEmissionIsSrgbTex;
uniform int uDetailAlbedoIsSrgbTex;
uniform float uHasNormalMap;
uniform float uNormalScale;
uniform int uNormalEncoding;
uniform int uNormalFlipGreen;
uniform float uHasMaskMap;
uniform int uMaskPackingKind;
uniform float uHasEmissionMap;
uniform float uHasDetailAlbedoMap;
uniform float uDetailAlbedoScale;
uniform float uHasDetailNormalMap;
uniform float uDetailNormalScale;
uniform int uDetailNormalEncoding;
uniform int uDetailNormalFlipGreen;
uniform float uHasHeightMap;
uniform float uHeightScale;
uniform float uParallaxScale;
uniform vec4 uNormalUvScaleOffset;
uniform vec4 uMaskUvScaleOffset;
uniform vec4 uEmissionUvScaleOffset;
uniform vec4 uDetailUvScaleOffset;
uniform vec4 uHeightUvScaleOffset;
uniform int uBaseUsesUv1;
uniform int uDetailUsesUv1;
uniform int uSmoothnessFromAlbedoAlpha;
uniform float uOcclusionStrength;
uniform vec2 uMetallicRemap;
uniform vec2 uAoRemap;
uniform vec2 uSmoothnessRemap;
uniform int uIsSpecularWorkflow;
uniform vec3 uSpecularColorLinear;
uniform float uClearCoat;
uniform float uClearCoatRoughness;
uniform float uAnisotropy;
uniform float uTransmission;
uniform float uIor;
uniform float uSubsurfaceMask;
uniform vec3 uSubsurfaceColorLinear;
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

vec3 sceneDecodeColorTex(vec3 c, int isAlreadyLinear)
{
	return isAlreadyLinear != 0 ? max(c, vec3(0.0)) : sceneSrgbToLinear(c);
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

vec2 sceneTransformUv(vec2 baseUv, vec4 st)
{
	return vec2(
		baseUv.x * st.x + st.z,
		1.0 - ((1.0 - baseUv.y) * st.y + st.w));
}

float sceneRemap01(float val, vec2 range)
{
	return clamp(mix(range.x, range.y, clamp(val, 0.0, 1.0)), 0.0, 1.0);
}

bool sceneBuildTangentFrame(
	vec3 N,
	vec4 worldTangent,
	vec3 dp1,
	vec3 dp2,
	vec2 duv1,
	vec2 duv2,
	out vec3 outT,
	out vec3 outB)
{
	if (length(worldTangent.xyz) > 0.1)
	{
		vec3 tOrtho = worldTangent.xyz - N * dot(N, worldTangent.xyz);
		float tLenSq = dot(tOrtho, tOrtho);
		if (tLenSq > 1e-8)
		{
			outT = tOrtho * inversesqrt(tLenSq);
			vec3 b = cross(N, outT) * (worldTangent.w < 0.0 ? -1.0 : 1.0);
			float bLenSq = dot(b, b);
			if (bLenSq > 1e-8)
			{
				outB = b * inversesqrt(bLenSq);
				return true;
			}
		}
	}

	vec2 d1 = vec2(duv1.x, -duv1.y);
	vec2 d2 = vec2(duv2.x, -duv2.y);
	vec3 dp2perp = cross(dp2, N);
	vec3 dp1perp = cross(N, dp1);
	vec3 T = dp2perp * d1.x + dp1perp * d2.x;
	vec3 B = dp2perp * d1.y + dp1perp * d2.y;
	float tLenSq = dot(T, T);
	float bLenSq = dot(B, B);
	if (tLenSq < 1e-10 && bLenSq < 1e-10)
	{
		vec3 refAxis = abs(N.y) < 0.95 ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0);
		outT = normalize(cross(refAxis, N));
		outB = normalize(cross(N, outT));
		return false;
	}
	if (tLenSq >= 1e-10 && bLenSq >= 1e-10)
	{
		outT = T * inversesqrt(tLenSq);
		outB = B * inversesqrt(bLenSq);
		return true;
	}
	if (tLenSq >= 1e-10)
	{
		outT = T * inversesqrt(tLenSq);
		outB = normalize(cross(N, outT));
		return true;
	}
	outB = B * inversesqrt(bLenSq);
	outT = normalize(cross(outB, N));
	return true;
}

vec3 sceneDecodeNormalSample(vec4 ns, int encoding, int flipGreen, float scale)
{
	if (encoding == 2)
	{
		return ns.rgb * 2.0 - 1.0;
	}

	vec2 nxy = (encoding == 1 ? vec2(ns.a, ns.g) : ns.rg) * 2.0 - 1.0;
	if (flipGreen != 0)
	{
		nxy.y = -nxy.y;
	}
	nxy *= scale;
	float nz = sqrt(max(0.0, 1.0 - min(1.0, dot(nxy, nxy))));
	vec3 tn = vec3(nxy, nz);
	return length(tn) > 1e-5 ? normalize(tn) : vec3(0.0, 0.0, 1.0);
}

vec3 sceneBlendDetailNormalRnm(vec3 baseN, vec3 detailN)
{
	vec3 t = baseN + vec3(0.0, 0.0, 1.0);
	vec3 u = detailN * vec3(-1.0, -1.0, 1.0);
	float denom = max(t.z, 1e-4);
	vec3 r = t * (dot(t, u) / denom) - u;
	return length(r) > 1e-5 ? normalize(r) : baseN;
}

float sceneDistGgx(float ndoth, float roughness)
{
	float a = roughness * roughness;
	float a2 = a * a;
	float d = ndoth * ndoth * (a2 - 1.0) + 1.0;
	return a2 / max(SCENE_PI * d * d, 1e-6);
}

float sceneDistGgxAniso(float ndoth, float tdoth, float bdoth, float at, float ab)
{
	float a2 = at * ab;
	vec3 v = vec3(ab * tdoth, at * bdoth, a2 * ndoth);
	float v2 = dot(v, v);
	float w2 = a2 / max(v2, 1e-6);
	return a2 * w2 * w2 / SCENE_PI;
}

float sceneGeomSmith(float ndotv, float ndotl, float roughness)
{
	float r = roughness + 1.0;
	float k = (r * r) * 0.125;
	float gv = ndotv / max(ndotv * (1.0 - k) + k, 1e-5);
	float gl = ndotl / max(ndotl * (1.0 - k) + k, 1e-5);
	return gv * gl;
}

float sceneVisSmithAniso(float ndotv, float ndotl, float tdotv, float bdotv, float tdotl, float bdotl, float at, float ab)
{
	float gv = ndotl * length(vec3(at * tdotv, ab * bdotv, ndotv));
	float gl = ndotv * length(vec3(at * tdotl, ab * bdotl, ndotl));
	return 0.5 / max(gv + gl, 1e-5);
}

vec3 sceneEvalLight(
	vec3 N,
	vec3 T,
	vec3 B,
	vec3 V,
	vec3 L,
	vec3 radiance,
	vec3 albedo,
	vec3 kdBase,
	vec3 f0,
	float roughness,
	float aniso,
	float clearCoat,
	float clearCoatRoughness,
	float transmission,
	float sssMask,
	vec3 sssColor)
{
	vec3 result = vec3(0.0);
	float ndotlRaw = dot(N, L);
	float ndotl = max(ndotlRaw, 0.0);
	float ndotv = max(dot(N, V), 0.001);

	if (ndotl > 1e-5)
	{
		vec3 H = normalize(V + L);
		float ndoth = max(dot(N, H), 0.0);
		float vdoth = max(dot(V, H), 0.0);
		float fresnelFactor = pow(clamp(1.0 - vdoth, 0.0, 1.0), 5.0);
		vec3 F = f0 + (vec3(1.0) - f0) * fresnelFactor;
		vec3 spec;
		if (abs(aniso) > 1e-4)
		{
			float a = roughness * roughness;
			float at = max(a * (1.0 + aniso), 0.0016);
			float ab = max(a * (1.0 - aniso), 0.0016);
			float D = sceneDistGgxAniso(ndoth, dot(T, H), dot(B, H), at, ab);
			float vis = sceneVisSmithAniso(ndotv, ndotl, dot(T, V), dot(B, V), dot(T, L), dot(B, L), at, ab);
			spec = D * vis * F;
		}
		else
		{
			float D = sceneDistGgx(ndoth, roughness);
			float G = sceneGeomSmith(ndotv, ndotl, roughness);
			spec = (D * G * F) / max(4.0 * ndotv * ndotl, 0.0001);
		}

		vec3 diff = (vec3(1.0) - F) * kdBase * (1.0 - transmission) / SCENE_PI;
		vec3 baseLobe = (diff + spec) * ndotl;

		if (clearCoat > 1e-4)
		{
			float coatD = sceneDistGgx(ndoth, clearCoatRoughness);
			float coatG = sceneGeomSmith(ndotv, ndotl, clearCoatRoughness);
			float coatF = 0.04 + 0.96 * fresnelFactor;
			float coatSpec = (coatD * coatG * coatF) / max(4.0 * ndotv * ndotl, 0.0001);
			baseLobe = baseLobe * (1.0 - clearCoat * coatF) + vec3(coatSpec * clearCoat * ndotl);
		}

		result += baseLobe * radiance;
	}

	if (transmission > 1e-4)
	{
		float backNdotL = max(-ndotlRaw, 0.0);
		float wrapBack = max(((-ndotlRaw) + 0.35) / 1.35, 0.0);
		vec3 transF = f0 + (vec3(1.0) - f0) * pow(clamp(1.0 - ndotv, 0.0, 1.0), 5.0);
		result += (vec3(1.0) - transF) * albedo * transmission * (0.65 * backNdotL + 0.35 * wrapBack) / SCENE_PI * radiance;
	}

	if (sssMask > 1e-4)
	{
		float wrapDiff = max((ndotlRaw + 0.5) / 1.5, 0.0) * (1.0 - ndotl * 0.5);
		float backScatter = pow(clamp(dot(V, -L), 0.0, 1.0), 2.5) * 0.5 + max(-ndotlRaw, 0.0) * 0.35;
		result += sssMask * sssColor * albedo * (wrapDiff + backScatter) / SCENE_PI * radiance;
	}

	return result;
}

void main()
{
	vec2 rawBaseUv = uBaseUsesUv1 != 0 ? vTexCoords.zw : vTexCoords.xy;
	vec2 rawDetailUv = uDetailUsesUv1 != 0 ? vTexCoords.zw : vTexCoords.xy;
	vec3 dp1 = dFdx(vWorldPos);
	vec3 dp2 = dFdy(vWorldPos);
	vec2 duv1 = dFdx(rawBaseUv);
	vec2 duv2 = dFdy(rawBaseUv);

	vec3 Ngeom = normalize(vWorldNormal.xyz);
	float facingSign = (gl_FrontFacing ? 1.0 : -1.0) * vWorldNormal.w;
	if (uIsDoubleSided > 0.5 && facingSign < 0.0)
	{
		Ngeom = -Ngeom;
	}

	vec3 tangentT;
	vec3 tangentB;
	bool hasTangentFrame = sceneBuildTangentFrame(Ngeom, vWorldTangent, dp1, dp2, duv1, duv2, tangentT, tangentB);

	vec3 toCam = uCameraPos - vWorldPos;
	vec3 V = length(toCam) > 1e-5 ? normalize(toCam) : vec3(0.0, 0.0, 1.0);

	vec2 uvBase = sceneTransformUv(rawBaseUv, vUvScaleOffset);
	vec2 uvNormal = sceneTransformUv(rawBaseUv, uNormalUvScaleOffset);
	vec2 uvMask = sceneTransformUv(rawBaseUv, uMaskUvScaleOffset);
	vec2 uvEmission = sceneTransformUv(rawBaseUv, uEmissionUvScaleOffset);
	vec2 uvDetail = sceneTransformUv(rawDetailUv, uDetailUvScaleOffset);

	float hScaleEff = uParallaxScale > 1e-5 ? uParallaxScale : uHeightScale;
	if (uHasHeightMap > 0.5 && abs(hScaleEff) > 1e-5 && hasTangentFrame)
	{
		vec2 uvHeight = sceneTransformUv(rawBaseUv, uHeightUvScaleOffset);
		float h = texture(uHeightMap, uvHeight).r - 0.5;
		vec3 viewTs = vec3(dot(V, tangentT), dot(V, tangentB), dot(V, Ngeom));
		vec2 pOffset = (viewTs.xy / max(abs(viewTs.z) + 0.42, 0.01)) * (h * hScaleEff);
		vec2 glParallax = vec2(pOffset.x, -pOffset.y);
		uvBase += glParallax;
		uvNormal += glParallax;
		uvMask += glParallax;
		uvEmission += glParallax;
		if (uDetailUsesUv1 == uBaseUsesUv1)
		{
			uvDetail += glParallax;
		}
	}

	vec3 albedo = sceneSrgbToLinear(vTint.rgb);
	float alpha = vTint.a;
	float baseTexAlpha = alpha;
	if (uHasTexture == 1)
	{
		vec4 texColor = texture(uBaseMap, uvBase);
		albedo *= sceneDecodeColorTex(texColor.rgb, uBaseIsSrgbTex);
		baseTexAlpha = texColor.a;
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

	float occStrength = clamp(uOcclusionStrength, 0.0, 1.0);
	float ao = 1.0;
	float detailMask = 1.0;
	vec3 specColor = max(uSpecularColorLinear, vec3(0.0));
	if (uHasMaskMap > 0.5)
	{
		vec4 mask = texture(uMaskMap, uvMask);
		if (uMaskPackingKind == 1)
		{
			metallic = sceneRemap01(mask.r, uMetallicRemap);
			roughness = clamp(1.0 - sceneRemap01(mask.a, uSmoothnessRemap), 0.04, 1.0);
		}
		else if (uMaskPackingKind == 2)
		{
			metallic = sceneRemap01(mask.r, uMetallicRemap);
			ao = mix(1.0, sceneRemap01(mask.g, uAoRemap), occStrength);
			detailMask = clamp(mask.b, 0.0, 1.0);
			roughness = clamp(1.0 - sceneRemap01(mask.a, uSmoothnessRemap), 0.04, 1.0);
		}
		else if (uMaskPackingKind == 3)
		{
			roughness = clamp(mask.g, 0.04, 1.0);
			metallic = sceneRemap01(mask.b, uMetallicRemap);
		}
		else if (uMaskPackingKind == 4)
		{
			ao = mix(1.0, sceneRemap01(mask.g, uAoRemap), occStrength);
		}
		else if (uMaskPackingKind == 5)
		{
			ao = mix(1.0, sceneRemap01(mask.r, uAoRemap), occStrength);
			roughness = clamp(mask.g, 0.04, 1.0);
			metallic = sceneRemap01(mask.b, uMetallicRemap);
		}
		else if (uMaskPackingKind == 6)
		{
			specColor = sceneDecodeColorTex(mask.rgb, uMaskIsSrgbTex);
			roughness = clamp(1.0 - sceneRemap01(mask.a, uSmoothnessRemap), 0.04, 1.0);
		}
		else if (uMaskPackingKind == 7)
		{
			roughness = clamp(mask.r, 0.04, 1.0);
			metallic = sceneRemap01(mask.g, uMetallicRemap);
			ao = mix(1.0, sceneRemap01(mask.b, uAoRemap), occStrength);
		}
		else if (uMaskPackingKind == 8)
		{
			metallic = sceneRemap01(mask.r, uMetallicRemap);
			roughness = clamp(mask.g, 0.04, 1.0);
			ao = mix(1.0, sceneRemap01(mask.b, uAoRemap), occStrength);
		}
		else if (uMaskPackingKind == 9)
		{
			roughness = clamp(1.0 - sceneRemap01(baseTexAlpha, uSmoothnessRemap), 0.04, 1.0);
		}
	}
	if ((uSmoothnessFromAlbedoAlpha != 0 || uMaskPackingKind == 9) && uHasTexture == 1)
	{
		roughness = clamp(1.0 - sceneRemap01(baseTexAlpha, uSmoothnessRemap), 0.04, 1.0);
	}

	if (uHasDetailAlbedoMap > 0.5)
	{
		vec3 detailAlb = sceneDecodeColorTex(texture(uDetailAlbedoMap, uvDetail).rgb, uDetailAlbedoIsSrgbTex);
		float detailWeight = clamp(detailMask * uDetailAlbedoScale, 0.0, 1.0);
		albedo *= mix(vec3(1.0), detailAlb * 2.0, detailWeight);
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

	vec3 N = Ngeom;
	vec3 tangentNormal = vec3(0.0, 0.0, 1.0);
	bool usedObjectSpaceNormal = false;
	if (uHasNormalMap > 0.5)
	{
		vec4 ns = texture(uNormalMap, uvNormal);
		vec3 decodedN = sceneDecodeNormalSample(ns, uNormalEncoding, uNormalFlipGreen, uNormalScale);
		if (uNormalEncoding == 2)
		{
			mat3 objNormalMat = mat3(vNormalMat0, vNormalMat1, vNormalMat2);
			vec3 worldObjN = objNormalMat * decodedN;
			if (length(worldObjN) > 1e-5)
			{
				worldObjN = normalize(worldObjN);
				if (uIsDoubleSided > 0.5 && facingSign < 0.0)
				{
					worldObjN = -worldObjN;
				}
				vec3 blendedObj = mix(Ngeom, worldObjN, clamp(abs(uNormalScale), 0.0, 1.0));
				N = length(blendedObj) > 1e-5 ? normalize(blendedObj) : Ngeom;
			}
			usedObjectSpaceNormal = true;
		}
		else
		{
			tangentNormal = decodedN;
		}
	}

	if (uHasDetailNormalMap > 0.5)
	{
		vec4 dns = texture(uDetailNormalMap, uvDetail);
		vec3 detailN = sceneDecodeNormalSample(dns, uDetailNormalEncoding == 2 ? 0 : uDetailNormalEncoding, uDetailNormalFlipGreen, uDetailNormalScale * detailMask);
		tangentNormal = sceneBlendDetailNormalRnm(tangentNormal, detailN);
	}

	if ((uHasNormalMap > 0.5 && !usedObjectSpaceNormal) || uHasDetailNormalMap > 0.5)
	{
		vec3 basisN = usedObjectSpaceNormal ? N : Ngeom;
		vec3 tEff = tangentT;
		vec3 bEff = tangentB;
		if (usedObjectSpaceNormal)
		{
			sceneBuildTangentFrame(basisN, vWorldTangent, dp1, dp2, duv1, duv2, tEff, bEff);
		}
		if (hasTangentFrame || usedObjectSpaceNormal)
		{
			vec3 perturbed = mat3(tEff, bEff, basisN) * tangentNormal;
			N = length(perturbed) > 1e-5 ? normalize(perturbed) : basisN;
		}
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
			outputColor = vec4(fract(vTexCoords.x), fract(1.0 - vTexCoords.y), 0.0, outAlpha);
			return;
		}
		else if (uMeshDebugMode == 2)
		{
			vec3 T = vWorldTangentDebug;
			if (length(T) < 0.1)
			{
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
		vec3 emTex = sceneDecodeColorTex(texture(uEmissionMap, uvEmission).rgb, uEmissionIsSrgbTex);
		vec3 emScale = (emission.r + emission.g + emission.b) > 1e-4 ? emission : vec3(1.0);
		emission = emScale * emTex;
	}

	if (isUnlit == 1)
	{
		vec3 unlit = albedo + emission;
		outputColor = vec4(sceneLinearToSrgb(sceneAcesToneMap(unlit)), outAlpha);
		return;
	}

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

	float iorClamped = max(uIor, 1.001);
	float dielectricF0Scalar = pow((iorClamped - 1.0) / (iorClamped + 1.0), 2.0);
	vec3 specF0 = clamp(specColor, vec3(0.0), vec3(1.0));
	float specMax = max(specF0.r, max(specF0.g, specF0.b));
	vec3 f0 = uIsSpecularWorkflow != 0 ? specF0 : mix(vec3(dielectricF0Scalar), albedo, metallic);
	vec3 kdBase = uIsSpecularWorkflow != 0 ? albedo * (1.0 - specMax) : albedo * (1.0 - metallic);

	float aniso = clamp(uAnisotropy, -1.0, 1.0);
	float coat = clamp(uClearCoat, 0.0, 1.0);
	float coatRough = clamp(uClearCoatRoughness, 0.04, 1.0);
	float trans = clamp(uTransmission, 0.0, 1.0);
	float transEff = uIsSpecularWorkflow != 0 ? trans : trans * (1.0 - metallic);
	float sssMask = clamp(uSubsurfaceMask, 0.0, 1.0);
	vec3 sssColor = max(uSubsurfaceColorLinear, vec3(0.0));

	vec3 anisoT = tangentT - N * dot(N, tangentT);
	float anisoTLenSq = dot(anisoT, anisoT);
	if (anisoTLenSq > 1e-8)
	{
		anisoT *= inversesqrt(anisoTLenSq);
	}
	else
	{
		vec3 refAxis = abs(N.y) < 0.95 ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0);
		anisoT = normalize(cross(refAxis, N));
	}
	vec3 anisoB = cross(N, anisoT);
	float anisoBLenSq = dot(anisoB, anisoB);
	anisoB = anisoBLenSq > 1e-8 ? anisoB * inversesqrt(anisoBLenSq) : vec3(0.0, 0.0, 1.0);

	vec3 fillDir = length(uFillLightDir) > 1e-5 ? normalize(uFillLightDir) : normalize(vec3(-0.62, 0.45, -0.58));
	vec3 bounceDir = normalize(vec3(0.15, -0.85, -0.25));
	vec3 bounceColor = uAmbientColor * 0.72;

	vec3 direct = sceneEvalLight(N, anisoT, anisoB, V, keyDir, uKeyLightColor, albedo, kdBase, f0, roughness, aniso, coat, coatRough, transEff, sssMask, sssColor)
		+ sceneEvalLight(N, anisoT, anisoB, V, fillDir, uFillLightColor, albedo, kdBase, f0, roughness, aniso, coat, coatRough, transEff, sssMask, sssColor)
		+ sceneEvalLight(N, anisoT, anisoB, V, bounceDir, bounceColor, albedo, kdBase, f0, roughness, aniso, coat, coatRough, transEff, sssMask, sssColor);

	float ndotv = max(dot(N, V), 0.001);
	float hemi = N.y * 0.5 + 0.5;
	vec3 envDiff = mix(uAmbientColor * 0.60, uAmbientColor * 1.28, hemi);
	vec3 R = reflect(-V, N);
	float reflHemi = clamp(R.y * 0.5 + 0.5, 0.0, 1.0);
	float smoothFactor = 1.0 - roughness;
	vec3 envSpec = mix(uAmbientColor * 0.30, uAmbientColor * 1.55, reflHemi) * (smoothFactor * smoothFactor);
	float fresnelPow = pow(clamp(1.0 - ndotv, 0.0, 1.0), 5.0);
	vec3 fIbl = f0 + (max(vec3(smoothFactor * 0.5), f0) - f0) * fresnelPow;
	vec3 ambient = (vec3(1.0) - fIbl) * kdBase * (1.0 - transEff) * envDiff + fIbl * envSpec;
	if (transEff > 1e-4)
	{
		vec3 backEnvDiff = mix(uAmbientColor * 0.60, uAmbientColor * 1.28, 1.0 - hemi);
		ambient += (vec3(1.0) - fIbl) * albedo * transEff * backEnvDiff * 0.75;
	}
	if (sssMask > 1e-4)
	{
		ambient += sssMask * sssColor * albedo * envDiff * 0.25;
	}
	if (coat > 1e-4)
	{
		float coatSmooth = 1.0 - coatRough;
		float fCoatAmb = 0.04 + 0.96 * fresnelPow;
		vec3 coatEnvSpec = mix(uAmbientColor * 0.30, uAmbientColor * 1.55, reflHemi) * (coatSmooth * coatSmooth);
		ambient = ambient * (1.0 - coat * fCoatAmb) + coat * fCoatAmb * coatEnvSpec;
	}
	ambient *= ao;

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
