using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.OpenGL;
using OpenTK;
using OpenTK.Graphics.OpenGL;

namespace AssetStudio.Avalonia
{
    using Vector2 = OpenTK.Mathematics.Vector2;
    using Vector3 = OpenTK.Mathematics.Vector3;
    using Vector4 = OpenTK.Mathematics.Vector4;
    using Matrix4 = OpenTK.Mathematics.Matrix4;

    public partial class MeshPreviewControl
    {
        private const string vsSource = @"
layout(location = 0) in vec3 vertexPosition;
layout(location = 1) in vec3 normalDirection;
layout(location = 2) in vec4 vertexColor;
uniform mat4 modelMatrix;
uniform mat4 viewMatrix;
uniform mat4 projMatrix;
out vec3 normal;
out vec4 color;
void main()
{
	gl_Position = projMatrix * viewMatrix * modelMatrix * vec4(vertexPosition, 1.0);
	normal = normalDirection;
	color = vertexColor; 
}";

        private const string vsSceneInstancedSource = @"
layout(location = 0) in vec3 vertexPosition;
layout(location = 1) in vec3 normalDirection;
layout(location = 2) in vec2 vertexTexCoord;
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
}";

        private const string fsSceneInstancedSource = @"
in vec3 vWorldPos;
in vec3 vWorldNormal;
in vec2 vTexCoord;
in vec4 vTint;
in vec4 vUvScaleOffset;
in vec4 vPbrParams;
in vec4 vEmissionAndMode;
in float vDetSign;
uniform sampler2D uMainTex;
uniform int uHasTexture;
uniform int uAlphaTest;
uniform vec3 uCameraPos;
layout(location = 0) out vec4 outputColor;

const float SCENE_PI = 3.14159265359;

vec3 sceneSrgbToLinear(vec3 c)
{
	return pow(max(c, vec3(0.0)), vec3(2.2));
}

vec3 sceneLinearToSrgb(vec3 c)
{
	return pow(clamp(c, 0.0, 1.0), vec3(1.0 / 2.2));
}

vec3 sceneAcesToneMap(vec3 x)
{
	return clamp((x * (2.51 * x + 0.03)) / max(x * (2.43 * x + 0.59) + 0.14, vec3(1e-5)), 0.0, 1.0);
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
	vec3 albedo = sceneSrgbToLinear(vTint.rgb);
	float alpha = vTint.a;
	if (uHasTexture == 1)
	{
		vec2 uv = vec2(
			vTexCoord.x * vUvScaleOffset.x + vUvScaleOffset.z,
			1.0 - ((1.0 - vTexCoord.y) * vUvScaleOffset.y + vUvScaleOffset.w));
		vec4 texColor = texture(uMainTex, uv);
		albedo *= sceneSrgbToLinear(texColor.rgb);
		alpha *= texColor.a;
	}

	float metallic = clamp(vPbrParams.x, 0.0, 1.0);
	float roughness = clamp(vPbrParams.y, 0.12, 1.0);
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
		if (outAlpha < 0.02) discard;
	}

	vec3 emission = max(vEmissionAndMode.rgb, vec3(0.0));
	if (isUnlit == 1)
	{
		vec3 unlit = albedo + emission;
		vec3 mappedUnlit = (unlit.r > 1.0 || unlit.g > 1.0 || unlit.b > 1.0) ? sceneAcesToneMap(unlit) : clamp(unlit, 0.0, 1.0);
		outputColor = vec4(sceneLinearToSrgb(mappedUnlit), outAlpha);
		return;
	}

	vec3 N = normalize(vWorldNormal);
	float facingSign = (gl_FrontFacing ? 1.0 : -1.0) * vDetSign;
	if (facingSign < 0.0)
	{
		N = -N;
	}
	vec3 toCam = uCameraPos - vWorldPos;
	vec3 V = length(toCam) > 1e-5 ? normalize(toCam) : vec3(0.0, 0.0, 1.0);
	vec3 f0 = mix(vec3(0.04), albedo, metallic);
	vec3 kdBase = albedo * (1.0 - metallic);

	// World-space daylight + sky fill + ground bounce so architecture has crisp readable faces
	vec3 direct = sceneEvalLight(N, V, normalize(vec3(0.50, 0.78, 0.38)), vec3(2.25, 2.18, 2.05), kdBase, f0, roughness)
		+ sceneEvalLight(N, V, normalize(vec3(-0.62, 0.45, -0.58)), vec3(0.62, 0.72, 0.88), kdBase, f0, roughness)
		+ sceneEvalLight(N, V, normalize(vec3(0.15, -0.85, -0.25)), vec3(0.26, 0.25, 0.24), kdBase, f0, roughness);

	float ndotv = max(dot(N, V), 0.001);
	float hemi = N.y * 0.5 + 0.5;
	vec3 envDiff = mix(vec3(0.20, 0.20, 0.22), vec3(0.42, 0.48, 0.58), hemi);
	vec3 R = reflect(-V, N);
	float reflHemi = clamp(R.y * 0.5 + 0.5, 0.0, 1.0);
	float smoothFactor = 1.0 - roughness;
	vec3 envSpec = mix(vec3(0.10, 0.11, 0.13), vec3(0.52, 0.58, 0.68), reflHemi) * (smoothFactor * smoothFactor);
	float fresnelPow = pow(clamp(1.0 - ndotv, 0.0, 1.0), 5.0);
	vec3 fIbl = f0 + (max(vec3(smoothFactor * 0.5), f0) - f0) * fresnelPow;
	vec3 ambient = (vec3(1.0) - fIbl) * kdBase * envDiff + fIbl * envSpec;

	vec3 hdr = ambient + direct + emission;
	outputColor = vec4(sceneLinearToSrgb(sceneAcesToneMap(hdr)), outAlpha);
}";

        private const string fsSource = @"
