using System;
using static AssetStudio.Avalonia.Services.Viewport.SceneGlProgramFactory;
using System.Collections.Generic;
using System.Linq;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Viewport;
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
	mat3 m3 = mat3(modelMatrix);
	float det = determinant(m3);
	mat3 normalMat = abs(det) > 1e-8 ? transpose(inverse(m3)) : m3;
	vec3 wn = normalMat * normalDirection;
	normal = length(wn) > 1e-5 ? normalize(wn) : normalDirection;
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
	}

	vec3 emission = max(vEmissionAndMode.rgb, vec3(0.0));
	if (isUnlit == 1)
	{
		vec3 unlit = albedo + emission;
		outputColor = vec4(sceneLinearToSrgb(sceneAcesToneMap(unlit)), outAlpha);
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
vec3 simpleLinearToSrgb(vec3 c)
{
	vec3 x = clamp(c, 0.0, 1.0);
	vec3 lo = x * 12.92;
	vec3 hi = 1.055 * pow(max(x, vec3(1e-6)), vec3(1.0 / 2.4)) - 0.055;
	return mix(lo, hi, step(vec3(0.0031308), x));
}
void main()
{
	vec3 unitNormal = normalize(normal);
	float nDotProduct = clamp(dot(unitNormal, vec3(0.707, 0.0, 0.707)), 0.0, 1.0);
	vec2 ContributionWeightsSqrt = vec2(0.5, 0.5) + vec2(0.5, -0.5) * unitNormal.y;
	vec2 ContributionWeights = ContributionWeightsSqrt * ContributionWeightsSqrt;
	vec3 color = nDotProduct * vec3(1.0, 0.957, 0.839) / 3.14159;
	color += vec3(0.779, 0.716, 0.453) * ContributionWeights.y;
	color += vec3(0.368, 0.477, 0.735) * ContributionWeights.x;
	outputColor = vec4(simpleLinearToSrgb(color) * materialTint.rgb, materialTint.a);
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
	mat3 m3 = mat3(modelMatrix);
	float det = determinant(m3);
	mat3 normalMat = abs(det) > 1e-8 ? transpose(inverse(m3)) : m3;
	vec3 wn = normalMat * normalDirection;
	normal = length(wn) > 1e-5 ? normalize(wn) : normalDirection;
	texCoord = vec2(vertexTexCoord.x, 1.0 - vertexTexCoord.y); 
}";

        private const string fsTexSource = @"
in vec3 normal;
in vec2 texCoord;
layout(location = 0) out vec4 outputColor;
uniform sampler2D mainTex;
uniform vec4 materialTint;
vec3 texLinearToSrgb(vec3 c)
{
	vec3 x = clamp(c, 0.0, 1.0);
	vec3 lo = x * 12.92;
	vec3 hi = 1.055 * pow(max(x, vec3(1e-6)), vec3(1.0 / 2.4)) - 0.055;
	return mix(lo, hi, step(vec3(0.0031308), x));
}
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
	outputColor = vec4(texColor.rgb * materialTint.rgb * texLinearToSrgb(lightColor), texColor.a * materialTint.a);
}";

        private const string vsSkinnedPbrSource = @"
layout(location = 0) in vec3 vertexPosition;
layout(location = 1) in vec3 normalDirection;
layout(location = 3) in vec2 vertexTexCoord;
layout(location = 4) in vec2 vertexTexCoord1;
layout(location = 5) in vec4 vertexTangent;
uniform mat4 modelMatrix;
uniform mat4 viewMatrix;
uniform mat4 projMatrix;
uniform int uHasUv1;
out vec3 vWorldPos;
out vec4 vWorldNormal;
out vec4 vTexCoords;
out vec4 vWorldTangent;
out vec3 vNormalMat0;
out vec3 vNormalMat1;
out vec3 vNormalMat2;
void main()
{
	vec4 worldPos = modelMatrix * vec4(vertexPosition, 1.0);
	gl_Position = projMatrix * viewMatrix * worldPos;
	vWorldPos = worldPos.xyz;
	mat3 m3 = mat3(modelMatrix);
	float det = determinant(m3);
	mat3 normalMat = abs(det) > 1e-8 ? transpose(inverse(m3)) : m3;
	vec3 wn = normalMat * normalDirection;
	float detSign = det < 0.0 ? -1.0 : 1.0;
	vWorldNormal = vec4(length(wn) > 1e-5 ? normalize(wn) : vec3(0.0, 1.0, 0.0), detSign);
	vNormalMat0 = normalMat[0];
	vNormalMat1 = normalMat[1];
	vNormalMat2 = normalMat[2];
	vec2 uv0 = vec2(vertexTexCoord.x, 1.0 - vertexTexCoord.y);
	vec2 uv1 = uHasUv1 != 0 ? vec2(vertexTexCoord1.x, 1.0 - vertexTexCoord1.y) : uv0;
	vTexCoords = vec4(uv0, uv1);
	vec3 wt = m3 * vertexTangent.xyz;
	float wtLen = length(wt);
	float handedness = abs(vertexTangent.w) > 1e-5 ? (vertexTangent.w < 0.0 ? -1.0 : 1.0) : 1.0;
	vWorldTangent = wtLen > 1e-5 ? vec4(wt / wtLen, handedness * detSign) : vec4(0.0);
}";

        private const string fsSkinnedPbrSource = @"
in vec3 vWorldPos;
in vec4 vWorldNormal;
in vec4 vTexCoords;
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
uniform vec4 uTint;
uniform vec4 uUvScaleOffset;
uniform vec4 uNormalUvScaleOffset;
uniform vec4 uMaskUvScaleOffset;
uniform vec4 uEmissionUvScaleOffset;
uniform vec4 uDetailUvScaleOffset;
uniform vec4 uHeightUvScaleOffset;
uniform int uBaseUsesUv1;
uniform int uDetailUsesUv1;
uniform float uMetallic;
uniform float uRoughness;
uniform float uAlphaCutoff;
uniform int uIsUnlit;
uniform int uAlphaMode;
uniform vec3 uEmissionColor;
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
uniform vec3 uCameraPos;
layout(location = 0) out vec4 outputColor;

const float SKINNED_PI = 3.14159265359;

vec3 skinnedSrgbToLinear(vec3 c)
{
	vec3 x = max(c, vec3(0.0));
	vec3 lo = x / 12.92;
	vec3 hi = pow(max((x + 0.055) / 1.055, vec3(0.0)), vec3(2.4));
	return mix(lo, hi, step(vec3(0.04045), x));
}

vec3 skinnedDecodeColorTex(vec3 c, int isAlreadyLinear)
{
	return isAlreadyLinear != 0 ? max(c, vec3(0.0)) : skinnedSrgbToLinear(c);
}

vec3 skinnedLinearToSrgb(vec3 c)
{
	vec3 x = clamp(c, 0.0, 1.0);
	vec3 lo = x * 12.92;
	vec3 hi = 1.055 * pow(max(x, vec3(1e-6)), vec3(1.0 / 2.4)) - 0.055;
	return mix(lo, hi, step(vec3(0.0031308), x));
}

vec3 skinnedAcesToneMap(vec3 x)
{
	return clamp((x * (2.51 * x + 0.03)) / max(x * (2.43 * x + 0.59) + 0.14, vec3(1e-5)), 0.0, 1.0);
}

vec2 skinnedTransformUv(vec2 baseUv, vec4 st)
{
	return vec2(
		baseUv.x * st.x + st.z,
		1.0 - ((1.0 - baseUv.y) * st.y + st.w));
}

float skinnedRemap01(float val, vec2 range)
{
	return clamp(mix(range.x, range.y, clamp(val, 0.0, 1.0)), 0.0, 1.0);
}