in vec3 normal;
layout(location = 0) out vec4 outputColor;
uniform vec4 materialTint;
void main()
{
	vec3 unitNormal = normalize(normal);
	float nDotProduct = clamp(dot(unitNormal, vec3(0.707, 0.0, 0.707)), 0.0, 1.0);
	vec2 ContributionWeightsSqrt = vec2(0.5, 0.5) + vec2(0.5, -0.5) * unitNormal.y;
	vec2 ContributionWeights = ContributionWeightsSqrt * ContributionWeightsSqrt;
	vec3 color = nDotProduct * vec3(1.0, 0.957, 0.839) / 3.14159;
	color += vec3(0.779, 0.716, 0.453) * ContributionWeights.y;
	color += vec3(0.368, 0.477, 0.735) * ContributionWeights.x;
	outputColor = vec4(sqrt(color) * materialTint.rgb, materialTint.a);
}";

        private const string fsBlackSource = @"
layout(location = 0) out vec4 outputColor;
void main()
{
	outputColor = vec4(0.0, 0.0, 0.0, 1.0);
}";

        private const string vsSkeletonSource = @"
layout(location = 0) in vec3 vertexPosition;
uniform mat4 modelMatrix;
uniform mat4 viewMatrix;
uniform mat4 projMatrix;
void main()
{
	gl_Position = projMatrix * viewMatrix * modelMatrix * vec4(vertexPosition, 1.0);
}";

        private const string fsGreenSource = @"
layout(location = 0) out vec4 outputColor;
void main()
{
	outputColor = vec4(0.0, 0.9, 0.1, 1.0);
}";

        private const string fsYellowSource = @"
layout(location = 0) out vec4 outputColor;
void main()
{
	outputColor = vec4(1.0, 0.9, 0.0, 1.0);
}";

        private const string fsRedSource = @"
layout(location = 0) out vec4 outputColor;
void main()
{
	outputColor = vec4(1.0, 0.3, 0.0, 1.0);
}";

        private const string fsColorSource = @"
layout(location = 0) out vec4 outputColor;
in vec4 color;
uniform vec4 materialTint;
void main()
{
	outputColor = vec4(color.rgb * materialTint.rgb, color.a * materialTint.a);
}";

        private const string vsTexSource = @"
layout(location = 0) in vec3 vertexPosition;
layout(location = 1) in vec3 normalDirection;
layout(location = 3) in vec2 vertexTexCoord;
uniform mat4 modelMatrix;
uniform mat4 viewMatrix;
uniform mat4 projMatrix;
out vec3 normal;
out vec2 texCoord;
void main()
{
	gl_Position = projMatrix * viewMatrix * modelMatrix * vec4(vertexPosition, 1.0);
	normal = normalDirection;
	texCoord = vec2(vertexTexCoord.x, 1.0 - vertexTexCoord.y); 
}";

        private const string fsTexSource = @"
in vec3 normal;
in vec2 texCoord;
layout(location = 0) out vec4 outputColor;
uniform sampler2D mainTex;
uniform vec4 materialTint;
void main()
{
	vec3 unitNormal = normalize(normal);
	float nDotProduct = clamp(dot(unitNormal, vec3(0.707, 0.0, 0.707)), 0.0, 1.0);
	vec2 ContributionWeightsSqrt = vec2(0.5, 0.5) + vec2(0.5, -0.5) * unitNormal.y;
	vec2 ContributionWeights = ContributionWeightsSqrt * ContributionWeightsSqrt;
	vec3 lightColor = nDotProduct * vec3(1.0, 0.957, 0.839) / 3.14159;
	lightColor += vec3(0.779, 0.716, 0.453) * ContributionWeights.y;
	lightColor += vec3(0.368, 0.477, 0.735) * ContributionWeights.x;
	vec4 texColor = texture(mainTex, texCoord);
	if (texColor.a < 0.02)
		discard;
	outputColor = vec4(texColor.rgb * materialTint.rgb * sqrt(lightColor), texColor.a * materialTint.a);
}";

        private const string vsPbrSource = @"
layout(location = 0) in vec3 vertexPosition;
layout(location = 1) in vec3 normalDirection;
layout(location = 3) in vec2 vertexTexCoord;
uniform mat4 modelMatrix;
uniform mat4 viewMatrix;
uniform mat4 projMatrix;
out vec3 vViewPos;
out vec3 vViewNormal;
out vec2 vTexCoord;
void main()
{
	vec4 mvPos = viewMatrix * modelMatrix * vec4(vertexPosition, 1.0);
	gl_Position = projMatrix * mvPos;
	vViewPos = mvPos.xyz;
	vec3 vn = mat3(viewMatrix) * mat3(modelMatrix) * normalDirection;
	vViewNormal = length(vn) > 1e-5 ? normalize(vn) : vec3(0.0, 0.0, -1.0);
	vTexCoord = vec2(vertexTexCoord.x, 1.0 - vertexTexCoord.y);
}";

        private const string fsPbrSource = @"
in vec3 vViewPos;
in vec3 vViewNormal;
in vec2 vTexCoord;
layout(location = 0) out vec4 outputColor;

uniform sampler2D uBaseColorMap;
uniform sampler2D uNormalMap;
uniform sampler2D uMaskMap;
uniform sampler2D uOcclusionMap;
uniform sampler2D uEmissionMap;

uniform vec4 uBaseColorFactor;
uniform vec4 uUvScaleOffset;
uniform vec3 uEmissionColor;
uniform vec3 uSpecularColor;
uniform vec2 uMetallicRemap;
uniform vec2 uSmoothnessRemap;
uniform vec2 uAoRemap;

uniform float uMetallic;
uniform float uRoughness;
uniform float uSmoothness;
uniform float uNormalScale;
uniform float uOcclusionStrength;
uniform float uAlphaCutoff;
uniform float uClearCoat;
uniform float uClearCoatRoughness;
uniform float uTransmission;

uniform int uAlphaMode;
uniform int uWorkflowMode;
uniform int uMaskPackingKind;
uniform int uInvertRoughnessMap;
uniform int uIsUnlit;
uniform int uHasBaseColorMap;
uniform int uHasNormalMap;
uniform int uHasMaskMap;
uniform int uHasOcclusionMap;
uniform int uHasEmissionMap;

const float PI = 3.14159265359;

vec3 srgbToLinear(vec3 c)
{
	return pow(max(c, vec3(0.0)), vec3(2.2));
}

vec3 linearToSrgb(vec3 c)
{
	return pow(clamp(c, 0.0, 1.0), vec3(1.0 / 2.2));
}

vec3 acesToneMap(vec3 x)
{
	return clamp((x * (2.51 * x + 0.03)) / max(x * (2.43 * x + 0.59) + 0.14, vec3(1e-5)), 0.0, 1.0);
}

float distributionGgx(float ndoth, float roughness)
{
	float a = roughness * roughness;
	float a2 = a * a;
	float denom = ndoth * ndoth * (a2 - 1.0) + 1.0;
	return a2 / max(PI * denom * denom, 1e-6);
}

float geometrySchlickGgx(float ndotx, float k)
{
	return ndotx / max(ndotx * (1.0 - k) + k, 1e-5);
}

float geometrySmith(float ndotv, float ndotl, float roughness)
{
	float r = roughness + 1.0;
	float k = (r * r) * 0.125;
	return geometrySchlickGgx(ndotv, k) * geometrySchlickGgx(ndotl, k);
}

vec3 fresnelSchlick(float cosTheta, vec3 f0)
{
	return f0 + (1.0 - f0) * pow(clamp(1.0 - cosTheta, 0.0, 1.0), 5.0);
}

vec3 perturbNormal(vec3 N, vec3 viewPos, vec2 uv, vec3 mapN)
{
	vec3 dp1 = dFdx(viewPos);
	vec3 dp2 = dFdy(viewPos);
	vec2 duv1 = dFdx(uv);
	vec2 duv2 = dFdy(uv);
	vec3 dp2perp = cross(dp2, N);
	vec3 dp1perp = cross(N, dp1);
	vec3 T = dp2perp * duv1.x + dp1perp * duv2.x;
	vec3 B = dp2perp * duv1.y + dp1perp * duv2.y;
	float invmax = inversesqrt(max(dot(T, T), dot(B, B)) + 1e-8);
	mat3 TBN = mat3(T * invmax, B * invmax, N);
	vec3 perturbed = TBN * mapN;
	return length(perturbed) > 1e-5 ? normalize(perturbed) : N;
}

vec3 evalDirectLight(vec3 N, vec3 V, vec3 L, vec3 radiance, vec3 kdBase, vec3 f0, float roughness, float clearCoat, float clearCoatRoughness, bool isToon)
{
	float ndotl = max(dot(N, L), 0.0);
	if (ndotl <= 1e-5)
	{
		return vec3(0.0);
	}
	float ndotv = max(dot(N, V), 0.001);
	vec3 H = normalize(V + L);
	float ndoth = max(dot(N, H), 0.0);
	float vdoth = max(dot(V, H), 0.0);

	float D = distributionGgx(ndoth, roughness);
	float G = geometrySmith(ndotv, ndotl, roughness);
	vec3 F = fresnelSchlick(vdoth, f0);

	vec3 spec = (D * G * F) / max(4.0 * ndotv * ndotl, 0.0001);
	float diffTerm = isToon
		? mix(0.18, 1.0, smoothstep(0.12, 0.22, ndotl) * 0.65 + smoothstep(0.52, 0.62, ndotl) * 0.35)
		: ndotl;
	vec3 diff = (vec3(1.0) - F) * kdBase / PI;
	vec3 contrib = diff * radiance * diffTerm + spec * radiance * ndotl;

	if (clearCoat > 0.001)
	{
		float dCc = distributionGgx(ndoth, clearCoatRoughness);
		float gCc = geometrySmith(ndotv, ndotl, clearCoatRoughness);
		float fCc = 0.04 + 0.96 * pow(clamp(1.0 - vdoth, 0.0, 1.0), 5.0);
		float specCc = clearCoat * (dCc * gCc * fCc) / max(4.0 * ndotv * ndotl, 0.0001);
		contrib = contrib * (1.0 - clearCoat * fCc) + radiance * (specCc * ndotl);
	}

	return contrib;
}