bool skinnedBuildTangentFrame(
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

vec3 skinnedDecodeNormalSample(vec4 ns, int encoding, int flipGreen, float scale)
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

vec3 skinnedBlendDetailNormalRnm(vec3 baseN, vec3 detailN)
{
	vec3 t = baseN + vec3(0.0, 0.0, 1.0);
	vec3 u = detailN * vec3(-1.0, -1.0, 1.0);
	float denom = max(t.z, 1e-4);
	vec3 r = t * (dot(t, u) / denom) - u;
	return length(r) > 1e-5 ? normalize(r) : baseN;
}

float skinnedDistGgx(float ndoth, float roughness)
{
	float a = roughness * roughness;
	float a2 = a * a;
	float d = ndoth * ndoth * (a2 - 1.0) + 1.0;
	return a2 / max(SKINNED_PI * d * d, 1e-6);
}

float skinnedDistGgxAniso(float ndoth, float tdoth, float bdoth, float at, float ab)
{
	float a2 = at * ab;
	vec3 v = vec3(ab * tdoth, at * bdoth, a2 * ndoth);
	float v2 = dot(v, v);
	float w2 = a2 / max(v2, 1e-6);
	return a2 * w2 * w2 / SKINNED_PI;
}

float skinnedGeomSmith(float ndotv, float ndotl, float roughness)
{
	float r = roughness + 1.0;
	float k = (r * r) * 0.125;
	float gv = ndotv / max(ndotv * (1.0 - k) + k, 1e-5);
	float gl = ndotl / max(ndotl * (1.0 - k) + k, 1e-5);
	return gv * gl;
}

float skinnedVisSmithAniso(float ndotv, float ndotl, float tdotv, float bdotv, float tdotl, float bdotl, float at, float ab)
{
	float gv = ndotl * length(vec3(at * tdotv, ab * bdotv, ndotv));
	float gl = ndotv * length(vec3(at * tdotl, ab * bdotl, ndotl));
	return 0.5 / max(gv + gl, 1e-5);
}

vec3 skinnedEvalLight(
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
			float D = skinnedDistGgxAniso(ndoth, dot(T, H), dot(B, H), at, ab);
			float vis = skinnedVisSmithAniso(ndotv, ndotl, dot(T, V), dot(B, V), dot(T, L), dot(B, L), at, ab);
			spec = D * vis * F;
		}
		else
		{
			float D = skinnedDistGgx(ndoth, roughness);
			float G = skinnedGeomSmith(ndotv, ndotl, roughness);
			spec = (D * G * F) / max(4.0 * ndotv * ndotl, 0.0001);
		}

		vec3 diff = (vec3(1.0) - F) * kdBase * (1.0 - transmission) / SKINNED_PI;
		vec3 baseLobe = (diff + spec) * ndotl;

		if (clearCoat > 1e-4)
		{
			float coatD = skinnedDistGgx(ndoth, clearCoatRoughness);
			float coatG = skinnedGeomSmith(ndotv, ndotl, clearCoatRoughness);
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
		result += (vec3(1.0) - transF) * albedo * transmission * (0.65 * backNdotL + 0.35 * wrapBack) / SKINNED_PI * radiance;
	}

	if (sssMask > 1e-4)
	{
		float wrapDiff = max((ndotlRaw + 0.5) / 1.5, 0.0) * (1.0 - ndotl * 0.5);
		float backScatter = pow(clamp(dot(V, -L), 0.0, 1.0), 2.5) * 0.5 + max(-ndotlRaw, 0.0) * 0.35;
		result += sssMask * sssColor * albedo * (wrapDiff + backScatter) / SKINNED_PI * radiance;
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
	bool hasTangentFrame = skinnedBuildTangentFrame(Ngeom, vWorldTangent, dp1, dp2, duv1, duv2, tangentT, tangentB);

	vec3 toCam = uCameraPos - vWorldPos;
	vec3 V = length(toCam) > 1e-5 ? normalize(toCam) : vec3(0.0, 0.0, -1.0);

	vec2 uvBase = skinnedTransformUv(rawBaseUv, uUvScaleOffset);
	vec2 uvNormal = skinnedTransformUv(rawBaseUv, uNormalUvScaleOffset);
	vec2 uvMask = skinnedTransformUv(rawBaseUv, uMaskUvScaleOffset);
	vec2 uvEmission = skinnedTransformUv(rawBaseUv, uEmissionUvScaleOffset);
	vec2 uvDetail = skinnedTransformUv(rawDetailUv, uDetailUvScaleOffset);

	float hScaleEff = uParallaxScale > 1e-5 ? uParallaxScale : uHeightScale;
	if (uHasHeightMap > 0.5 && abs(hScaleEff) > 1e-5 && hasTangentFrame)
	{
		vec2 uvHeight = skinnedTransformUv(rawBaseUv, uHeightUvScaleOffset);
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

	vec3 albedo = skinnedSrgbToLinear(uTint.rgb);
	float alpha = uTint.a;
	float baseTexAlpha = alpha;
	if (uHasTexture == 1)
	{
		vec4 texColor = texture(uBaseMap, uvBase);
		albedo *= skinnedDecodeColorTex(texColor.rgb, uBaseIsSrgbTex);
		baseTexAlpha = texColor.a;
		alpha *= texColor.a;
	}

	float metallic = clamp(uMetallic, 0.0, 1.0);
	float roughness = clamp(uRoughness, 0.04, 1.0);
	float alphaCutoff = clamp(uAlphaCutoff, 0.02, 0.98);

	float outAlpha = 1.0;
	if (uAlphaMode == 1)
	{
		if (alpha < alphaCutoff)
		{
			discard;
		}
		outAlpha = 1.0;
	}
	else if (uAlphaTest == 1 && uAlphaMode == 0)
	{
		if (alpha < max(alphaCutoff, 0.35))
		{
			discard;
		}
		outAlpha = 1.0;
	}
	else if (uAlphaMode == 2 || uTint.a < 0.99)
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
			metallic = skinnedRemap01(mask.r, uMetallicRemap);
			roughness = clamp(1.0 - skinnedRemap01(mask.a, uSmoothnessRemap), 0.04, 1.0);
		}
		else if (uMaskPackingKind == 2)
		{
			metallic = skinnedRemap01(mask.r, uMetallicRemap);
			ao = mix(1.0, skinnedRemap01(mask.g, uAoRemap), occStrength);
			detailMask = clamp(mask.b, 0.0, 1.0);
			roughness = clamp(1.0 - skinnedRemap01(mask.a, uSmoothnessRemap), 0.04, 1.0);
		}
		else if (uMaskPackingKind == 3)
		{
			roughness = clamp(mask.g, 0.04, 1.0);
			metallic = skinnedRemap01(mask.b, uMetallicRemap);
		}
		else if (uMaskPackingKind == 4)
		{
			ao = mix(1.0, skinnedRemap01(mask.g, uAoRemap), occStrength);
		}
		else if (uMaskPackingKind == 5)
		{
			ao = mix(1.0, skinnedRemap01(mask.r, uAoRemap), occStrength);
			roughness = clamp(mask.g, 0.04, 1.0);
			metallic = skinnedRemap01(mask.b, uMetallicRemap);
		}
		else if (uMaskPackingKind == 6)
		{
			specColor = skinnedDecodeColorTex(mask.rgb, uMaskIsSrgbTex);
			roughness = clamp(1.0 - skinnedRemap01(mask.a, uSmoothnessRemap), 0.04, 1.0);
		}
		else if (uMaskPackingKind == 7)
		{
			roughness = clamp(mask.r, 0.04, 1.0);
			metallic = skinnedRemap01(mask.g, uMetallicRemap);
			ao = mix(1.0, skinnedRemap01(mask.b, uAoRemap), occStrength);
		}
		else if (uMaskPackingKind == 8)
		{
			metallic = skinnedRemap01(mask.r, uMetallicRemap);
			roughness = clamp(mask.g, 0.04, 1.0);
			ao = mix(1.0, skinnedRemap01(mask.b, uAoRemap), occStrength);
		}
		else if (uMaskPackingKind == 9)
		{
			roughness = clamp(1.0 - skinnedRemap01(baseTexAlpha, uSmoothnessRemap), 0.04, 1.0);
		}
	}
	if ((uSmoothnessFromAlbedoAlpha != 0 || uMaskPackingKind == 9) && uHasTexture == 1)
	{
		roughness = clamp(1.0 - skinnedRemap01(baseTexAlpha, uSmoothnessRemap), 0.04, 1.0);
	}

	if (uHasDetailAlbedoMap > 0.5)
	{
		vec3 detailAlb = skinnedDecodeColorTex(texture(uDetailAlbedoMap, uvDetail).rgb, uDetailAlbedoIsSrgbTex);
		float detailWeight = clamp(detailMask * uDetailAlbedoScale, 0.0, 1.0);
		albedo *= mix(vec3(1.0), detailAlb * 2.0, detailWeight);
	}

	vec3 emission = max(uEmissionColor, vec3(0.0));
	if (uHasEmissionMap > 0.5)
	{
		vec3 emTex = skinnedDecodeColorTex(texture(uEmissionMap, uvEmission).rgb, uEmissionIsSrgbTex);
		vec3 emScale = (emission.r + emission.g + emission.b) > 1e-4 ? emission : vec3(1.0);
		emission = emScale * emTex;
	}

	if (uIsUnlit == 1)
	{
		vec3 unlit = albedo + emission;
		outputColor = vec4(skinnedLinearToSrgb(skinnedAcesToneMap(unlit)), outAlpha);
		return;
	}

	vec3 N = Ngeom;
	vec3 tangentNormal = vec3(0.0, 0.0, 1.0);
	bool usedObjectSpaceNormal = false;
	if (uHasNormalMap > 0.5)
	{
		vec4 ns = texture(uNormalMap, uvNormal);
		vec3 decodedN = skinnedDecodeNormalSample(ns, uNormalEncoding, uNormalFlipGreen, uNormalScale);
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
		vec3 detailN = skinnedDecodeNormalSample(dns, uDetailNormalEncoding == 2 ? 0 : uDetailNormalEncoding, uDetailNormalFlipGreen, uDetailNormalScale * detailMask);
		tangentNormal = skinnedBlendDetailNormalRnm(tangentNormal, detailN);
	}

	if ((uHasNormalMap > 0.5 && !usedObjectSpaceNormal) || uHasDetailNormalMap > 0.5)
	{
		vec3 basisN = usedObjectSpaceNormal ? N : Ngeom;
		vec3 tEff = tangentT;
		vec3 bEff = tangentB;
		if (usedObjectSpaceNormal)
		{
			skinnedBuildTangentFrame(basisN, vWorldTangent, dp1, dp2, duv1, duv2, tEff, bEff);
		}
		if (hasTangentFrame || usedObjectSpaceNormal)
		{
			vec3 perturbed = mat3(tEff, bEff, basisN) * tangentNormal;
			N = length(perturbed) > 1e-5 ? normalize(perturbed) : basisN;
		}
	}

	vec3 keyDir = normalize(vec3(-0.42, 0.72, -0.55));
	vec3 keyColor = vec3(2.35, 2.28, 2.15);
	vec3 fillDir = normalize(vec3(0.65, 0.38, -0.45));
	vec3 fillColor = vec3(0.68, 0.78, 0.94);
	vec3 rimDir = normalize(vec3(0.25, 0.55, 0.78));
	vec3 rimColor = vec3(0.55, 0.62, 0.75);
	vec3 ambientBase = vec3(0.34, 0.36, 0.40);

	if (uIsToon > 0.5)
	{
		float ndotl = dot(N, keyDir);
		float cel = smoothstep(0.02, 0.12, ndotl);
		vec3 keyTint = clamp(keyColor * 0.52 + vec3(0.45), vec3(0.45), vec3(1.35));
		vec3 shadowTint = clamp(ambientBase * 1.9 + fillColor * 0.25, vec3(0.42), vec3(0.88));
		vec3 shadowAlbedo = albedo * shadowTint;
		vec3 litColor = mix(shadowAlbedo, albedo * keyTint, cel);
		float ndotvToon = max(dot(N, V), 0.0);
		float rim = pow(clamp(1.0 - ndotvToon, 0.0, 1.0), 3.2) * smoothstep(0.0, 0.45, ndotl + 0.35) * 0.22;
		vec3 toonHdr = litColor * ao + albedo * rim + emission;
		outputColor = vec4(skinnedLinearToSrgb(skinnedAcesToneMap(toonHdr)), outAlpha);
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

	vec3 bounceDir = normalize(vec3(0.0, -1.0, 0.0));
	vec3 bounceColor = ambientBase * 0.72;

	vec3 direct = skinnedEvalLight(N, anisoT, anisoB, V, keyDir, keyColor, albedo, kdBase, f0, roughness, aniso, coat, coatRough, transEff, sssMask, sssColor)
		+ skinnedEvalLight(N, anisoT, anisoB, V, fillDir, fillColor, albedo, kdBase, f0, roughness, aniso, coat, coatRough, transEff, sssMask, sssColor)
		+ skinnedEvalLight(N, anisoT, anisoB, V, rimDir, rimColor, albedo, kdBase, f0, roughness, aniso, coat, coatRough, transEff, sssMask, sssColor)
		+ skinnedEvalLight(N, anisoT, anisoB, V, bounceDir, bounceColor, albedo, kdBase, f0, roughness, aniso, coat, coatRough, transEff, sssMask, sssColor);

	float ndotv = max(dot(N, V), 0.001);
	float hemi = N.y * 0.5 + 0.5;
	vec3 envDiff = mix(ambientBase * 0.60, ambientBase * 1.28, hemi);
	vec3 R = reflect(-V, N);
	float reflHemi = clamp(R.y * 0.5 + 0.5, 0.0, 1.0);
	float smoothFactor = 1.0 - roughness;
	vec3 envSpec = mix(ambientBase * 0.30, ambientBase * 1.55, reflHemi) * (smoothFactor * smoothFactor);
	float fresnelPow = pow(clamp(1.0 - ndotv, 0.0, 1.0), 5.0);
	vec3 fIbl = f0 + (max(vec3(smoothFactor * 0.5), f0) - f0) * fresnelPow;
	vec3 ambient = (vec3(1.0) - fIbl) * kdBase * (1.0 - transEff) * envDiff + fIbl * envSpec;
	if (transEff > 1e-4)
	{
		vec3 backEnvDiff = mix(ambientBase * 0.60, ambientBase * 1.28, 1.0 - hemi);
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
		vec3 coatEnvSpec = mix(ambientBase * 0.30, ambientBase * 1.55, reflHemi) * (coatSmooth * coatSmooth);
		ambient = ambient * (1.0 - coat * fCoatAmb) + coat * fCoatAmb * coatEnvSpec;
	}
	ambient *= ao;

	vec3 hdr = ambient + direct + emission;
	outputColor = vec4(skinnedLinearToSrgb(skinnedAcesToneMap(hdr)), outAlpha);
}";

        internal static string SkinnedPbrFragmentShaderSource => fsSkinnedPbrSource;

        private const int LocationPosition = 0;
        private const int LocationNormal = 1;
        private const int LocationColor = 2;
        private const int LocationTexCoord = 3;
        private const int LocationTexCoord1 = 4;
        private const int LocationTangent = 5;

        private Vector2[]? uv1Data;
        private Vector4[]? tangentData;
        private Vector2[]? vaoUv1DataRef;
        private Vector4[]? vaoTangentDataRef;

        // Shader programs
        private int pgmID;
        private int pgmColorID;
        private int pgmBlackID;
        private int pgmTexID;
        private int pgmSkinnedPbrID;
        private int pgmGreenID;
        private int pgmYellowID;
        private int pgmRedID;

        // Skinned PBR uniform locations (Avatar / AnimationClip)
        private int uniformModelMatrixSkinnedPbr;
        private int uniformViewMatrixSkinnedPbr;
        private int uniformProjMatrixSkinnedPbr;
        private int uniformSkinnedPbrCameraPos;
        private int uniformSkinnedPbrHasUv1 = -1;
        private int uniformSkinnedPbrBaseMap;
        private int uniformSkinnedPbrNormalMap;
        private int uniformSkinnedPbrMaskMap;
        private int uniformSkinnedPbrEmissionMap;
        private int uniformSkinnedPbrDetailAlbedoMap = -1;
        private int uniformSkinnedPbrDetailNormalMap = -1;
        private int uniformSkinnedPbrHeightMap = -1;
        private int uniformSkinnedPbrTint;
        private int uniformSkinnedPbrUvScaleOffset;
        private int uniformSkinnedPbrNormalUvScaleOffset = -1;
        private int uniformSkinnedPbrMaskUvScaleOffset = -1;
        private int uniformSkinnedPbrEmissionUvScaleOffset = -1;
        private int uniformSkinnedPbrDetailUvScaleOffset = -1;
        private int uniformSkinnedPbrHeightUvScaleOffset = -1;
        private int uniformSkinnedPbrBaseUsesUv1 = -1;
        private int uniformSkinnedPbrDetailUsesUv1 = -1;
        private int uniformSkinnedPbrMetallic;
        private int uniformSkinnedPbrRoughness;
        private int uniformSkinnedPbrAlphaCutoff;
        private int uniformSkinnedPbrIsUnlit;
        private int uniformSkinnedPbrAlphaMode;
        private int uniformSkinnedPbrEmissionColor;
        private int uniformSkinnedPbrHasTexture;
        private int uniformSkinnedPbrAlphaTest;
        private int uniformSkinnedPbrBaseIsSrgbTex = -1;
        private int uniformSkinnedPbrMaskIsSrgbTex = -1;
        private int uniformSkinnedPbrEmissionIsSrgbTex = -1;
        private int uniformSkinnedPbrDetailAlbedoIsSrgbTex = -1;
        private int uniformSkinnedPbrHasNormalMap;
        private int uniformSkinnedPbrNormalScale;
        private int uniformSkinnedPbrNormalEncoding = -1;
        private int uniformSkinnedPbrNormalFlipGreen = -1;
        private int uniformSkinnedPbrHasMaskMap;
        private int uniformSkinnedPbrMaskPackingKind;
        private int uniformSkinnedPbrHasEmissionMap;
        private int uniformSkinnedPbrHasDetailAlbedoMap = -1;
        private int uniformSkinnedPbrDetailAlbedoScale = -1;
        private int uniformSkinnedPbrHasDetailNormalMap = -1;
        private int uniformSkinnedPbrDetailNormalScale = -1;
        private int uniformSkinnedPbrDetailNormalEncoding = -1;
        private int uniformSkinnedPbrDetailNormalFlipGreen = -1;
        private int uniformSkinnedPbrHasHeightMap = -1;
        private int uniformSkinnedPbrHeightScale = -1;
        private int uniformSkinnedPbrParallaxScale = -1;
        private int uniformSkinnedPbrSmoothnessFromAlbedoAlpha = -1;
        private int uniformSkinnedPbrOcclusionStrength = -1;
        private int uniformSkinnedPbrMetallicRemap = -1;
        private int uniformSkinnedPbrAoRemap = -1;
        private int uniformSkinnedPbrSmoothnessRemap = -1;
        private int uniformSkinnedPbrIsSpecularWorkflow = -1;
        private int uniformSkinnedPbrSpecularColorLinear = -1;
        private int uniformSkinnedPbrClearCoat = -1;
        private int uniformSkinnedPbrClearCoatRoughness = -1;
        private int uniformSkinnedPbrAnisotropy = -1;
        private int uniformSkinnedPbrTransmission = -1;
        private int uniformSkinnedPbrIor = -1;
        private int uniformSkinnedPbrSubsurfaceMask = -1;
        private int uniformSkinnedPbrSubsurfaceColorLinear = -1;
        private int uniformSkinnedPbrIsDoubleSided;
        private int uniformSkinnedPbrIsToon;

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

        private bool supportsBaseInstanceDraw;
        private Services.D3D11AngleInterop? _d3d11AngleInterop;
        private long? _preferredD3D11AdapterLuid;
        private volatile bool _angleZeroCopyRuntimeDisabled;
        private int _angleZeroCopyConsecutiveFailures;
        private nint _angleZeroCopyLastFailedHandle;
        private int _angleZeroCopyLastFailedWidth;
        private int _angleZeroCopyLastFailedHeight;
        private readonly Dictionary<int, (long Bytes, GpuMemoryCategory Category)> _trackedVboEntries = new();
        private long _meshVertexBufferBytes;
        private long _meshIndexBufferBytes;

        internal GpuMemoryCategoryBreakdown CaptureViewportMemoryMetrics()
        {
            var local = new GpuMemoryCategoryBreakdown(
                VertexBuffersBytes: _meshVertexBufferBytes,
                IndexBuffersBytes: _meshIndexBufferBytes);
            return local + _sceneMeshes.CaptureMemoryBreakdown() + _sceneTextures.CaptureMemoryBreakdown();
        }

        private void TrackVboAllocation(int bufferId, long bytes, GpuMemoryCategory category)
        {
            if (bufferId == 0)
            {
                return;
            }
            long clamped = Math.Max(0L, bytes);
            if (_trackedVboEntries.TryGetValue(bufferId, out var previous))
            {
                SubtractTrackedBufferBytes(previous.Bytes, previous.Category);
            }
            _trackedVboEntries[bufferId] = (clamped, category);
            AddTrackedBufferBytes(clamped, category);
        }

        private void UntrackVboAllocation(int bufferId)
        {
            if (bufferId == 0 || !_trackedVboEntries.Remove(bufferId, out var previous))
            {
                return;
            }
            SubtractTrackedBufferBytes(previous.Bytes, previous.Category);
        }

        private void AddTrackedBufferBytes(long bytes, GpuMemoryCategory category)
        {
            if (category == GpuMemoryCategory.IndexBuffers)
            {
                _meshIndexBufferBytes = _meshIndexBufferBytes > long.MaxValue - bytes ? long.MaxValue : _meshIndexBufferBytes + bytes;
            }
            else
            {
                _meshVertexBufferBytes = _meshVertexBufferBytes > long.MaxValue - bytes ? long.MaxValue : _meshVertexBufferBytes + bytes;
            }
        }

        private void SubtractTrackedBufferBytes(long bytes, GpuMemoryCategory category)
        {
            if (category == GpuMemoryCategory.IndexBuffers)
            {
                _meshIndexBufferBytes = Math.Max(0L, _meshIndexBufferBytes - bytes);
            }
            else
            {
                _meshVertexBufferBytes = Math.Max(0L, _meshVertexBufferBytes - bytes);
            }
        }

        private static void DrainGlErrors()
        {
            for (int i = 0; i < 32 && GL.GetError() != ErrorCode.NoError; i++)
            {
            }
        }

        private static void CheckGlError(string operation, long requestedBytes = 0L)
        {
            ErrorCode firstError = ErrorCode.NoError;
            bool sawOom = false;
            for (int i = 0; i < 32; i++)
            {
                ErrorCode err = GL.GetError();
                if (err == ErrorCode.NoError)
                {
                    break;
                }
                if (err == ErrorCode.OutOfMemory)
                {
                    sawOom = true;
                }
                else if (firstError == ErrorCode.NoError)
                {
                    firstError = err;
                }
            }

            if (sawOom)
            {
                throw new GpuMemoryAllocationException(
                    $"OpenGL out of memory during {operation}.",
                    GpuAllocationFailureKind.OutOfDeviceMemory,
                    "OpenGL",
                    requestedBytes: requestedBytes,
                    nativeErrorCode: (int)ErrorCode.OutOfMemory);
            }
            if (firstError != ErrorCode.NoError)
            {
                throw new InvalidOperationException($"OpenGL error {firstError} during {operation}.");
            }
        }

        public long? PreferredD3D11AdapterLuid => _preferredD3D11AdapterLuid;
        internal OpenGlOffscreenContext.Viewport? SharedOpenGlViewport { get; private set; }
        public bool SupportsZeroCopyD3D11Interop => !_angleZeroCopyRuntimeDisabled && _d3d11AngleInterop?.IsAvailable == true;

        protected override void OnOpenGlInit(GlInterface gl)
        {
            try
            {
                GL.LoadBindings(new AvaloniaBindingsContext(gl));

                var version = gl.ContextInfo?.Version;
                isGles = version.HasValue && version.Value.Type == GlProfileType.OpenGLES;
                ReleaseSharedOpenGlViewport();
                DisposeD3D11AngleInterop();
                vao = 0;
                normalRebindVao = 0;
                if (normalRebindForcedKeepTextures)
                {
                    keepExistingTextures = false;
                    normalRebindForcedKeepTextures = false;
                }
                vaoVertexDataRef = null;
                vaoIndiceDataRef = null;
                vaoColorDataRef = null;
                vaoUvDataRef = null;
                vaoUv1DataRef = null;
                vaoTangentDataRef = null;
                vboNormalDataRef = null;
                vaoWireframe = 0;
                vaoSkeleton = 0;
                vboSkeleton = 0;
                vboPosition = 0;
                vboNormal = 0;
                vbos.Clear();
                _trackedVboEntries.Clear();
                _meshVertexBufferBytes = 0L;
                _meshIndexBufferBytes = 0L;
                pgmID = 0;
                pgmColorID = 0;
                pgmBlackID = 0;
                pgmTexID = 0;
                pgmSkinnedPbrID = 0;
                pgmGreenID = 0;
                pgmYellowID = 0;
                pgmRedID = 0;
                materialShaderTexture = 0;
                materialShaderFramebuffer = 0;
                uploadedMaterialShaderFrame = null;
                pendingDeleteMaterialShaderFrame = false;
                sceneSelectionBoxVao = 0;
                sceneSelectionBoxVbo = 0;
                sceneShaderCompositeProgram = 0;
                sceneShaderTransparentCompositeProgram = 0;
                sceneShaderUnifiedPresentProgram = 0;
                sceneShaderCompositeVao = 0;
                sceneShaderColorTexture = 0;
                sceneShaderDepthTexture = 0;
                sceneShaderTransparentColorTexture = 0;
                sceneShaderTransparentDepthTexture = 0;
                sceneShaderAngleSharedTexture = 0;
                previewTextureId = 0;
                previewTextureIds = null;
                _scenePass.ResetForContextLoss();
                _sceneTextures.ResetSamplerObjectsForContextLoss();
                _sceneTextures.ConfigureCapabilities(isGles);
                if (ShaderPreviewRendererFactory.Default.PreferredBackend == ShaderPreviewBackendKind.OpenGL)
                {
                    if (isGles)
                        throw new PlatformNotSupportedException("The OpenGL scene backend requires a desktop OpenGL viewport.");
                    SharedOpenGlViewport = OpenGlOffscreenContext.Viewport.Capture(gl.GetProcAddress);
                }
                if (OperatingSystem.IsWindows() && isGles
                    && Services.D3D11AngleInterop.TryCreate(out var angleInterop)
                    && angleInterop != null)
                {
                    _d3d11AngleInterop = angleInterop;
                    if (angleInterop.TryQueryAdapterLuid(out long adapterLuid) && adapterLuid != 0L)
                    {
                        _preferredD3D11AdapterLuid = adapterLuid;
                    }
                }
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
                    pgmSkinnedPbrID = CreateShaderProgram(glslVersion, precision, vsSkinnedPbrSource, fsSkinnedPbrSource, nameof(pgmSkinnedPbrID));
                    uniformModelMatrixSkinnedPbr = GL.GetUniformLocation(pgmSkinnedPbrID, "modelMatrix");
                    uniformViewMatrixSkinnedPbr = GL.GetUniformLocation(pgmSkinnedPbrID, "viewMatrix");
                    uniformProjMatrixSkinnedPbr = GL.GetUniformLocation(pgmSkinnedPbrID, "projMatrix");
                    uniformSkinnedPbrCameraPos = GL.GetUniformLocation(pgmSkinnedPbrID, "uCameraPos");
                    uniformSkinnedPbrHasUv1 = GL.GetUniformLocation(pgmSkinnedPbrID, "uHasUv1");
                    uniformSkinnedPbrBaseMap = GL.GetUniformLocation(pgmSkinnedPbrID, "uBaseMap");
                    uniformSkinnedPbrNormalMap = GL.GetUniformLocation(pgmSkinnedPbrID, "uNormalMap");
                    uniformSkinnedPbrMaskMap = GL.GetUniformLocation(pgmSkinnedPbrID, "uMaskMap");
                    uniformSkinnedPbrEmissionMap = GL.GetUniformLocation(pgmSkinnedPbrID, "uEmissionMap");
                    uniformSkinnedPbrDetailAlbedoMap = GL.GetUniformLocation(pgmSkinnedPbrID, "uDetailAlbedoMap");
                    uniformSkinnedPbrDetailNormalMap = GL.GetUniformLocation(pgmSkinnedPbrID, "uDetailNormalMap");
                    uniformSkinnedPbrHeightMap = GL.GetUniformLocation(pgmSkinnedPbrID, "uHeightMap");
                    uniformSkinnedPbrTint = GL.GetUniformLocation(pgmSkinnedPbrID, "uTint");
                    uniformSkinnedPbrUvScaleOffset = GL.GetUniformLocation(pgmSkinnedPbrID, "uUvScaleOffset");
                    uniformSkinnedPbrNormalUvScaleOffset = GL.GetUniformLocation(pgmSkinnedPbrID, "uNormalUvScaleOffset");
                    uniformSkinnedPbrMaskUvScaleOffset = GL.GetUniformLocation(pgmSkinnedPbrID, "uMaskUvScaleOffset");
                    uniformSkinnedPbrEmissionUvScaleOffset = GL.GetUniformLocation(pgmSkinnedPbrID, "uEmissionUvScaleOffset");
                    uniformSkinnedPbrDetailUvScaleOffset = GL.GetUniformLocation(pgmSkinnedPbrID, "uDetailUvScaleOffset");
                    uniformSkinnedPbrHeightUvScaleOffset = GL.GetUniformLocation(pgmSkinnedPbrID, "uHeightUvScaleOffset");
                    uniformSkinnedPbrBaseUsesUv1 = GL.GetUniformLocation(pgmSkinnedPbrID, "uBaseUsesUv1");
                    uniformSkinnedPbrDetailUsesUv1 = GL.GetUniformLocation(pgmSkinnedPbrID, "uDetailUsesUv1");
                    uniformSkinnedPbrMetallic = GL.GetUniformLocation(pgmSkinnedPbrID, "uMetallic");
                    uniformSkinnedPbrRoughness = GL.GetUniformLocation(pgmSkinnedPbrID, "uRoughness");
                    uniformSkinnedPbrAlphaCutoff = GL.GetUniformLocation(pgmSkinnedPbrID, "uAlphaCutoff");
                    uniformSkinnedPbrIsUnlit = GL.GetUniformLocation(pgmSkinnedPbrID, "uIsUnlit");
                    uniformSkinnedPbrAlphaMode = GL.GetUniformLocation(pgmSkinnedPbrID, "uAlphaMode");
                    uniformSkinnedPbrEmissionColor = GL.GetUniformLocation(pgmSkinnedPbrID, "uEmissionColor");
                    uniformSkinnedPbrHasTexture = GL.GetUniformLocation(pgmSkinnedPbrID, "uHasTexture");
                    uniformSkinnedPbrAlphaTest = GL.GetUniformLocation(pgmSkinnedPbrID, "uAlphaTest");
                    uniformSkinnedPbrBaseIsSrgbTex = GL.GetUniformLocation(pgmSkinnedPbrID, "uBaseIsSrgbTex");
                    uniformSkinnedPbrMaskIsSrgbTex = GL.GetUniformLocation(pgmSkinnedPbrID, "uMaskIsSrgbTex");
                    uniformSkinnedPbrEmissionIsSrgbTex = GL.GetUniformLocation(pgmSkinnedPbrID, "uEmissionIsSrgbTex");
                    uniformSkinnedPbrDetailAlbedoIsSrgbTex = GL.GetUniformLocation(pgmSkinnedPbrID, "uDetailAlbedoIsSrgbTex");
                    uniformSkinnedPbrHasNormalMap = GL.GetUniformLocation(pgmSkinnedPbrID, "uHasNormalMap");
                    uniformSkinnedPbrNormalScale = GL.GetUniformLocation(pgmSkinnedPbrID, "uNormalScale");
                    uniformSkinnedPbrNormalEncoding = GL.GetUniformLocation(pgmSkinnedPbrID, "uNormalEncoding");
                    uniformSkinnedPbrNormalFlipGreen = GL.GetUniformLocation(pgmSkinnedPbrID, "uNormalFlipGreen");
                    uniformSkinnedPbrHasMaskMap = GL.GetUniformLocation(pgmSkinnedPbrID, "uHasMaskMap");
                    uniformSkinnedPbrMaskPackingKind = GL.GetUniformLocation(pgmSkinnedPbrID, "uMaskPackingKind");
                    uniformSkinnedPbrHasEmissionMap = GL.GetUniformLocation(pgmSkinnedPbrID, "uHasEmissionMap");
                    uniformSkinnedPbrHasDetailAlbedoMap = GL.GetUniformLocation(pgmSkinnedPbrID, "uHasDetailAlbedoMap");
                    uniformSkinnedPbrDetailAlbedoScale = GL.GetUniformLocation(pgmSkinnedPbrID, "uDetailAlbedoScale");
                    uniformSkinnedPbrHasDetailNormalMap = GL.GetUniformLocation(pgmSkinnedPbrID, "uHasDetailNormalMap");
                    uniformSkinnedPbrDetailNormalScale = GL.GetUniformLocation(pgmSkinnedPbrID, "uDetailNormalScale");
                    uniformSkinnedPbrDetailNormalEncoding = GL.GetUniformLocation(pgmSkinnedPbrID, "uDetailNormalEncoding");
                    uniformSkinnedPbrDetailNormalFlipGreen = GL.GetUniformLocation(pgmSkinnedPbrID, "uDetailNormalFlipGreen");
                    uniformSkinnedPbrHasHeightMap = GL.GetUniformLocation(pgmSkinnedPbrID, "uHasHeightMap");
                    uniformSkinnedPbrHeightScale = GL.GetUniformLocation(pgmSkinnedPbrID, "uHeightScale");
                    uniformSkinnedPbrParallaxScale = GL.GetUniformLocation(pgmSkinnedPbrID, "uParallaxScale");
                    uniformSkinnedPbrSmoothnessFromAlbedoAlpha = GL.GetUniformLocation(pgmSkinnedPbrID, "uSmoothnessFromAlbedoAlpha");
                    uniformSkinnedPbrOcclusionStrength = GL.GetUniformLocation(pgmSkinnedPbrID, "uOcclusionStrength");
                    uniformSkinnedPbrMetallicRemap = GL.GetUniformLocation(pgmSkinnedPbrID, "uMetallicRemap");
                    uniformSkinnedPbrAoRemap = GL.GetUniformLocation(pgmSkinnedPbrID, "uAoRemap");
                    uniformSkinnedPbrSmoothnessRemap = GL.GetUniformLocation(pgmSkinnedPbrID, "uSmoothnessRemap");
                    uniformSkinnedPbrIsSpecularWorkflow = GL.GetUniformLocation(pgmSkinnedPbrID, "uIsSpecularWorkflow");
                    uniformSkinnedPbrSpecularColorLinear = GL.GetUniformLocation(pgmSkinnedPbrID, "uSpecularColorLinear");
                    uniformSkinnedPbrClearCoat = GL.GetUniformLocation(pgmSkinnedPbrID, "uClearCoat");
                    uniformSkinnedPbrClearCoatRoughness = GL.GetUniformLocation(pgmSkinnedPbrID, "uClearCoatRoughness");
                    uniformSkinnedPbrAnisotropy = GL.GetUniformLocation(pgmSkinnedPbrID, "uAnisotropy");
                    uniformSkinnedPbrTransmission = GL.GetUniformLocation(pgmSkinnedPbrID, "uTransmission");
                    uniformSkinnedPbrIor = GL.GetUniformLocation(pgmSkinnedPbrID, "uIor");
                    uniformSkinnedPbrSubsurfaceMask = GL.GetUniformLocation(pgmSkinnedPbrID, "uSubsurfaceMask");
                    uniformSkinnedPbrSubsurfaceColorLinear = GL.GetUniformLocation(pgmSkinnedPbrID, "uSubsurfaceColorLinear");
                    uniformSkinnedPbrIsDoubleSided = GL.GetUniformLocation(pgmSkinnedPbrID, "uIsDoubleSided");
                    uniformSkinnedPbrIsToon = GL.GetUniformLocation(pgmSkinnedPbrID, "uIsToon");
                }
                catch
                {
                    pgmSkinnedPbrID = 0;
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

                _scenePass.InitializeBasic(CreateShaderProgram(glslVersion, precision,
                    vsSceneInstancedSource, fsSceneInstancedSource, "pgmSceneInstancedID"));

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

                var cachedSecondary = cachedSkinnedSecondaryMaps;
                if (isAvatarMode && cachedSecondary != null && cachedSecondary.Count > 0)
                {
                    lock (textureLock)
                    {
                        if (!hasPendingSkinnedSecondaryMaps)
                        {
                            pendingSkinnedSecondaryMaps = cachedSecondary;
                            hasPendingSkinnedSecondaryMaps = true;
                            pendingClearSkinnedPbrTextures = false;
                        }
                    }
                }

                var cachedExtended = cachedSkinnedExtendedMaps;
                if (isAvatarMode && cachedExtended != null && cachedExtended.Count > 0)
                {
                    lock (textureLock)
                    {
                        if (!hasPendingSkinnedExtendedMaps)
                        {
                            pendingSkinnedExtendedMaps = cachedExtended;
                            hasPendingSkinnedExtendedMaps = true;
                            pendingClearSkinnedExtendedTextures = false;
                        }
                    }
                }

                if (vertexData != null || _uploads.HasFullUpload || isScene3DMode)
                {
                    if (isScene3DMode && !isScene3DStreamingLoad && _sceneMeshes.Meshes == null && !_uploads.HasFullUpload && activeSceneSnapshot != null && activeSceneViewModel != null)
                    {
                        LoadFullScene3D(activeSceneSnapshot, activeSceneViewModel);
                    }
                    else if (isScene3DMode && isScene3DStreamingLoad && _sceneMeshes.Meshes == null && !_uploads.HasMeshes && activeSceneSnapshot != null && !ShouldDeferOpenGlStreamingUploads())
                    {
                        lock (scene3DUploadLock)
                        {
                            scene3DGlMeshesDeferred = activeSceneSnapshot.UniqueMeshCount > 0;
                            scene3DGlTexturesDeferred = activeSceneSnapshot.UniqueTextureCount > 0;
                        }
                        global::Avalonia.Threading.Dispatcher.UIThread.Post(
                            RequestDeferredGlFallbackSyncIfNeeded,
                            global::Avalonia.Threading.DispatcherPriority.Background);
                    }
                    RequestNextFrameRendering();
                }

                if (SupportsAnyZeroCopyGpuInterop)
                {
                    MarkSceneShaderDirty();
                    SceneShaderLiveUpdateRequested?.Invoke();
                }
            }
            catch (Exception ex)
            {
                try { DeleteProgramIfCreated(ref pgmID); } catch { pgmID = 0; }
                try { DeleteProgramIfCreated(ref pgmColorID); } catch { pgmColorID = 0; }
                try { DeleteProgramIfCreated(ref pgmBlackID); } catch { pgmBlackID = 0; }
                try { DeleteProgramIfCreated(ref pgmTexID); } catch { pgmTexID = 0; }
                try { DeleteProgramIfCreated(ref pgmSkinnedPbrID); } catch { pgmSkinnedPbrID = 0; }
                try { DeleteProgramIfCreated(ref pgmGreenID); } catch { pgmGreenID = 0; }
                try { DeleteProgramIfCreated(ref pgmYellowID); } catch { pgmYellowID = 0; }
                try { DeleteProgramIfCreated(ref pgmRedID); } catch { pgmRedID = 0; }
                try { _scenePass.ReleaseBasic(); } catch { _scenePass.ResetForContextLoss(); }
                try { DisposeD3D11AngleInterop(); } catch { }
                ReleaseSharedOpenGlViewport();
                GpuErrorOccurred?.Invoke($"OpenGL initialization failed: {ex.Message}");
            }
        }

        private void ReleaseSharedOpenGlViewport()
        {
            SharedOpenGlViewport?.Dispose();
            SharedOpenGlViewport = null;
        }

        protected override void OnOpenGlLost()
        {
            PickSession.Cancel();
            ReleaseSharedOpenGlViewport();
            base.OnOpenGlLost();
        }

        protected override void OnOpenGlDeinit(GlInterface gl)
        {
            PickSession.Cancel();
            ReleaseSharedOpenGlViewport();
            try
            {
                GL.LoadBindings(new AvaloniaBindingsContext(gl));
            }
            catch
            {
            }

            try { DisposeVulkanZeroCopyInterop(); } catch { }
            try { DeleteMaterialShaderFrame(); } catch { materialShaderFramebuffer = 0; materialShaderTexture = 0; uploadedMaterialShaderFrame = null; }
            try { CleanupBuffers(); } catch { vao = normalRebindVao = vaoWireframe = vaoSkeleton = vboSkeleton = vboPosition = vboNormal = 0; keepExistingTextures = false; normalRebindForcedKeepTextures = false; vaoVertexDataRef = null; vaoIndiceDataRef = null; vaoColorDataRef = null; vaoUvDataRef = null; vaoUv1DataRef = null; vaoTangentDataRef = null; vboNormalDataRef = null; vbos.Clear(); _trackedVboEntries.Clear(); _meshVertexBufferBytes = 0L; _meshIndexBufferBytes = 0L; }
            try { DeleteProgramIfCreated(ref pgmID); } catch { pgmID = 0; }
            try { DeleteProgramIfCreated(ref pgmColorID); } catch { pgmColorID = 0; }
            try { DeleteProgramIfCreated(ref pgmBlackID); } catch { pgmBlackID = 0; }
            try { DeleteProgramIfCreated(ref pgmTexID); } catch { pgmTexID = 0; }
            try { DeleteProgramIfCreated(ref pgmSkinnedPbrID); } catch { pgmSkinnedPbrID = 0; }
            try { DeleteProgramIfCreated(ref pgmGreenID); } catch { pgmGreenID = 0; }
            try { DeleteProgramIfCreated(ref pgmYellowID); } catch { pgmYellowID = 0; }
            try { DeleteProgramIfCreated(ref pgmRedID); } catch { pgmRedID = 0; }
            try { CleanupScene3DGpuResources(); } catch { }
            try { _walkJobs?.CancelIndex(); } catch { }
            try { _walkJobs?.CancelBubble(); } catch { }
            try { _visibility.Reset(releaseBuffer: true); } catch { }
            try { _shaderVisibility.Reset(releaseBuffer: true); } catch { }
            try { _drawPlan.Clear(releaseBuffer: true); } catch { }
            try { DisposeD3D11AngleInterop(); } catch { }
            try { _scenePass.ReleaseBasic(); } catch { _scenePass.ResetForContextLoss(); }
            try { DeletePreviewTextures(); } catch { }
            supportsBaseInstanceDraw = false;
            lastWidth = 0;
            lastHeight = 0;
        }

        private void DisposeD3D11AngleInterop()
        {
            var interop = _d3d11AngleInterop;
            _d3d11AngleInterop = null;
            _preferredD3D11AdapterLuid = null;
            _angleZeroCopyRuntimeDisabled = false;
            _angleZeroCopyConsecutiveFailures = 0;
            _angleZeroCopyLastFailedHandle = 0;
            _angleZeroCopyLastFailedWidth = 0;
            _angleZeroCopyLastFailedHeight = 0;
            if (interop != null)
            {
                try
                {
                    interop.Dispose();
                }
                catch
                {
                }
            }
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

            long byteSize = checked((long)data.Length * 8L);
            GL.GenBuffers(1, out int createdVbo);
            try
            {
                DrainGlErrors();
                GL.BindBuffer(BufferTarget.ArrayBuffer, createdVbo);
                GL.BufferData(BufferTarget.ArrayBuffer, checked((IntPtr)byteSize), data, BufferUsageHint.StaticDraw);
                CheckGlError("MeshPreviewControl.CreateVBO(Vector2)", byteSize);
                GL.VertexAttribPointer(address, 2, VertexAttribPointerType.Float, false, 0, 0);
                GL.EnableVertexAttribArray(address);
                vbos.Add(createdVbo);
                TrackVboAllocation(createdVbo, byteSize, GpuMemoryCategory.VertexBuffers);
                vboAddress = createdVbo;
                createdVbo = 0;
            }
            finally
            {
                if (createdVbo != 0)
                {
                    GL.DeleteBuffer(createdVbo);
                }
            }
        }

        private void CreateVBO(out int vboAddress, Vector3[]? data, int address, BufferUsageHint usage = BufferUsageHint.StaticDraw)
        {
            if (address < 0 || data == null)
            {
                vboAddress = 0;
                return;
            }

            long byteSize = checked((long)data.Length * 12L);
            GL.GenBuffers(1, out int createdVbo);
            try
            {
                DrainGlErrors();
                GL.BindBuffer(BufferTarget.ArrayBuffer, createdVbo);
                GL.BufferData(BufferTarget.ArrayBuffer, checked((IntPtr)byteSize), data, usage);
                CheckGlError("MeshPreviewControl.CreateVBO(Vector3)", byteSize);
                GL.VertexAttribPointer(address, 3, VertexAttribPointerType.Float, false, 0, 0);
                GL.EnableVertexAttribArray(address);
                vbos.Add(createdVbo);
                TrackVboAllocation(createdVbo, byteSize, GpuMemoryCategory.VertexBuffers);
                vboAddress = createdVbo;
                createdVbo = 0;
            }
            finally
            {
                if (createdVbo != 0)
                {
                    GL.DeleteBuffer(createdVbo);
                }
            }
        }

        private void CreateVBO(out int vboAddress, Vector4[]? data, int address)
        {
            if (address < 0 || data == null)
            {
                vboAddress = 0;
                return;
            }

            long byteSize = checked((long)data.Length * 16L);
            GL.GenBuffers(1, out int createdVbo);
            try
            {
                DrainGlErrors();
                GL.BindBuffer(BufferTarget.ArrayBuffer, createdVbo);
                GL.BufferData(BufferTarget.ArrayBuffer, checked((IntPtr)byteSize), data, BufferUsageHint.StaticDraw);
                CheckGlError("MeshPreviewControl.CreateVBO(Vector4)", byteSize);
                GL.VertexAttribPointer(address, 4, VertexAttribPointerType.Float, false, 0, 0);
                GL.EnableVertexAttribArray(address);
                vbos.Add(createdVbo);
                TrackVboAllocation(createdVbo, byteSize, GpuMemoryCategory.VertexBuffers);
                vboAddress = createdVbo;
                createdVbo = 0;
            }
            finally
            {
                if (createdVbo != 0)
                {
                    GL.DeleteBuffer(createdVbo);
                }
            }
        }

        private void CreateEBO(out int address, int[]? data)
        {
            if (data == null)
            {
                address = 0;
                return;
            }

            long byteSize = checked((long)data.Length * sizeof(int));
            GL.GenBuffers(1, out int createdEbo);
            try
            {
                DrainGlErrors();
                GL.BindBuffer(BufferTarget.ElementArrayBuffer, createdEbo);
                GL.BufferData(BufferTarget.ElementArrayBuffer, checked((IntPtr)byteSize), data, BufferUsageHint.StaticDraw);
                CheckGlError("MeshPreviewControl.CreateEBO", byteSize);
                vbos.Add(createdEbo);
                TrackVboAllocation(createdEbo, byteSize, GpuMemoryCategory.IndexBuffers);
                address = createdEbo;
                createdEbo = 0;
            }
            finally
            {
                if (createdEbo != 0)
                {
                    GL.DeleteBuffer(createdEbo);
                }
            }
        }

        internal static bool ShouldCreateWireframeVao(bool avatarMode, int currentWireframeMode)
        {
            return avatarMode || currentWireframeMode == 1 || currentWireframeMode == 2;
        }

        internal static int[] BuildWireframeLineIndices(ReadOnlySpan<int> triangleIndices)
            => SceneGlMeshStore.BuildTriangleEdgeLineIndices(triangleIndices);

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
                vboNormalDataRef = activeNormals;
            }
            else
            {
                vboNormal = 0;
                vboNormalDataRef = null;
            }

            if (colorData != null)
            {
                CreateVBO(out _, colorData, LocationColor);
            }

            if (uvData != null)
            {
                CreateVBO(out _, uvData, LocationTexCoord);
            }

            if (uv1Data != null && uv1Data.Length == vertexData.Length)
            {
                CreateVBO(out _, uv1Data, LocationTexCoord1);
            }

            if (tangentData != null && tangentData.Length == vertexData.Length)
            {
                CreateVBO(out _, tangentData, LocationTangent);
            }

            CreateEBO(out _, indiceData);
            vaoVertexDataRef = vertexData;
            vaoIndiceDataRef = indiceData;
            vaoColorDataRef = colorData;
            vaoUvDataRef = uvData;
            vaoUv1DataRef = uv1Data;
            vaoTangentDataRef = tangentData;
            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
        }

        private void RebindNormalAttribute()
        {
            if (vao == 0)
            {
                return;
            }

            var activeNormals = normalMode == 0
                ? (normalData ?? normal2Data)
                : (normal2Data ?? normalData);

            GL.BindVertexArray(vao);
            if (activeNormals != null)
            {
                if (vboNormal != 0)
                {
                    if (isAvatarMode || !ReferenceEquals(vboNormalDataRef, activeNormals))
                    {
                        long byteSize = checked((long)activeNormals.Length * 12L);
                        DrainGlErrors();
                        GL.BindBuffer(BufferTarget.ArrayBuffer, vboNormal);
                        try
                        {
                            GL.BufferData(
                                BufferTarget.ArrayBuffer,
                                checked((IntPtr)byteSize),
                                activeNormals,
                                isAvatarMode ? BufferUsageHint.DynamicDraw : BufferUsageHint.StaticDraw);
                            CheckGlError("MeshPreviewControl.RebindNormalAttribute", byteSize);
                        }
                        catch
                        {
                            TrackVboAllocation(vboNormal, 0L, GpuMemoryCategory.VertexBuffers);
                            vboNormalDataRef = null;
                            _trackedVaoNormal = 0;
                            _trackedVboNormal = 0;
                            _vboNormalCapacityBytes = 0;
                            throw;
                        }
                        TrackVboAllocation(vboNormal, byteSize, GpuMemoryCategory.VertexBuffers);
                        GL.VertexAttribPointer(LocationNormal, 3, VertexAttribPointerType.Float, false, 0, 0);
                        vboNormalDataRef = activeNormals;
                        _trackedVaoNormal = 0;
                        _trackedVboNormal = 0;
                        _vboNormalCapacityBytes = 0;
                    }
                    GL.EnableVertexAttribArray(LocationNormal);
                }
                else
                {
                    CreateVBO(
                        out vboNormal,
                        activeNormals,
                        LocationNormal,
                        isAvatarMode ? BufferUsageHint.DynamicDraw : BufferUsageHint.StaticDraw);
                    vboNormalDataRef = activeNormals;
                    _trackedVaoNormal = 0;
                    _trackedVboNormal = 0;
                    _vboNormalCapacityBytes = 0;
                }
            }
            else if (vboNormal != 0)
            {
                GL.DisableVertexAttribArray(LocationNormal);
                vboNormalDataRef = null;
                _trackedVaoNormal = 0;
                _trackedVboNormal = 0;
                _vboNormalCapacityBytes = 0;
            }

            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
            GL.BindVertexArray(0);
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
            if (normalRebindVao != 0)
            {
                int candidateVao = normalRebindVao;
                normalRebindVao = 0;
                bool canReuse = ReferenceEquals(vaoVertexDataRef, vertexData)
                    && ReferenceEquals(vaoIndiceDataRef, indiceData)
                    && ReferenceEquals(vaoColorDataRef, colorData)
                    && ReferenceEquals(vaoUvDataRef, uvData)
                    && ReferenceEquals(vaoUv1DataRef, uv1Data)
                    && ReferenceEquals(vaoTangentDataRef, tangentData);
                if (normalRebindForcedKeepTextures)
                {
                    keepExistingTextures = false;
                    normalRebindForcedKeepTextures = false;
                }

                vao = candidateVao;
                if (canReuse)
                {
                    RebindNormalAttribute();
                    return;
                }
            }

            CleanupBuffers(isAvatarMode);

            GL.GenVertexArrays(1, out vao);
            GL.BindVertexArray(vao);
            BindSolidAttribsAndEBO();
            GL.BindVertexArray(0);

            if (ShouldCreateWireframeVao(isAvatarMode, wireFrameMode))
            {
                EnsureWireframeVAO();
            }

            Vector3[]? localSkeletonVerts = null;
            int uploadingSkeletonSlot = -1;
            lock (skeletonLock)
            {
                if (pendingSkeletonVertices != null)
                {
                    localSkeletonVerts = pendingSkeletonVertices;
                    pendingSkeletonVertices = null;
                    uploadingSkeletonSlot = _skeletonPendingSlot;
                    _skeletonPendingSlot = -1;
                    _skeletonUploadingSlot = uploadingSkeletonSlot;
                }
            }

            if (localSkeletonVerts != null)
            {
                try
                {
                    CreateSkeletonVAO(localSkeletonVerts);
                }
                finally
                {
                    lock (skeletonLock)
                    {
                        if (_skeletonUploadingSlot == uploadingSkeletonSlot)
                        {
                            _skeletonUploadingSlot = -1;
                        }
                    }
                }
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
                UntrackVboAllocation(vboSkeleton);
                vboSkeleton = 0;
            }
            ResetDynamicSkeletonVboCapacityTracking();

            if (vertices.Length == 0)
            {
                return;
            }

            long byteSize = checked((long)vertices.Length * 12L);
            GL.GenVertexArrays(1, out vaoSkeleton);
            GL.BindVertexArray(vaoSkeleton);

            GL.GenBuffers(1, out int createdSkeletonVbo);
            try
            {
                DrainGlErrors();
                GL.BindBuffer(BufferTarget.ArrayBuffer, createdSkeletonVbo);
                GL.BufferData(BufferTarget.ArrayBuffer, checked((IntPtr)byteSize), vertices, isAvatarMode ? BufferUsageHint.DynamicDraw : BufferUsageHint.StaticDraw);
                CheckGlError("MeshPreviewControl.CreateSkeletonVAO", byteSize);
                GL.VertexAttribPointer(LocationPosition, 3, VertexAttribPointerType.Float, false, 0, 0);
                GL.EnableVertexAttribArray(LocationPosition);
                vbos.Add(createdSkeletonVbo);
                TrackVboAllocation(createdSkeletonVbo, byteSize, GpuMemoryCategory.VertexBuffers);
                vboSkeleton = createdSkeletonVbo;
                createdSkeletonVbo = 0;
            }
            catch
            {
                if (vaoSkeleton != 0)
                {
                    GL.DeleteVertexArrays(1, ref vaoSkeleton);
                    vaoSkeleton = 0;
                }
                throw;
            }
            finally
            {
                if (createdSkeletonVbo != 0)
                {
                    GL.DeleteBuffer(createdSkeletonVbo);
                }
                GL.BindVertexArray(0);
            }
        }

        private void CleanupBuffers(bool keepSkeleton = false)
        {
            if (vao != 0)
            {
                GL.DeleteVertexArrays(1, ref vao);
                vao = 0;
            }
            if (normalRebindVao != 0)
            {
                GL.DeleteVertexArrays(1, ref normalRebindVao);
                normalRebindVao = 0;
            }
            if (normalRebindForcedKeepTextures)
            {
                keepExistingTextures = false;
                normalRebindForcedKeepTextures = false;
            }
            vaoVertexDataRef = null;
            vaoIndiceDataRef = null;
            vaoColorDataRef = null;
            vaoUvDataRef = null;
            vaoUv1DataRef = null;
            vaoTangentDataRef = null;
            vboNormalDataRef = null;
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
                    UntrackVboAllocation(vboSkeleton);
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
                            UntrackVboAllocation(id);
                        }
                    }
                }
                else
                {
                    int[] arr = vbos.ToArray();
                    GL.DeleteBuffers(arr.Length, arr);
                    vbos.Clear();
                    _trackedVboEntries.Clear();
                    _meshVertexBufferBytes = 0L;
                    _meshIndexBufferBytes = 0L;
                }
            }
            vboPosition = 0;
            vboNormal = 0;
            ResetDynamicVboCapacityTracking();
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