void main()
{
	vec2 uv = vec2(
		vTexCoord.x * uUvScaleOffset.x + uUvScaleOffset.z,
		1.0 - ((1.0 - vTexCoord.y) * uUvScaleOffset.y + uUvScaleOffset.w));

	vec3 albedo = srgbToLinear(uBaseColorFactor.rgb);
	float alpha = uBaseColorFactor.a;
	if (uHasBaseColorMap == 1)
	{
		vec4 baseSample = texture(uBaseColorMap, uv);
		albedo *= srgbToLinear(baseSample.rgb);
		alpha *= baseSample.a;
	}

	float outAlpha = 1.0;
	if (uAlphaMode == 1)
	{
		if (alpha < uAlphaCutoff)
		{
			discard;
		}
		outAlpha = 1.0;
	}
	else if (uAlphaMode == 2)
	{
		outAlpha = clamp(alpha, 0.0, 1.0);
	}

	vec3 emission = max(uEmissionColor, vec3(0.0));
	if (uHasEmissionMap == 1)
	{
		emission *= srgbToLinear(texture(uEmissionMap, uv).rgb);
	}

	if (uIsUnlit == 1 || uWorkflowMode == 3)
	{
		vec3 unlitLinear = albedo + emission;
		vec3 unlitMapped = (unlitLinear.r > 1.0 || unlitLinear.g > 1.0 || unlitLinear.b > 1.0)
			? acesToneMap(unlitLinear)
			: clamp(unlitLinear, 0.0, 1.0);
		outputColor = vec4(linearToSrgb(unlitMapped), outAlpha);
		return;
	}

	vec3 N = normalize(vViewNormal);
	if (!gl_FrontFacing)
	{
		N = -N;
	}

	if (uHasNormalMap == 1)
	{
		vec4 ns = texture(uNormalMap, uv);
		vec2 nxy = (ns.rg * 2.0 - 1.0) * uNormalScale;
		float nz = sqrt(max(0.001, 1.0 - min(0.999, dot(nxy, nxy))));
		N = perturbNormal(N, vViewPos, uv, normalize(vec3(nxy, nz)));
	}

	float metallic = uMetallic;
	float roughness = clamp(uRoughness, 0.04, 1.0);
	float ao = 1.0;
	vec3 specTint = srgbToLinear(uSpecularColor);

	if (uHasMaskMap == 1 && uMaskPackingKind != 0)
	{
		vec4 m = texture(uMaskMap, uv);
		if (uMaskPackingKind == 1)
		{
			metallic = clamp(m.r, 0.0, 1.0);
			roughness = clamp(1.0 - clamp(m.a * uSmoothness, 0.0, 1.0), 0.04, 1.0);
		}
		else if (uMaskPackingKind == 2)
		{
			metallic = clamp(mix(uMetallicRemap.x, uMetallicRemap.y, m.r), 0.0, 1.0);
			ao = clamp(mix(uAoRemap.x, uAoRemap.y, m.g), 0.0, 1.0);
			float smHdrp = clamp(mix(uSmoothnessRemap.x, uSmoothnessRemap.y, m.a), 0.0, 1.0);
			roughness = clamp(1.0 - smHdrp, 0.04, 1.0);
		}
		else if (uMaskPackingKind == 3)
		{
			specTint = srgbToLinear(m.rgb) * specTint;
			metallic = 0.0;
			roughness = clamp(1.0 - clamp(m.a * uSmoothness, 0.0, 1.0), 0.04, 1.0);
		}
		else if (uMaskPackingKind == 4)
		{
			float rVal = uInvertRoughnessMap == 1 ? (1.0 - m.r) : m.r;
			roughness = clamp(rVal, 0.04, 1.0);
		}
		else if (uMaskPackingKind == 5)
		{
			metallic = clamp(m.r, 0.0, 1.0);
		}
	}

	if (uHasOcclusionMap == 1)
	{
		ao *= texture(uOcclusionMap, uv).r;
	}
	ao = mix(1.0, clamp(ao, 0.0, 1.0), clamp(uOcclusionStrength, 0.0, 1.0));

	vec3 f0;
	vec3 kdBase;
	if (uWorkflowMode == 2)
	{
		f0 = clamp(specTint, vec3(0.02), vec3(1.0));
		float maxSpec = max(f0.r, max(f0.g, f0.b));
		kdBase = albedo * (1.0 - maxSpec);
	}
	else
	{
		f0 = mix(vec3(0.04), albedo, metallic);
		kdBase = albedo * (1.0 - metallic);
	}

	vec3 V = vec3(0.0, 0.0, -1.0);
	bool isToon = (uWorkflowMode == 4);
	float clearCoat = clamp(uClearCoat, 0.0, 1.0);
	float clearCoatRoughness = clamp(uClearCoatRoughness, 0.04, 1.0);

	vec3 direct = evalDirectLight(N, V, normalize(vec3(0.55, 0.65, -0.72)), vec3(2.8, 2.72, 2.55), kdBase, f0, roughness, clearCoat, clearCoatRoughness, isToon)
		+ evalDirectLight(N, V, normalize(vec3(-0.65, -0.25, -0.55)), vec3(0.35, 0.42, 0.52), kdBase, f0, roughness, clearCoat, clearCoatRoughness, isToon)
		+ evalDirectLight(N, V, normalize(vec3(-0.35, 0.55, 0.75)), vec3(0.70, 0.76, 0.90), kdBase, f0, roughness, clearCoat, clearCoatRoughness, isToon);

	float ndotv = max(dot(N, V), 0.001);
	float hemi = N.y * 0.5 + 0.5;
	vec3 envDiff = mix(vec3(0.18, 0.16, 0.14), vec3(0.34, 0.42, 0.58), hemi);
	vec3 R = reflect(-V, N);
	float reflHemi = clamp(R.y * 0.5 + 0.5, 0.0, 1.0);
	vec3 envSpec = mix(vec3(0.14, 0.15, 0.18), vec3(0.75, 0.84, 0.98), reflHemi) * mix(1.0, 0.35, roughness);
	float fresnelPow = pow(clamp(1.0 - ndotv, 0.0, 1.0), 5.0);
	vec3 fIbl = f0 + (max(vec3(1.0 - roughness), f0) - f0) * fresnelPow;
	vec3 ambient = ((vec3(1.0) - fIbl) * kdBase * envDiff + fIbl * envSpec) * ao;

	if (clearCoat > 0.001)
	{
		float fCc = 0.04 + 0.96 * fresnelPow;
		vec3 ccEnv = mix(vec3(0.15), vec3(0.85, 0.92, 1.0), reflHemi) * mix(1.0, 0.3, clearCoatRoughness);
		ambient += ccEnv * (clearCoat * fCc * ao);
	}

	if (uTransmission > 0.01)
	{
		vec3 transTint = mix(albedo, vec3(0.30, 0.45, 0.58), 0.35);
		ambient = mix(ambient, transTint * envSpec + ambient * 0.5, uTransmission * 0.45);
	}

	vec3 hdr = ambient + direct + emission;
	outputColor = vec4(linearToSrgb(acesToneMap(hdr)), outAlpha);
}";

        private const int LocationPosition = 0;
        private const int LocationNormal = 1;
        private const int LocationColor = 2;
        private const int LocationTexCoord = 3;

        // Shader programs
        private int pgmID;
        private int pgmColorID;
        private int pgmBlackID;
        private int pgmTexID;
        private int pgmPbrID;
        private int pgmGreenID;
        private int pgmYellowID;
        private int pgmRedID;

        // PBR uniform locations
        private int uniformModelMatrixPbr;
        private int uniformViewMatrixPbr;
        private int uniformProjMatrixPbr;
        private int uniformPbrBaseColorMap;
        private int uniformPbrNormalMap;
        private int uniformPbrMaskMap;
        private int uniformPbrOcclusionMap;
        private int uniformPbrEmissionMap;
        private int uniformPbrBaseColorFactor;
        private int uniformPbrUvScaleOffset;
        private int uniformPbrEmissionColor;
        private int uniformPbrSpecularColor;
        private int uniformPbrMetallicRemap;
        private int uniformPbrSmoothnessRemap;
        private int uniformPbrAoRemap;
        private int uniformPbrMetallic;
        private int uniformPbrRoughness;
        private int uniformPbrSmoothness;
        private int uniformPbrNormalScale;
        private int uniformPbrOcclusionStrength;
        private int uniformPbrAlphaCutoff;
        private int uniformPbrClearCoat;
        private int uniformPbrClearCoatRoughness;
        private int uniformPbrTransmission;
        private int uniformPbrAlphaMode;
        private int uniformPbrWorkflowMode;
        private int uniformPbrMaskPackingKind;
        private int uniformPbrInvertRoughnessMap;
        private int uniformPbrIsUnlit;
        private int uniformPbrHasBaseColorMap;
        private int uniformPbrHasNormalMap;
        private int uniformPbrHasMaskMap;
        private int uniformPbrHasOcclusionMap;
        private int uniformPbrHasEmissionMap;

        // Uniform locations
        private int uniformModelMatrix;
        private int uniformViewMatrix;
        private int uniformProjMatrix;
        private int uniformMaterialTint;

        private int uniformModelMatrixColor;
        private int uniformViewMatrixColor;
        private int uniformProjMatrixColor;
        private int uniformMaterialTintColor;

        private int uniformModelMatrixBlack;
        private int uniformViewMatrixBlack;
        private int uniformProjMatrixBlack;

        private int uniformTexture;
        private int uniformModelMatrixTex;
        private int uniformViewMatrixTex;
        private int uniformProjMatrixTex;
        private int uniformMaterialTintTex;

        private int uniformModelMatrixGreen;
        private int uniformViewMatrixGreen;
        private int uniformProjMatrixGreen;

        private int uniformModelMatrixYellow;
        private int uniformViewMatrixYellow;
        private int uniformProjMatrixYellow;

        private int uniformModelMatrixRed;
        private int uniformViewMatrixRed;
        private int uniformProjMatrixRed;

        private int pgmSceneInstancedID;
        private int uniformViewMatrixSceneInstanced;
        private int uniformProjMatrixSceneInstanced;
        private int uniformSceneInstancedMainTex;
        private int uniformSceneInstancedHasTexture;
        private int uniformSceneInstancedAlphaTest;
        private int uniformSceneInstancedCameraPos;
        private bool supportsBaseInstanceDraw;

        protected override void OnOpenGlInit(GlInterface gl)
        {
            try
            {
                GL.LoadBindings(new AvaloniaBindingsContext(gl));

                var version = gl.ContextInfo?.Version;
                isGles = version.HasValue && version.Value.Type == GlProfileType.OpenGLES;
                supportsBaseInstanceDraw = !isGles
                    && version.HasValue
                    && (version.Value.Major > 4 || (version.Value.Major == 4 && version.Value.Minor >= 2))
                    && gl.GetProcAddress("glDrawElementsInstancedBaseInstance") != IntPtr.Zero;
                string glslVersion = isGles ? "#version 300 es" : "#version 330 core";
                string precision = isGles ? "precision mediump float;" : "";

                GL.ClearColor(0.3f, 0.4f, 0.5f, 1.0f);

                pgmID = CreateShaderProgram(glslVersion, precision, vsSource, fsSource, nameof(pgmID));
                pgmColorID = CreateShaderProgram(glslVersion, precision, vsSource, fsColorSource, nameof(pgmColorID));
                pgmBlackID = CreateShaderProgram(glslVersion, precision, vsSource, fsBlackSource, nameof(pgmBlackID));
                pgmTexID = CreateShaderProgram(glslVersion, precision, vsTexSource, fsTexSource, nameof(pgmTexID));

                uniformModelMatrix = GL.GetUniformLocation(pgmID, "modelMatrix");
                uniformViewMatrix = GL.GetUniformLocation(pgmID, "viewMatrix");
                uniformProjMatrix = GL.GetUniformLocation(pgmID, "projMatrix");
                uniformMaterialTint = GL.GetUniformLocation(pgmID, "materialTint");

                uniformModelMatrixColor = GL.GetUniformLocation(pgmColorID, "modelMatrix");
                uniformViewMatrixColor = GL.GetUniformLocation(pgmColorID, "viewMatrix");
                uniformProjMatrixColor = GL.GetUniformLocation(pgmColorID, "projMatrix");
                uniformMaterialTintColor = GL.GetUniformLocation(pgmColorID, "materialTint");

                uniformModelMatrixBlack = GL.GetUniformLocation(pgmBlackID, "modelMatrix");
                uniformViewMatrixBlack = GL.GetUniformLocation(pgmBlackID, "viewMatrix");
                uniformProjMatrixBlack = GL.GetUniformLocation(pgmBlackID, "projMatrix");

                uniformTexture = GL.GetUniformLocation(pgmTexID, "mainTex");
                uniformModelMatrixTex = GL.GetUniformLocation(pgmTexID, "modelMatrix");
                uniformViewMatrixTex = GL.GetUniformLocation(pgmTexID, "viewMatrix");
                uniformProjMatrixTex = GL.GetUniformLocation(pgmTexID, "projMatrix");
                uniformMaterialTintTex = GL.GetUniformLocation(pgmTexID, "materialTint");

                try
                {
                    pgmPbrID = CreateShaderProgram(glslVersion, precision, vsPbrSource, fsPbrSource, nameof(pgmPbrID));
                    uniformModelMatrixPbr = GL.GetUniformLocation(pgmPbrID, "modelMatrix");
                    uniformViewMatrixPbr = GL.GetUniformLocation(pgmPbrID, "viewMatrix");
                    uniformProjMatrixPbr = GL.GetUniformLocation(pgmPbrID, "projMatrix");
                    uniformPbrBaseColorMap = GL.GetUniformLocation(pgmPbrID, "uBaseColorMap");
                    uniformPbrNormalMap = GL.GetUniformLocation(pgmPbrID, "uNormalMap");
                    uniformPbrMaskMap = GL.GetUniformLocation(pgmPbrID, "uMaskMap");
                    uniformPbrOcclusionMap = GL.GetUniformLocation(pgmPbrID, "uOcclusionMap");
                    uniformPbrEmissionMap = GL.GetUniformLocation(pgmPbrID, "uEmissionMap");
                    uniformPbrBaseColorFactor = GL.GetUniformLocation(pgmPbrID, "uBaseColorFactor");
                    uniformPbrUvScaleOffset = GL.GetUniformLocation(pgmPbrID, "uUvScaleOffset");
                    uniformPbrEmissionColor = GL.GetUniformLocation(pgmPbrID, "uEmissionColor");
                    uniformPbrSpecularColor = GL.GetUniformLocation(pgmPbrID, "uSpecularColor");
                    uniformPbrMetallicRemap = GL.GetUniformLocation(pgmPbrID, "uMetallicRemap");
                    uniformPbrSmoothnessRemap = GL.GetUniformLocation(pgmPbrID, "uSmoothnessRemap");
                    uniformPbrAoRemap = GL.GetUniformLocation(pgmPbrID, "uAoRemap");
                    uniformPbrMetallic = GL.GetUniformLocation(pgmPbrID, "uMetallic");
                    uniformPbrRoughness = GL.GetUniformLocation(pgmPbrID, "uRoughness");
                    uniformPbrSmoothness = GL.GetUniformLocation(pgmPbrID, "uSmoothness");
                    uniformPbrNormalScale = GL.GetUniformLocation(pgmPbrID, "uNormalScale");
                    uniformPbrOcclusionStrength = GL.GetUniformLocation(pgmPbrID, "uOcclusionStrength");
                    uniformPbrAlphaCutoff = GL.GetUniformLocation(pgmPbrID, "uAlphaCutoff");
                    uniformPbrClearCoat = GL.GetUniformLocation(pgmPbrID, "uClearCoat");
                    uniformPbrClearCoatRoughness = GL.GetUniformLocation(pgmPbrID, "uClearCoatRoughness");
                    uniformPbrTransmission = GL.GetUniformLocation(pgmPbrID, "uTransmission");
                    uniformPbrAlphaMode = GL.GetUniformLocation(pgmPbrID, "uAlphaMode");
                    uniformPbrWorkflowMode = GL.GetUniformLocation(pgmPbrID, "uWorkflowMode");
                    uniformPbrMaskPackingKind = GL.GetUniformLocation(pgmPbrID, "uMaskPackingKind");
                    uniformPbrInvertRoughnessMap = GL.GetUniformLocation(pgmPbrID, "uInvertRoughnessMap");
                    uniformPbrIsUnlit = GL.GetUniformLocation(pgmPbrID, "uIsUnlit");
                    uniformPbrHasBaseColorMap = GL.GetUniformLocation(pgmPbrID, "uHasBaseColorMap");
                    uniformPbrHasNormalMap = GL.GetUniformLocation(pgmPbrID, "uHasNormalMap");
                    uniformPbrHasMaskMap = GL.GetUniformLocation(pgmPbrID, "uHasMaskMap");
                    uniformPbrHasOcclusionMap = GL.GetUniformLocation(pgmPbrID, "uHasOcclusionMap");
                    uniformPbrHasEmissionMap = GL.GetUniformLocation(pgmPbrID, "uHasEmissionMap");
                }
                catch
                {
                    pgmPbrID = 0;
                }

                pgmGreenID = CreateShaderProgram(glslVersion, precision, vsSkeletonSource, fsGreenSource, nameof(pgmGreenID));
                uniformModelMatrixGreen = GL.GetUniformLocation(pgmGreenID, "modelMatrix");
                uniformViewMatrixGreen = GL.GetUniformLocation(pgmGreenID, "viewMatrix");
                uniformProjMatrixGreen = GL.GetUniformLocation(pgmGreenID, "projMatrix");

                pgmYellowID = CreateShaderProgram(glslVersion, precision, vsSkeletonSource, fsYellowSource, nameof(pgmYellowID));
                uniformModelMatrixYellow = GL.GetUniformLocation(pgmYellowID, "modelMatrix");
                uniformViewMatrixYellow = GL.GetUniformLocation(pgmYellowID, "viewMatrix");
                uniformProjMatrixYellow = GL.GetUniformLocation(pgmYellowID, "projMatrix");

                pgmRedID = CreateShaderProgram(glslVersion, precision, vsSkeletonSource, fsRedSource, nameof(pgmRedID));
                uniformModelMatrixRed = GL.GetUniformLocation(pgmRedID, "modelMatrix");
                uniformViewMatrixRed = GL.GetUniformLocation(pgmRedID, "viewMatrix");
                uniformProjMatrixRed = GL.GetUniformLocation(pgmRedID, "projMatrix");

                pgmSceneInstancedID = CreateShaderProgram(glslVersion, precision, vsSceneInstancedSource, fsSceneInstancedSource, nameof(pgmSceneInstancedID));
                uniformViewMatrixSceneInstanced = GL.GetUniformLocation(pgmSceneInstancedID, "viewMatrix");
                uniformProjMatrixSceneInstanced = GL.GetUniformLocation(pgmSceneInstancedID, "projMatrix");
                uniformSceneInstancedMainTex = GL.GetUniformLocation(pgmSceneInstancedID, "uMainTex");
                uniformSceneInstancedHasTexture = GL.GetUniformLocation(pgmSceneInstancedID, "uHasTexture");
                uniformSceneInstancedAlphaTest = GL.GetUniformLocation(pgmSceneInstancedID, "uAlphaTest");
                uniformSceneInstancedCameraPos = GL.GetUniformLocation(pgmSceneInstancedID, "uCameraPos");

                // Force clean viewport & GPU buffer/texture re-upload if the GL context was re-initialized while geometry is loaded.
                lastWidth = 0;
                lastHeight = 0;
                vao = 0;
                if (isAvatarMode)
                {
                    UpdateSkeletonVertices();
                }

                var cachedTextures = meshGroupPreviewSourceSubMeshTextures ?? meshPreviewSourceSubMeshTextures;
                var cachedWidths = meshGroupPreviewSourceSubMeshTexWidths ?? meshPreviewSourceSubMeshTexWidths;
                var cachedHeights = meshGroupPreviewSourceSubMeshTexHeights ?? meshPreviewSourceSubMeshTexHeights;
                var cachedMap = meshGroupPreviewSourceSubMeshTextureMap ?? meshPreviewSourceSubMeshTextureMap;
                if (previewMaterialMode && cachedTextures != null && cachedTextures.Any(t => t != null))
                {
                    lock (textureLock)
                    {
                        if (!hasPendingSubMeshTextures)
                        {
                            pendingSubMeshTextures = cachedTextures;
                            pendingSubMeshTexWidths = cachedWidths;
                            pendingSubMeshTexHeights = cachedHeights;
                            pendingSubMeshTextureMap = cachedMap;
                            hasPendingSubMeshTextures = true;
                        }
                    }
                }

                if (vertexData != null || hasPendingScene3DUpload || isScene3DMode)
                {
                    if (isScene3DMode && sceneUniqueGpuMeshes == null && !hasPendingScene3DUpload && activeSceneSnapshot != null && activeSceneViewModel != null)
                    {
                        LoadFullScene3D(activeSceneSnapshot, activeSceneViewModel);
                    }
                    RequestNextFrameRendering();
                }
            }
            catch (Exception ex)
            {
                GpuErrorOccurred?.Invoke($"OpenGL initialization failed: {ex.Message}");
            }
        }

        protected override void OnOpenGlDeinit(GlInterface gl)
        {
            try
            {
                DeleteMaterialShaderFrame();
                CleanupBuffers();
                DeleteProgramIfCreated(ref pgmID);
                DeleteProgramIfCreated(ref pgmColorID);
                DeleteProgramIfCreated(ref pgmBlackID);
                DeleteProgramIfCreated(ref pgmTexID);
                DeleteProgramIfCreated(ref pgmPbrID);
                DeleteProgramIfCreated(ref pgmGreenID);
                DeleteProgramIfCreated(ref pgmYellowID);
                CleanupScene3DGpuResources();
                supportsBaseInstanceDraw = false;
                DeleteProgramIfCreated(ref pgmSceneInstancedID);
                DeleteProgramIfCreated(ref pgmRedID);
                DeletePreviewTextures();
                lastWidth = 0;
                lastHeight = 0;
            }
            catch
            {
            }
        }

        private int CreateShaderProgram(string glslVersion, string precision, string vertexSource, string fragmentSource, string programName)
        {
            int programId = GL.CreateProgram();
            LoadShaderFromString($"{glslVersion}\n{vertexSource}", ShaderType.VertexShader, programId, out _);
            LoadShaderFromString($"{glslVersion}\n{precision}\n{fragmentSource}", ShaderType.FragmentShader, programId, out _);
            GL.LinkProgram(programId);

            GL.GetProgram(programId, GetProgramParameterName.LinkStatus, out int status);
            if (status == 0)
            {
                string log = GL.GetProgramInfoLog(programId);
                throw new Exception($"Shader link error ({programName}): {log}");
            }

            return programId;
        }

        private void LoadShaderFromString(string source, ShaderType type, int program, out int shaderId)
        {
            shaderId = GL.CreateShader(type);
            GL.ShaderSource(shaderId, source);
            GL.CompileShader(shaderId);

            GL.GetShader(shaderId, ShaderParameter.CompileStatus, out int status);
            if (status == 0)
            {
                string log = GL.GetShaderInfoLog(shaderId);
                throw new Exception($"GL Shader compile error ({type}): {log}");
            }

            GL.AttachShader(program, shaderId);
            GL.DeleteShader(shaderId);
        }

        private static void DeleteProgramIfCreated(ref int programId)
        {
            if (programId != 0)
            {
                GL.DeleteProgram(programId);
                programId = 0;
            }
        }

        private void ChangeGLSize(double width, double height)
        {
            GL.Viewport(0, 0, (int)Math.Max(1, width), (int)Math.Max(1, height));

            if (width <= height)
            {
                float k = (float)(width / (height == 0 ? 1 : height));
                projMatrixData = Matrix4.CreateScale(1, k, PreviewDepthScale);
            }
            else
            {
                float k = (float)(height / (width == 0 ? 1 : width));
                projMatrixData = Matrix4.CreateScale(k, 1, PreviewDepthScale);
            }
        }

        private void CreateVBO(out int vboAddress, Vector2[]? data, int address)
        {
            if (address < 0 || data == null)
            {
                vboAddress = 0;
                return;
            }

            GL.GenBuffers(1, out vboAddress);
            vbos.Add(vboAddress);
            GL.BindBuffer(BufferTarget.ArrayBuffer, vboAddress);
            GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(data.Length * 8), data, BufferUsageHint.StaticDraw);
            GL.VertexAttribPointer(address, 2, VertexAttribPointerType.Float, false, 0, 0);
            GL.EnableVertexAttribArray(address);
        }

        private void CreateVBO(out int vboAddress, Vector3[]? data, int address, BufferUsageHint usage = BufferUsageHint.StaticDraw)
        {
            if (address < 0 || data == null)
            {
                vboAddress = 0;
                return;
            }

            GL.GenBuffers(1, out vboAddress);
            vbos.Add(vboAddress);
            GL.BindBuffer(BufferTarget.ArrayBuffer, vboAddress);
            GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(data.Length * 12), data, usage);
            GL.VertexAttribPointer(address, 3, VertexAttribPointerType.Float, false, 0, 0);
            GL.EnableVertexAttribArray(address);
        }

        private void CreateVBO(out int vboAddress, Vector4[]? data, int address)
        {
            if (address < 0 || data == null)
            {
                vboAddress = 0;
                return;
            }

            GL.GenBuffers(1, out vboAddress);
            vbos.Add(vboAddress);
            GL.BindBuffer(BufferTarget.ArrayBuffer, vboAddress);
            GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(data.Length * 16), data, BufferUsageHint.StaticDraw);
            GL.VertexAttribPointer(address, 4, VertexAttribPointerType.Float, false, 0, 0);
            GL.EnableVertexAttribArray(address);
        }

        private void CreateEBO(out int address, int[]? data)
        {
            if (data == null)
            {
                address = 0;
                return;
            }

            GL.GenBuffers(1, out address);
            vbos.Add(address);
            GL.BindBuffer(BufferTarget.ElementArrayBuffer, address);
            GL.BufferData(BufferTarget.ElementArrayBuffer, (IntPtr)(data.Length * sizeof(int)), data, BufferUsageHint.StaticDraw);
        }

        internal static bool ShouldCreateWireframeVao(bool avatarMode, int currentWireframeMode)
        {
            return avatarMode || currentWireframeMode == 1 || currentWireframeMode == 2;
        }

        internal static int[] BuildWireframeLineIndices(ReadOnlySpan<int> triangleIndices)
        {
            int triangleCount = triangleIndices.Length / 3;
            if (triangleCount <= 0)
            {
                return Array.Empty<int>();
            }

            int[] lineIndices = new int[triangleCount * 6];
            int dst = 0;
            int limit = triangleCount * 3;
            for (int i = 0; i < limit; i += 3)
            {
                int i0 = triangleIndices[i];
                int i1 = triangleIndices[i + 1];
                int i2 = triangleIndices[i + 2];
                lineIndices[dst] = i0;
                lineIndices[dst + 1] = i1;
                lineIndices[dst + 2] = i1;
                lineIndices[dst + 3] = i2;
                lineIndices[dst + 4] = i2;
                lineIndices[dst + 5] = i0;
                dst += 6;
            }

            return lineIndices;
        }

        private void BindSolidAttribsAndEBO()
        {
            if (vertexData == null || vertexData.Length == 0 || indiceData == null || indiceData.Length == 0)
            {
                vboPosition = 0;
                vboNormal = 0;
                return;
            }

            if (vboPosition == 0)
            {
                CreateVBO(out vboPosition, vertexData, LocationPosition, isAvatarMode ? BufferUsageHint.DynamicDraw : BufferUsageHint.StaticDraw);
            }
            else
            {
                GL.BindBuffer(BufferTarget.ArrayBuffer, vboPosition);
                GL.VertexAttribPointer(LocationPosition, 3, VertexAttribPointerType.Float, false, 0, 0);
                GL.EnableVertexAttribArray(LocationPosition);
            }

            var activeNormals = normalMode == 0
                ? (normalData ?? normal2Data)
                : (normal2Data ?? normalData);
            if (activeNormals != null)
            {
                CreateVBO(out vboNormal, activeNormals, LocationNormal, isAvatarMode ? BufferUsageHint.DynamicDraw : BufferUsageHint.StaticDraw);
            }
            else
            {
                vboNormal = 0;
            }

            if (colorData != null)
            {
                CreateVBO(out _, colorData, LocationColor);
            }

            if (uvData != null)
            {
                CreateVBO(out _, uvData, LocationTexCoord);
            }

            CreateEBO(out _, indiceData);
            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
        }

        private void EnsureWireframeVAO()
        {
            if (vaoWireframe != 0 || indiceData == null || vboPosition == 0)
            {
                return;
            }

            var lineIndices = BuildWireframeLineIndices(indiceData);
            if (lineIndices.Length == 0)
            {
                return;
            }

            GL.GenVertexArrays(1, out vaoWireframe);
            GL.BindVertexArray(vaoWireframe);
            GL.BindBuffer(BufferTarget.ArrayBuffer, vboPosition);
            GL.VertexAttribPointer(LocationPosition, 3, VertexAttribPointerType.Float, false, 0, 0);
            GL.EnableVertexAttribArray(LocationPosition);
            CreateEBO(out _, lineIndices);
            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
            GL.BindVertexArray(0);
        }

        private void CreateVAO()
        {
            CleanupBuffers(isAvatarMode);

            GL.GenVertexArrays(1, out vao);
            GL.BindVertexArray(vao);
            BindSolidAttribsAndEBO();
            GL.BindVertexArray(0);

            // Wireframe VAO is built lazily only when wireframe/avatar mode actually renders it.
            if (ShouldCreateWireframeVao(isAvatarMode, wireFrameMode))
            {
                EnsureWireframeVAO();
            }

            Vector3[]? localSkeletonVerts = null;
            lock (skeletonLock)
            {
                if (pendingSkeletonVertices != null)
                {
                    localSkeletonVerts = pendingSkeletonVertices;
                    pendingSkeletonVertices = null;
                }
            }

            if (localSkeletonVerts != null)
            {
                CreateSkeletonVAO(localSkeletonVerts);
            }
        }

        private void CreateSkeletonVAO(Vector3[] vertices)
        {
            if (vaoSkeleton != 0)
            {
                GL.DeleteVertexArrays(1, ref vaoSkeleton);
                vaoSkeleton = 0;
            }
            if (vboSkeleton != 0)
            {
                GL.DeleteBuffer(vboSkeleton);
                vbos.Remove(vboSkeleton);
                vboSkeleton = 0;
            }

            if (vertices.Length == 0)
            {
                return;
            }

            GL.GenVertexArrays(1, out vaoSkeleton);
            GL.BindVertexArray(vaoSkeleton);

            GL.GenBuffers(1, out vboSkeleton);
            vbos.Add(vboSkeleton);
            GL.BindBuffer(BufferTarget.ArrayBuffer, vboSkeleton);
            GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(vertices.Length * 12), vertices, isAvatarMode ? BufferUsageHint.DynamicDraw : BufferUsageHint.StaticDraw);
            GL.VertexAttribPointer(LocationPosition, 3, VertexAttribPointerType.Float, false, 0, 0);
            GL.EnableVertexAttribArray(LocationPosition);

            GL.BindVertexArray(0);
        }

        private void CleanupBuffers(bool keepSkeleton = false)
        {
            if (vao != 0)
            {
                GL.DeleteVertexArrays(1, ref vao);
                vao = 0;
            }
            if (vaoWireframe != 0)
            {
                GL.DeleteVertexArrays(1, ref vaoWireframe);
                vaoWireframe = 0;
            }
            if (!keepSkeleton)
            {
                if (vaoSkeleton != 0)
                {
                    GL.DeleteVertexArrays(1, ref vaoSkeleton);
                    vaoSkeleton = 0;
                }
                if (vboSkeleton != 0)
                {
                    GL.DeleteBuffer(vboSkeleton);
                    vbos.Remove(vboSkeleton);
                    vboSkeleton = 0;
                }
            }
            if (vbos.Count > 0)
            {
                if (keepSkeleton && vboSkeleton != 0)
                {
                    var toDelete = vbos.Where(x => x != vboSkeleton).ToArray();
                    if (toDelete.Length > 0)
                    {
                        GL.DeleteBuffers(toDelete.Length, toDelete);
                        foreach (var id in toDelete)
                        {
                            vbos.Remove(id);
                        }
                    }
                }
                else
                {
                    int[] arr = vbos.ToArray();
                    GL.DeleteBuffers(arr.Length, arr);
                    vbos.Clear();
                }
            }
            vboPosition = 0;
            vboNormal = 0;
        }

        private sealed class AvaloniaBindingsContext : IBindingsContext
        {
            private readonly GlInterface _gl;

            public AvaloniaBindingsContext(GlInterface gl)
            {
                _gl = gl;
            }

            public IntPtr GetProcAddress(string procName)
            {
                return _gl.GetProcAddress(procName);
            }
        }
    }
}
