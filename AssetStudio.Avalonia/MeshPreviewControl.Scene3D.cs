#nullable enable
using System;
using System.Collections.Generic;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using OpenTK.Graphics.OpenGL;

namespace AssetStudio.Avalonia
{
    using Vector3 = OpenTK.Mathematics.Vector3;
    using Matrix4 = OpenTK.Mathematics.Matrix4;

    public sealed record Scene3DLiveTransformOverride(
        string SourceFileName,
        long GameObjectPathId,
        System.Numerics.Matrix4x4 WorldMatrix,
        bool IsActive);

    public partial class MeshPreviewControl
    {
        private const int SceneVertexFloatStride = 8; // 3 pos + 3 normal + 2 uv
        private const int SceneVertexByteStride = SceneVertexFloatStride * sizeof(float); // 32 bytes
        private const int InstanceFloatStride = 32; // 16 mat4 + 4 tint + 4 uvScaleOffset + 4 pbrParams + 4 emissionAndMode
        private const int InstanceByteStride = InstanceFloatStride * sizeof(float); // 128 bytes
        private const double Scene3DClickDragThresholdPx = 5.0;
        private const int LiveOverrideBaseTexSentinel = -2;
        private const int LiveOverrideNormalTexSentinel = -3;
        private const int LiveOverrideMaskTexSentinel = -4;
        private const int LiveOverrideEmissionTexSentinel = -5;

        private const string vsScenePbrInstancedSource = @"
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

        private const string fsScenePbrInstancedSource = @"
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
		if (outAlpha < 0.02) discard;
	}

	if (uDisplayMode == 1)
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

	vec3 N = normalize(vWorldNormal);
	float facingSign = (gl_FrontFacing ? 1.0 : -1.0) * vDetSign;
	if (facingSign < 0.0 || (uIsDoubleSided > 0.5 && !gl_FrontFacing))
	{
		N = -N;
	}

	if (uHasNormalMap > 0.5)
	{
		vec4 ns = texture(uNormalMap, uv);
		vec2 nxy = (ns.rg * 2.0 - 1.0) * uNormalScale;
		float nz = sqrt(max(0.001, 1.0 - min(0.999, dot(nxy, nxy))));
		N = scenePerturbNormal(N, vWorldPos, uv, normalize(vec3(nxy, nz)));
	}

	if (uDisplayMode == 3)
	{
		outputColor = vec4(clamp(N * 0.5 + 0.5, 0.0, 1.0), outAlpha);
		return;
	}

	vec3 keyDir = length(uKeyLightDir) > 1e-5 ? normalize(uKeyLightDir) : normalize(vec3(0.50, 0.78, 0.38));

	if (uMeshDebugMode != 0)
	{
		if (uMeshDebugMode == 1)
		{
			vec2 uvWrap = fract(uv);
			vec2 tile = floor(uv * 8.0);
			float checker = mod(tile.x + tile.y, 2.0);
			vec3 uvRg = vec3(uvWrap.x, uvWrap.y, 0.16);
			vec3 uvVis = mix(uvRg * 0.58 + vec3(0.06), uvRg * 0.96 + vec3(0.18), checker);
			outputColor = vec4(clamp(uvVis, 0.0, 1.0), outAlpha);
			return;
		}
		else if (uMeshDebugMode == 2)
		{
			vec3 T = vWorldTangentDebug;
			float hand = vDebugAttr.w;
			if (length(T) < 0.1)
			{
				vec3 dp1 = dFdx(vWorldPos);
				vec3 dp2 = dFdy(vWorldPos);
				vec2 duv1 = dFdx(uv);
				vec2 duv2 = dFdy(uv);
				vec3 dp2perp = cross(dp2, N);
				vec3 dp1perp = cross(N, dp1);
				vec3 tDeriv = dp2perp * duv1.x + dp1perp * duv2.x;
				vec3 tOrtho = tDeriv - N * dot(N, tDeriv);
				float tOrthoLenSq = dot(tOrtho, tOrtho);
				if (tOrthoLenSq > 1e-8)
				{
					T = tOrtho * inversesqrt(tOrthoLenSq);
				}
				else
				{
					vec3 refAxis = abs(N.y) < 0.95 ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0);
					T = normalize(cross(refAxis, N));
				}
				hand = 1.0;
			}
			else
			{
				vec3 tOrtho = T - N * dot(N, T);
				float tOrthoLenSq = dot(tOrtho, tOrtho);
				if (tOrthoLenSq > 1e-8)
				{
					T = tOrtho * inversesqrt(tOrthoLenSq);
				}
				else
				{
					vec3 refAxis = abs(N.y) < 0.95 ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0);
					T = normalize(cross(refAxis, N));
				}
			}
			vec3 tCol = clamp(T * 0.5 + 0.5, 0.0, 1.0);
			float handTint = hand < 0.0 ? 0.82 : 1.0;
			outputColor = vec4(tCol * handTint, outAlpha);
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
		vec3 mappedUnlit = (unlit.r > 1.0 || unlit.g > 1.0 || unlit.b > 1.0) ? sceneAcesToneMap(unlit) : clamp(unlit, 0.0, 1.0);
		outputColor = vec4(sceneLinearToSrgb(mappedUnlit), outAlpha);
		return;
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

        internal static string Scene3DPbrFragmentShaderSource => fsScenePbrInstancedSource;

        private readonly record struct SceneBatchKey(
            int MeshIndex,
            int TexIndex,
            int NormalTexIndex,
            int MaskTexIndex,
            int MaskPackingKind,
            int EmissionTexIndex,
            int AlphaMode,
            bool IsDoubleSided,
            bool IsToon,
            int NormalScaleQuantized,
            int ShadingMode);

        private sealed class SceneOccluderArrayDictionary : IReadOnlyDictionary<int, Scene3DOccluderMesh>
        {
            private readonly Scene3DOccluderMesh?[] _meshes;

            public SceneOccluderArrayDictionary(Scene3DOccluderMesh?[] meshes)
            {
                _meshes = meshes;
            }

            public Scene3DOccluderMesh this[int key] => _meshes[key] ?? throw new KeyNotFoundException();
            public IEnumerable<int> Keys
            {
                get
                {
                    for (int i = 0; i < _meshes.Length; i++)
                    {
                        if (_meshes[i] != null) yield return i;
                    }
                }
            }
            public IEnumerable<Scene3DOccluderMesh> Values
            {
                get
                {
                    for (int i = 0; i < _meshes.Length; i++)
                    {
                        if (_meshes[i] is { } m) yield return m;
                    }
                }
            }
            public int Count
            {
                get
                {
                    int c = 0;
                    for (int i = 0; i < _meshes.Length; i++)
                    {
                        if (_meshes[i] != null) c++;
                    }
                    return c;
                }
            }
            public bool ContainsKey(int key) => (uint)key < (uint)_meshes.Length && _meshes[key] != null;
            public bool TryGetValue(int key, out Scene3DOccluderMesh value)
            {
                if ((uint)key < (uint)_meshes.Length && _meshes[key] is { } found)
                {
                    value = found;
                    return true;
                }
                value = null!;
                return false;
            }
            public IEnumerator<KeyValuePair<int, Scene3DOccluderMesh>> GetEnumerator()
            {
                for (int i = 0; i < _meshes.Length; i++)
                {
                    if (_meshes[i] is { } m)
                    {
                        yield return new KeyValuePair<int, Scene3DOccluderMesh>(i, m);
                    }
                }
            }
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }

        internal sealed class PreparedUniqueMeshCpu
        {
            public float[] InterleavedPosNormUv = Array.Empty<float>(); // [px,py,pz, nx,ny,nz, u,v] * vCount
            public int[] Indices = Array.Empty<int>();
            public Scene3DOccluderMesh? OccluderMesh;
        }

        private readonly struct SceneDrawSpan
        {
            public SceneDrawSpan(SceneBatchKey key, int baseInstance, int count, float minDistSq)
            {
                Key = key;
                BaseInstance = baseInstance;
                Count = count;
                MinDistSq = minDistSq;
            }

            public SceneBatchKey Key { get; }
            public int BaseInstance { get; }
            public int Count { get; }
            public float MinDistSq { get; }
        }

        private sealed class SceneUniqueGpuMesh
        {
            public int Vao;
            public int VertexVbo;
            public int ElementEbo;
            public int VertexCount;
            public int IndexCount;
            public int WireframeEbo { get; init; }
            public int WireframeIndexCount { get; init; }
            public int DebugAttrVbo;
            public Scene3DMeshDebugMode DebugAttrMode;
            public bool DebugAttrPopulated;
        }

        private const string vsSceneOverlayLinesSource = @"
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

        private const string fsSceneOverlayLinesSource = @"
in vec3 vColor;
layout(location = 0) out vec4 outputColor;
void main()
{
	outputColor = vec4(vColor, 0.92);
}";

        private const string vsSceneWalkAvatarSource = @"
layout(location = 0) in vec3 aPos;
layout(location = 1) in vec3 aNormal;
uniform mat4 modelMatrix;
uniform mat4 viewMatrix;
uniform mat4 projMatrix;
out vec3 vWorldNormal;
void main()
{
	vec4 wp = modelMatrix * vec4(aPos, 1.0);
	gl_Position = projMatrix * viewMatrix * wp;
	vWorldNormal = normalize(mat3(modelMatrix) * aNormal);
}";

        private const string fsSceneWalkAvatarSource = @"
in vec3 vWorldNormal;
uniform vec3 uColor;
layout(location = 0) out vec4 outputColor;
void main()
{
	vec3 n = length(vWorldNormal) > 1e-5 ? normalize(vWorldNormal) : vec3(0.0, 1.0, 0.0);
	float key = max(dot(n, normalize(vec3(0.45, 0.80, 0.40))), 0.0);
	float hemi = n.y * 0.5 + 0.5;
	vec3 shade = uColor * (0.36 + 0.52 * key + 0.18 * hemi);
	outputColor = vec4(clamp(shade, 0.0, 1.0), 0.96);
}";

        internal static int[] BuildTriangleEdgeLineIndices(int[]? triangleIndices)
        {
            if (triangleIndices == null || triangleIndices.Length < 3)
            {
                return Array.Empty<int>();
            }

            int triCount = triangleIndices.Length / 3;
            var lineIndices = new int[triCount * 6];
            int dst = 0;
            int limit = triCount * 3;
            for (int i = 0; i < limit; i += 3)
            {
                int a = triangleIndices[i];
                int b = triangleIndices[i + 1];
                int c = triangleIndices[i + 2];
                lineIndices[dst] = a;
                lineIndices[dst + 1] = b;
                lineIndices[dst + 2] = b;
                lineIndices[dst + 3] = c;
                lineIndices[dst + 4] = c;
                lineIndices[dst + 5] = a;
                dst += 6;
            }

            return lineIndices;
        }

        private readonly struct PendingScene3DMeshUpload
        {
            public PendingScene3DMeshUpload(int loadId, int meshIndex, Scene3DMeshGeometryPayload payload)
            {
                LoadId = loadId;
                MeshIndex = meshIndex;
                Payload = payload;
            }

            public int LoadId { get; }
            public int MeshIndex { get; }
            public Scene3DMeshGeometryPayload Payload { get; }
        }

        private readonly struct PendingScene3DTextureUpload
        {
            public PendingScene3DTextureUpload(int loadId, int textureIndex, byte[] rgba, int width, int height, bool preserveAlpha)
            {
                LoadId = loadId;
                TextureIndex = textureIndex;
                Rgba = rgba;
                Width = width;
                Height = height;
                PreserveAlpha = preserveAlpha;
            }

            public int LoadId { get; }
            public int TextureIndex { get; }
            public byte[] Rgba { get; }
            public int Width { get; }
            public int Height { get; }
            public bool PreserveAlpha { get; }
        }

        private static readonly Comparison<SceneDrawSpan> CompareSpanFrontToBack =
            static (a, b) => a.MinDistSq.CompareTo(b.MinDistSq);

        private static readonly Comparison<SceneDrawSpan> CompareSpanBackToFront =
            static (a, b) => b.MinDistSq.CompareTo(a.MinDistSq);

        private readonly object scene3DUploadLock = new();
        private bool isScene3DMode;
        private bool isScene3DStreamingLoad;
        private bool isUnifiedAssetPreviewMode;
        private float unifiedOrbitBaseRadius = 1f;
        private float unifiedOrbitNear = 0.01f;
        private float unifiedOrbitFar = 500f;
        private bool hasPendingScene3DUpload;
        private volatile bool hasPendingScene3DMeshBatches;
        private bool pendingResetSceneMeshes;
        private bool pendingResetSceneTextures;
        private bool pendingCleanupScene3DGpuResources;
        private int uploadedSceneMeshLoadId;
        private int uploadedSceneTextureLoadId;
        private PreparedUniqueMeshCpu[]? pendingScene3DCpuMeshes;
        private readonly List<PendingScene3DMeshUpload> pendingScene3DMeshUploads = new();
        private long pendingScene3DMeshUploadBytes;
        private readonly List<PendingScene3DTextureUpload> pendingScene3DTextureUploads = new();
        private SceneUniqueGpuMesh[]? sceneUniqueGpuMeshes;
        private volatile Scene3DOccluderMesh?[]? sceneOccluderMeshes;
        private int sceneOccluderLoadId = -1;
        private volatile bool sceneShaderGpuHiZActive;
        private readonly Scene3DOcclusionCuller sceneOcclusionCuller = new();
        private SceneOcclusionVisibilitySnapshot? latestSceneOcclusionSnapshot;
        private readonly List<int> sceneOccludedIndicesScratch = new(512);
        private int sceneOccluderMeshVersion;
        private int[]? sceneGpuTextureIds;
        private bool[]? sceneGpuTextureHasAlpha;
        private MaterialLivePreviewOverride? activeSceneLiveMaterialOverride;
        private MaterialLiveTexturePayload? uploadedLiveBasePayload;
        private MaterialLiveTexturePayload? uploadedLiveNormalPayload;
        private MaterialLiveTexturePayload? uploadedLiveMaskPayload;
        private MaterialLiveTexturePayload? uploadedLiveEmissionPayload;
        private int liveOverrideBaseTexId;
        private int liveOverrideNormalTexId;
        private int liveOverrideMaskTexId;
        private int liveOverrideEmissionTexId;
        private bool liveOverrideBaseHasAlpha;
        private bool pendingLiveOverrideGpuSync;
        private int sceneInstanceVbo;
        private int sceneInstanceVboCapacityInstances;
        private float[] sceneInstanceScratch = Array.Empty<float>();
        private readonly List<Scene3DRenderItem> sceneFrustumVisibleScratch = new(1024);
        private readonly Scene3DFrustumEvaluationCache sceneFrustumEvalCache = new();
        private readonly List<(int Slot, Scene3DLiveTransformOverride Override)> sceneOverrideMatchesScratch = new(16);
        private ulong[] sceneOverrideBitsetScratch = Array.Empty<ulong>();
        private uint[] sceneActiveLodMasksScratch = Array.Empty<uint>();
        private uint[] sceneShaderActiveLodMasksScratch = Array.Empty<uint>();
        private readonly Dictionary<SceneBatchKey, List<Scene3DRenderItem>> sceneOpaqueCullableBuckets = new();
        private readonly Dictionary<SceneBatchKey, List<Scene3DRenderItem>> sceneOpaqueDoubleSidedBuckets = new();
        private readonly Dictionary<SceneBatchKey, List<Scene3DRenderItem>> sceneOverlayBuckets = new();
        private readonly List<SceneDrawSpan> sceneOpaqueCullableSpansScratch = new();
        private readonly List<SceneDrawSpan> sceneOpaqueDoubleSidedSpansScratch = new();
        private readonly List<SceneDrawSpan> sceneOverlaySpansScratch = new();

        private int pgmScenePbrInstancedID;
        private bool scenePbrShaderCompileAttempted;
        private int uniformViewMatrixScenePbr;
        private int uniformProjMatrixScenePbr;
        private int uniformScenePbrCameraPos;
        private int uniformScenePbrBaseMap;
        private int uniformScenePbrNormalMap;
        private int uniformScenePbrMaskMap;
        private int uniformScenePbrEmissionMap;
        private int uniformScenePbrHasTexture;
        private int uniformScenePbrAlphaTest;
        private int uniformScenePbrHasNormalMap;
        private int uniformScenePbrNormalScale;
        private int uniformScenePbrHasMaskMap;
        private int uniformScenePbrMaskPackingKind;
        private int uniformScenePbrHasEmissionMap;
        private int uniformScenePbrIsDoubleSided;
        private int uniformScenePbrIsToon;
        private int uniformScenePbrDisplayMode;
        private int uniformScenePbrMeshDebugMode = -1;
        private int uniformScenePbrShadingMode;
        private int uniformScenePbrKeyLightDir;
        private int uniformScenePbrKeyLightColor;
        private int uniformScenePbrFillLightDir;
        private int uniformScenePbrFillLightColor;
        private int uniformScenePbrAmbientColor;

        // Lazy spatial overlays & 3rd-person avatar GL resources (0 allocated when OFF)
        private int pgmSceneOverlayLinesID;
        private bool sceneOverlayLinesCompileAttempted;
        private int uniformViewMatrixSceneOverlay = -1;
        private int uniformProjMatrixSceneOverlay = -1;
        private int sceneOverlayLinesVao;
        private int sceneOverlayLinesVbo;
        private int sceneOverlayLinesVboCapacityFloats;
        private int sceneOverlayLinesUploadedVertexCount;

        private int pgmSceneWalkAvatarID;
        private bool sceneWalkAvatarCompileAttempted;
        private int uniformModelMatrixWalkAvatar = -1;
        private int uniformViewMatrixWalkAvatar = -1;
        private int uniformProjMatrixWalkAvatar = -1;
        private int uniformColorWalkAvatar = -1;
        private int sceneWalkAvatarVao;
        private int sceneWalkAvatarVbo;
        private int sceneWalkAvatarEbo;
        private int sceneWalkAvatarIndexCount;
        private int sceneWalkAvatarUploadedVersion = -1;

        // Memory-less Walk Controller, on-demand Collider Index, Spatial Overlay Buffer, & Mesh Debug state
        private readonly Scene3DWalkController sceneWalkController = new();
        private Scene3DColliderIndex? sceneColliderIndex;
        private Scene3DPreviewSnapshot? sceneColliderIndexSnapshot;
        private bool sceneColliderIndexUsedVisualFallback;
        private bool sceneColliderIndexSkippedNativeColliders;
        private readonly object colliderIndexAsyncLock = new();
        private System.Threading.CancellationTokenSource? colliderIndexBuildCts;
        private int colliderIndexBuildGeneration;
        private bool colliderIndexBuildInFlight;
        private Scene3DPreviewSnapshot? colliderIndexBuildSnapshot;
        private bool colliderIndexBuildWantFullFallback;
        private bool colliderIndexBuildSkipNativeColliders;
        private Scene3DColliderIndex? pendingPreparedColliderIndex;
        private Scene3DPreviewSnapshot? pendingPreparedColliderIndexSnapshot;
        private bool pendingPreparedColliderIndexUsedVisualFallback;
        private bool pendingPreparedColliderIndexSkippedNativeColliders;
        private volatile bool hasPendingPreparedColliderIndex;
        private bool sceneResizeLiveUpdatePending;
        private bool walkModeWasActive;
        private int lastWalkColliderSettingsHash;
        private bool walkStatusInitialized;
        private bool walkStatusLastThirdPerson;
        private bool walkStatusLastGrounded;
        private bool walkStatusLastSteepSlope;
        private bool walkStatusLastVisualOnly;
        private bool walkStatusLastMouseLookLocked;
        private bool walkStatusLastMouseLookPaused;
        private int walkStatusLastColliderCount = -1;
        private int walkStatusLastVisualBubbleCount = -1;
        private Scene3DSpatialOverlayBuffer? sceneSpatialOverlayBuffer;
        private Scene3DSpatialOverlayFlags sceneSpatialOverlayBuiltFlags;
        private Scene3DPreviewSnapshot? sceneSpatialOverlayBuiltSnapshot;
        private bool sceneSpatialOverlayBuiltTriggers;
        private bool sceneSpatialOverlayBuiltInactive;
        private uint sceneSpatialOverlayBuiltLayerMask = uint.MaxValue;
        private bool sceneSpatialOverlayBuiltRejectAllLayers;
        private bool sceneSpatialOverlayDirty;
        private bool pendingReleaseOverlayGlBuffers;
        private bool pendingReleaseWalkAvatarGlBuffers;
        private Scene3DMeshDebugMode _scene3DMeshDebugMode = Scene3DMeshDebugMode.None;
        private bool pendingReleaseMeshDebugVbos;

        internal sealed class Scene3DLazyResolveScope : IDisposable
        {
            private readonly IDisposable? _ownedScope;
            private int _disposed;

            public Scene3DLazyResolveScope(
                Func<Scene3DUniqueMesh, Mesh?>? resolveMesh,
                Func<string, long, TerrainData?>? resolveTerrainData,
                IDisposable? ownedScope = null)
            {
                ResolveMesh = resolveMesh;
                ResolveTerrainData = resolveTerrainData;
                _ownedScope = ownedScope;
            }

            public Func<Scene3DUniqueMesh, Mesh?>? ResolveMesh { get; }
            public Func<string, long, TerrainData?>? ResolveTerrainData { get; }

            public void Dispose()
            {
                if (System.Threading.Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    _ownedScope?.Dispose();
                }
            }
        }

        internal Func<string, long, TerrainData?>? Scene3DResolveTerrainData { get; set; }
        internal Func<Scene3DUniqueMesh, Mesh?>? Scene3DResolveMeshForDebug { get; set; }
        internal Func<System.Threading.CancellationToken, Scene3DLazyResolveScope>? Scene3DBeginLazyResolveScope { get; set; }

        // Single-flight background visual-mesh proximity bubble streaming state
        private readonly object visualBubbleAsyncLock = new();
        private System.Threading.CancellationTokenSource? visualBubbleBuildCts;
        private PreparedVisualMeshProximityBubble? pendingPreparedVisualBubble;
        private Scene3DColliderIndex? pendingPreparedVisualBubbleTargetIndex;
        private int visualBubbleBuildGeneration;
        private volatile bool visualBubbleBuildInFlight;
        private volatile bool hasPendingPreparedVisualBubble;
        private bool pendingVisualBubbleInvalidatesGround;

        private Scene3DDisplayMode _scene3DDisplayMode = Scene3DDisplayMode.LitPbr;
        private bool _scene3DUseSceneLights = true;
        private bool scene3DSuspendedByHiddenTab;

        private int sceneSelectionBoxVao;
        private int sceneSelectionBoxVbo;
        private readonly float[] sceneSelectionBoxVertsScratch = new float[24 * 3];
        private int scene3DSelectedItemIndex = -1;
        private bool scene3DPickingHandlersAttached;
        private bool scene3DPointerDownLeft;
        private global::Avalonia.Point scene3DPointerDownPos;
        private int scene3DPointerClickCount;

        public event Action<Scene3DPickHit?>? Scene3DObjectPicked;
        internal event Action<Scene3DPreviewSnapshot, IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)>>? Scene3DMeshBatchReceived;
        internal event Action<Scene3DPreviewSnapshot, bool, bool>? Scene3DGlFallbackSyncRequested;

        private volatile bool scene3DGlMeshesDeferred;
        private volatile bool scene3DGlTexturesDeferred;
        private bool scene3DGlMeshSyncInFlight;
        private bool scene3DGlTextureSyncInFlight;
        private bool scene3DGlMeshDeferredWhileSyncing;
        private bool scene3DGlTextureDeferredWhileSyncing;

        private Scene3DPreviewSnapshot? activeSceneSnapshot;
        private Scene3DPreviewViewModel? activeSceneViewModel;
        private readonly FreeFlyCameraState sceneFreeCamera = new();
        private readonly ScenePlanarCamera scenePlanarCamera = new();
        private readonly FreeFlyCameraState cameraInspection = new();
        private Scene3DCameraInfo? inspectionSource;
        private bool IsInspectingIn3D => !isUnifiedAssetPreviewMode && activeSceneViewModel is { ForcePerspective: true, IsStudioCamera: false };
        private FreeFlyCameraState NavigationCamera => IsInspectingIn3D ? cameraInspection : sceneFreeCamera;
        private int lastReportedVisible = -1;
        private int lastReportedFrustumCulled = -1;
        private int lastReportedOcclusionCulled = -1;
        private int lastReportedFilterCulled = -1;
        private int lastReportedLodCulled = -1;
        private int scene3DLoadCounter;

        private sealed class Orbit
        {
            public float Yaw = 0.65f;
            public float Pitch = 0.42f;
            public float Distance = 25f;
            public System.Numerics.Vector3 Target;
        }
        private readonly Orbit studioOrbit = new();
        private readonly Orbit cameraOrbit = new();
        private Orbit NavigationOrbit => IsInspectingIn3D ? cameraOrbit : studioOrbit;

        internal bool IsUnifiedSceneRendererActive => isScene3DMode || isUnifiedAssetPreviewMode;
        internal bool IsScene3DStreamingLoadActive => isScene3DMode && isScene3DStreamingLoad;
        public bool IsUnifiedAssetPreviewActive => isUnifiedAssetPreviewMode;
        private Scene3DCameraInfo? SelectedSceneCamera => isScene3DMode && !isUnifiedAssetPreviewMode ? activeSceneViewModel?.SelectedCamera.Camera : null;
        private bool IsPlanarCameraActive => isScene3DMode && !isUnifiedAssetPreviewMode && activeSceneViewModel?.UsesPlanarNavigation == true;
        internal bool IsWalkModeActive => isScene3DMode && !isUnifiedAssetPreviewMode && activeSceneViewModel is { CanUseWalkMode: true, IsWalkModeEnabled: true };
        internal bool IsFreeCameraActive => isScene3DMode && !isUnifiedAssetPreviewMode && activeSceneViewModel is { CanUseFreeCamera: true, IsFreeCameraEnabled: true, IsWalkModeEnabled: false };
        internal Scene3DWalkController WalkController => sceneWalkController;
        internal Scene3DColliderIndex? ActiveSceneColliderIndex => sceneColliderIndex;
        internal Scene3DSpatialOverlayBuffer? ActiveSpatialOverlayBuffer => sceneSpatialOverlayBuffer;
        public Scene3DMeshDebugMode Scene3DMeshDebugMode => _scene3DMeshDebugMode;
        private float SceneAspect => Bounds.Width > 0 && Bounds.Height > 0 ? (float)(Bounds.Width / Bounds.Height) : 1f;
        internal bool IsScene3DSuspendedByHiddenTab => scene3DSuspendedByHiddenTab;

        internal bool IsSceneShaderCompositeAllowedForCurrentModes(Scene3DDisplayMode displayMode)
            => IsSceneShaderCompositeAllowed(displayMode) && _scene3DMeshDebugMode == Scene3DMeshDebugMode.None;

        internal bool ShouldRenderUnifiedScene3DPass() =>
            IsUnifiedSceneRendererActive
            && (activeSceneSnapshot != null
                || sceneUniqueGpuMeshes != null
                || hasPendingScene3DUpload
                || hasPendingScene3DMeshBatches
                || scene3DGlMeshesDeferred
                || HasPendingScene3DShaderFrame);

        public Scene3DDisplayMode Scene3DDisplayMode => _scene3DDisplayMode;
        public bool Scene3DUseSceneLights => _scene3DUseSceneLights;

        internal bool ShouldDeferOpenGlStreamingUploads(bool forceGlUpload = false) =>
            !forceGlUpload
            && isScene3DMode
            && !isUnifiedAssetPreviewMode
            && activeSceneViewModel?.IsShaderViewEnabled == true
            && IsSceneShaderCompositeAllowedForCurrentModes(ResolveCurrentScene3DDisplayMode());

        internal bool IsSceneShaderGpuHiZActive => sceneShaderGpuHiZActive;

        internal bool ShouldRetainCpuOccluderMeshes() =>
            !(sceneShaderGpuHiZActive
              && isScene3DMode
              && !isUnifiedAssetPreviewMode
              && activeSceneViewModel?.IsShaderViewEnabled == true
              && IsSceneShaderCompositeAllowedForCurrentModes(ResolveCurrentScene3DDisplayMode()));

        internal int RetainedCpuOccluderCount
        {
            get
            {
                var occluders = sceneOccluderMeshes;
                if (occluders == null)
                {
                    return 0;
                }
                int count = 0;
                for (int i = 0; i < occluders.Length; i++)
                {
                    if (occluders[i] != null)
                    {
                        count++;
                    }
                }
                return count;
            }
        }

        internal void SetSceneShaderGpuHiZActive(bool active)
        {
            bool changed = false;
            bool cleared = false;
            lock (scene3DUploadLock)
            {
                if (sceneShaderGpuHiZActive != active)
                {
                    sceneShaderGpuHiZActive = active;
                    changed = true;
                }

                if (active && !ShouldRetainCpuOccluderMeshes() && sceneOccluderMeshes != null)
                {
                    sceneOccluderMeshes = null;
                    sceneOccluderLoadId = -1;
                    cleared = true;
                }
            }

            if (cleared)
            {
                System.Threading.Interlocked.Increment(ref sceneOccluderMeshVersion);
                InvalidateSceneOcclusionCuller();
            }

            if (changed && !active && isScene3DMode && activeSceneSnapshot != null)
            {
                EnsureDeferredGlMeshesWhenCpuOccludersNeeded();
                RequestDeferredGlFallbackSyncIfNeeded();
            }
        }

        private void ReleaseCpuOccludersIfShaderGpuHiZActive()
        {
            if (ShouldRetainCpuOccluderMeshes())
            {
                return;
            }

            bool cleared = false;
            lock (scene3DUploadLock)
            {
                if (sceneOccluderMeshes != null)
                {
                    sceneOccluderMeshes = null;
                    sceneOccluderLoadId = -1;
                    cleared = true;
                }
            }

            if (cleared)
            {
                System.Threading.Interlocked.Increment(ref sceneOccluderMeshVersion);
                InvalidateSceneOcclusionCuller();
            }
        }

        private void EnsureDeferredGlMeshesWhenCpuOccludersNeeded()
        {
            if (!ShouldRetainCpuOccluderMeshes())
            {
                return;
            }

            lock (scene3DUploadLock)
            {
                if (isScene3DMode
                    && activeSceneSnapshot is { UniqueMeshCount: > 0 }
                    && sceneOccluderMeshes == null
                    && activeSceneViewModel?.EnableOcclusionCulling == true)
                {
                    scene3DGlMeshesDeferred = true;
                }
            }
        }

        internal static bool ShouldWaitForSceneShaderFrame(Scene3DPreviewViewModel vm, bool unifiedPresented) =>
            vm.IsShaderViewEnabled && !unifiedPresented;

        internal static bool ShouldRunCpuOcclusionCulling(
            bool isUnifiedSingle,
            bool isShaderViewEnabled,
            Scene3DDisplayMode displayMode,
            bool enableOcclusionCulling)
        {
            if (isUnifiedSingle || !enableOcclusionCulling)
            {
                return false;
            }

            if (isShaderViewEnabled && IsSceneShaderCompositeAllowed(displayMode))
            {
                return false;
            }

            return true;
        }

        private static ReadOnlySpan<uint> EvaluateSceneActiveLodMasks(
            Scene3DCullingAccelerator accelerator,
            in System.Numerics.Matrix4x4 projection,
            System.Numerics.Vector3 cameraPos,
            bool enableLodGroups,
            ref uint[] scratch)
        {
            int lodCount = accelerator.LodGroupCount;
            if (lodCount <= 0)
            {
                return ReadOnlySpan<uint>.Empty;
            }

            if (scratch.Length < lodCount)
            {
                scratch = new uint[Math.Max(lodCount, 64)];
            }

            Scene3DCullingAccelerator.ExtractLodProjectionParameters(in projection, out float fovYRad, out bool isOrtho, out float orthoSize);
            var span = scratch.AsSpan(0, lodCount);
            accelerator.EvaluateActiveLodMasks(cameraPos, fovYRad, isOrtho, orthoSize, enableLodGroups, lodBias: 1f, span);
            return span;
        }

        private void ReleasePreviousSceneStateBeforeSwap(Scene3DPreviewSnapshot? nextSnapshot)
        {
            var previousSnapshot = activeSceneSnapshot;
            if (previousSnapshot != null && !ReferenceEquals(previousSnapshot, nextSnapshot))
            {
                previousSnapshot.ReleaseRetainedUnityAssets();
                previousSnapshot.ReleasePreparedMeshGeometries();
            }

            sceneOccludedIndicesScratch.Clear();
            sceneFrustumVisibleScratch.Clear();
            sceneFrustumEvalCache.ClearAndTrim();
            sceneOverrideMatchesScratch.Clear();
            bool preserveWalkCharacter = nextSnapshot != null
                && activeSceneViewModel is { IsWalkModeEnabled: true, CanUseWalkMode: true } walkVm
                && ShouldPreserveWalkCharacterAcrossSceneSwap(walkVm);
            ClearSceneShaderViewCaches(clearNativeWalkAvatar: !preserveWalkCharacter);
            sceneOpaqueCullableBuckets.Clear();
            sceneOpaqueDoubleSidedBuckets.Clear();
            sceneOverlayBuckets.Clear();
            sceneOpaqueCullableSpansScratch.Clear();
            sceneOpaqueDoubleSidedSpansScratch.Clear();
            sceneOverlaySpansScratch.Clear();
            ReleaseWalkAndOverlayCpuResources(preserveWalkCharacter);
            pendingReleaseOverlayGlBuffers = true;
            if (!preserveWalkCharacter)
            {
                pendingReleaseWalkAvatarGlBuffers = true;
            }
            pendingReleaseMeshDebugVbos = true;
            System.Threading.Volatile.Write(ref uploadedScene3DShaderFrame, null);
        }

        private bool ShouldPreserveWalkCharacterAcrossSceneSwap(Scene3DPreviewViewModel vm)
        {
            if (sceneWalkCharacterAsset == null || sceneWalkCharacterAsset.IsDisposed || sceneWalkCharacterAnimator == null)
            {
                return false;
            }

            var desiredMode = vm.WalkAvatarMode;
            if (desiredMode == Scene3DWalkAvatarMode.Capsule || desiredMode != sceneWalkCharacterLoadedMode)
            {
                return false;
            }

            if (desiredMode == Scene3DWalkAvatarMode.CustomGlb
                && !string.Equals(vm.CustomWalkAvatarPath, sceneWalkCharacterLoadedCustomPath, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return true;
        }

        internal void RequestDeferredGlFallbackSyncIfNeeded()
        {
            Scene3DPreviewSnapshot? snapshot;
            bool needMeshes;
            bool needTextures;
            lock (scene3DUploadLock)
            {
                snapshot = activeSceneSnapshot;
                if (!isScene3DMode || snapshot == null)
                {
                    return;
                }

                needMeshes = scene3DGlMeshesDeferred && !scene3DGlMeshSyncInFlight;
                needTextures = scene3DGlTexturesDeferred && !scene3DGlTextureSyncInFlight;
                if (!needMeshes && !needTextures)
                {
                    return;
                }

                if (needMeshes)
                {
                    scene3DGlMeshSyncInFlight = true;
                    scene3DGlMeshesDeferred = false;
                    scene3DGlMeshDeferredWhileSyncing = false;
                }

                if (needTextures)
                {
                    scene3DGlTextureSyncInFlight = true;
                    scene3DGlTexturesDeferred = false;
                    scene3DGlTextureDeferredWhileSyncing = false;
                }
            }

            Scene3DGlFallbackSyncRequested?.Invoke(snapshot, needMeshes, needTextures);
        }

        internal (bool Meshes, bool Textures) DeferScene3DInspectionAssets(Scene3DPreviewSnapshot snapshot, bool streamMeshes)
        {
            lock (scene3DUploadLock)
            {
                if (!ReferenceEquals(activeSceneSnapshot, snapshot) || !ShouldDeferOpenGlStreamingUploads())
                    return default;
                bool meshes = streamMeshes && snapshot.UniqueMeshCount > 0;
                bool textures = snapshot.UniqueTextureCount > 0;
                scene3DGlMeshesDeferred |= meshes;
                scene3DGlTexturesDeferred |= textures;
                return (meshes, textures);
            }
        }

        internal void SetSceneShaderOccluder(Scene3DPreviewSnapshot snapshot, int meshIndex, Scene3DOccluderMesh occluder)
        {
            SetSceneShaderOccluders(snapshot, [(meshIndex, occluder)]);
        }

        internal void SetSceneShaderOccluders(
            Scene3DPreviewSnapshot snapshot,
            IReadOnlyList<(int MeshIndex, Scene3DOccluderMesh Occluder)> batch)
        {
            if (batch == null || batch.Count == 0 || !ShouldRetainCpuOccluderMeshes())
            {
                return;
            }

            lock (scene3DUploadLock)
            {
                if (!ReferenceEquals(activeSceneSnapshot, snapshot) || snapshot.UniqueMeshCount <= 0 || !ShouldRetainCpuOccluderMeshes())
                {
                    return;
                }

                var occluders = EnsureOccluderArrayCapacityLocked(scene3DLoadCounter, snapshot.UniqueMeshCount);
                bool anyUpdated = false;
                for (int i = 0; i < batch.Count; i++)
                {
                    var (meshIndex, occluder) = batch[i];
                    if ((uint)meshIndex < (uint)snapshot.UniqueMeshCount && occluder is { IsValid: true })
                    {
                        occluders[meshIndex] = occluder;
                        anyUpdated = true;
                    }
                }

                if (anyUpdated)
                {
                    System.Threading.Interlocked.Increment(ref sceneOccluderMeshVersion);
                    InvalidateSceneOcclusionCuller();
                }
            }
        }

        internal void NotifyDeferredGlFallbackSyncCompleted(
            Scene3DPreviewSnapshot snapshot,
            bool syncedMeshes,
            bool syncedTextures,
            bool completedSuccessfully)
        {
            bool shouldRedispatch = false;
            lock (scene3DUploadLock)
            {
                if (!isScene3DMode || !ReferenceEquals(activeSceneSnapshot, snapshot))
                {
                    return;
                }

                if (syncedMeshes)
                {
                    scene3DGlMeshSyncInFlight = false;
                    if (!completedSuccessfully || scene3DGlMeshDeferredWhileSyncing)
                    {
                        scene3DGlMeshesDeferred = true;
                        scene3DGlMeshDeferredWhileSyncing = false;
                    }
                }

                if (syncedTextures)
                {
                    scene3DGlTextureSyncInFlight = false;
                    if (!completedSuccessfully || scene3DGlTextureDeferredWhileSyncing)
                    {
                        scene3DGlTexturesDeferred = true;
                        scene3DGlTextureDeferredWhileSyncing = false;
                    }
                }

                shouldRedispatch = completedSuccessfully
                    && !ShouldDeferOpenGlStreamingUploads()
                    && (scene3DGlMeshesDeferred || scene3DGlTexturesDeferred);
            }

            if (shouldRedispatch)
            {
                Dispatcher.UIThread.Post(RequestDeferredGlFallbackSyncIfNeeded, DispatcherPriority.Background);
            }
        }

        public void SetScene3DDisplayMode(Scene3DDisplayMode mode)
        {
            if (_scene3DDisplayMode == mode)
            {
                return;
            }

            _scene3DDisplayMode = mode;
            if (isScene3DMode)
            {
                MarkSceneShaderDirty();
                if (!IsSceneShaderCompositeAllowed(mode))
                {
                    EnsureDeferredGlMeshesWhenCpuOccludersNeeded();
                    RequestDeferredGlFallbackSyncIfNeeded();
                }
                else
                {
                    ReleaseCpuOccludersIfShaderGpuHiZActive();
                }
            }
            if (IsUnifiedSceneRendererActive)
            {
                RequestNextFrameRendering();
            }
        }

        public void SetScene3DUseSceneLights(bool useSceneLights)
        {
            if (_scene3DUseSceneLights == useSceneLights)
            {
                return;
            }

            _scene3DUseSceneLights = useSceneLights;
            if (isScene3DMode)
            {
                MarkSceneShaderDirty();
            }
            if (IsUnifiedSceneRendererActive)
            {
                RequestNextFrameRendering();
            }
        }

        private Scene3DPreviewSnapshot? lastUnifiedOverlayOnlySnapshot;
        private System.Numerics.Matrix4x4 lastUnifiedOverlayOnlyViewProj;
        private bool lastUnifiedOverlayOnlyValid;

        public void ApplyScene3DLiveMaterialOverride(MaterialLivePreviewOverride? liveOverride)
        {
            lock (scene3DUploadLock)
            {
                activeSceneLiveMaterialOverride = liveOverride;
                pendingLiveOverrideGpuSync = true;
            }

            NotifySceneShaderLiveEditChanged();
            RequestNextFrameRendering();
        }

        public void ClearScene3DLiveMaterialOverrides()
            => ApplyScene3DLiveMaterialOverride(null);

        public void ApplyScene3DLiveTransformOverride(Scene3DLiveTransformOverride? transformOverride)
        {
            lock (scene3DUploadLock)
            {
                if (transformOverride == null)
                {
                    activeSceneLiveTransformOverrides = Array.Empty<Scene3DLiveTransformOverride>();
                }
                else
                {
                    UpsertSceneLiveTransformOverrideLocked(transformOverride);
                }
            }

            NotifySceneShaderLiveEditChanged();
            RequestNextFrameRendering();
        }

        public void ClearScene3DLiveTransformOverrides()
            => ApplyScene3DLiveTransformOverride(null);

        internal static bool MatchesSceneItemTransformOverride(
            Scene3DRenderItem? item,
            Scene3DLiveTransformOverride? transformOverride)
        {
            if (item == null || transformOverride == null || transformOverride.GameObjectPathId == 0)
            {
                return false;
            }

            if (item.GameObjectPathId != transformOverride.GameObjectPathId)
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(transformOverride.SourceFileName)
                || string.IsNullOrWhiteSpace(item.SourceFileName))
            {
                return true;
            }

            return GetFileNameCrossPlatformSpan(item.SourceFileName).Equals(
                GetFileNameCrossPlatformSpan(transformOverride.SourceFileName),
                StringComparison.OrdinalIgnoreCase);
        }

        internal static void ComputeEffectiveWorldBounds(
            Scene3DRenderItem item,
            Scene3DPreviewSnapshot? snapshot,
            Scene3DLiveTransformOverride? transformOverride,
            out System.Numerics.Matrix4x4 effectiveWorldMatrix,
            out System.Numerics.Vector3 effectiveWorldMin,
            out System.Numerics.Vector3 effectiveWorldMax,
            out bool effectiveIsActive)
        {
            if (!MatchesSceneItemTransformOverride(item, transformOverride))
            {
                effectiveWorldMatrix = item.WorldMatrix;
                effectiveWorldMin = item.WorldMin;
                effectiveWorldMax = item.WorldMax;
                effectiveIsActive = item.IsActive;
                return;
            }

            effectiveWorldMatrix = transformOverride!.WorldMatrix;
            effectiveIsActive = transformOverride.IsActive;

            if (snapshot != null
                && (uint)item.MeshIndex < (uint)snapshot.UniqueMeshes.Count
                && (snapshot.UniqueMeshes[item.MeshIndex].LocalMax - snapshot.UniqueMeshes[item.MeshIndex].LocalMin).LengthSquared() > 1e-10f)
            {
                var uMesh = snapshot.UniqueMeshes[item.MeshIndex];
                Scene3DSceneBuilder.TransformAabb(uMesh.LocalMin, uMesh.LocalMax, effectiveWorldMatrix, out effectiveWorldMin, out effectiveWorldMax);
                return;
            }

            if (System.Numerics.Matrix4x4.Invert(item.WorldMatrix, out var invOld))
            {
                var deltaMatrix = invOld * effectiveWorldMatrix;
                Scene3DSceneBuilder.TransformAabb(item.WorldMin, item.WorldMax, deltaMatrix, out effectiveWorldMin, out effectiveWorldMax);
                return;
            }

            var translationDelta = effectiveWorldMatrix.Translation - item.WorldMatrix.Translation;
            effectiveWorldMin = item.WorldMin + translationDelta;
            effectiveWorldMax = item.WorldMax + translationDelta;
        }

        private static bool PassesFilterWithOverride(Scene3DRenderItem item, Scene3DFilterOptions filters, bool effectiveIsActive)
        {
            if (!effectiveIsActive && !filters.ShowInactiveObjects) return false;
            if (item.IsCollider)
            {
                if (!filters.ShowColliders) return false;
                if (item.IsTrigger && !filters.ShowTriggers) return false;
            }
            else if (!filters.ShowRenderers)
            {
                return false;
            }

            if (filters.VisibleLayers != null && !filters.VisibleLayers.Contains(item.Layer))
            {
                return false;
            }

            return true;
        }

        private static string GetFileNameCrossPlatform(string path)
        {
            var span = GetFileNameCrossPlatformSpan(path);
            return span.Length == path.Length ? path : span.ToString();
        }

        private static ReadOnlySpan<char> GetFileNameCrossPlatformSpan(string path)
        {
            var trimmed = path.AsSpan().Trim();
            int lastSlash = trimmed.LastIndexOfAny('/', '\\');
            return lastSlash >= 0 ? trimmed.Slice(lastSlash + 1) : trimmed;
        }

        private bool colliderBuildCancelledByHiddenTab;

        internal bool IsColliderIndexBuildActive
        {
            get
            {
                if (colliderIndexAsyncLock != null)
                {
                    lock (colliderIndexAsyncLock)
                    {
                        if (colliderIndexBuildInFlight)
                        {
                            return true;
                        }
                    }
                }

                if (visualBubbleAsyncLock != null)
                {
                    lock (visualBubbleAsyncLock)
                    {
                        return visualBubbleBuildInFlight;
                    }
                }

                return false;
            }
        }

        internal void SuspendScene3DForHiddenTab()
        {
            bool hadActiveColliderBuild = IsColliderIndexBuildActive;
            CancelAndDisposePendingColliderIndexBuild();
            CancelAndDisposePendingVisualMeshBubbleBuild();
            if (hadActiveColliderBuild)
            {
                colliderBuildCancelledByHiddenTab = true;
            }

            ReleaseWalkMouseLookLock(pauseHover: false);
            StopSceneFlyTimer();

            if (!isScene3DMode)
            {
                return;
            }

            scene3DSuspendedByHiddenTab = true;
            scene3DPointerDownLeft = false;
            isSceneCameraPointerDragging = false;
        }

        internal void ResumeScene3DAfterHiddenTab()
        {
            bool wasSuspended = scene3DSuspendedByHiddenTab || _suspendedForHiddenTab;
            _suspendedForHiddenTab = false;
            scene3DSuspendedByHiddenTab = false;
            if (!isScene3DMode)
            {
                colliderBuildCancelledByHiddenTab = false;
                return;
            }

            if (wasSuspended && (colliderBuildCancelledByHiddenTab || hasPendingPreparedColliderIndex)
                && activeSceneSnapshot != null && activeSceneViewModel != null)
            {
                colliderBuildCancelledByHiddenTab = false;
                EnsureWalkColliderIndexIfNeeded(activeSceneSnapshot, activeSceneViewModel, allowAsync: true);
            }

            if (wasSuspended && IsWalkModeActive)
            {
                sceneWalkController.InvalidateGroundSupport();
                EnsureSceneFlyTimerRunning();
            }
            else if (wasSuspended && pressedFlyKeys.Count > 0 && IsFreeCameraActive)
            {
                EnsureSceneFlyTimerRunning();
            }

            MarkSceneShaderDirty();
            RequestNextFrameRendering();
        }

        public void SetSelectedScene3DItemIndex(int itemIndex)
        {
            if (scene3DSelectedItemIndex == itemIndex)
            {
                return;
            }

            scene3DSelectedItemIndex = itemIndex;
            if (IsUnifiedSceneRendererActive)
            {
                RequestNextFrameRendering();
            }
        }

        public void FocusCameraOnScene3DItem(Scene3DRenderItem item)
        {
            if (item == null || !IsUnifiedSceneRendererActive)
            {
                return;
            }

            var itemMin = item.WorldMin;
            var itemMax = item.WorldMax;
            var fullMin = activeSceneSnapshot?.BoundsMin ?? itemMin;
            var fullMax = activeSceneSnapshot?.BoundsMax ?? itemMax;

            if (isUnifiedAssetPreviewMode)
            {
                NavigationOrbit.Target = (itemMin + itemMax) * 0.5f;
                float radius = MathF.Max(0.01f, (itemMax - itemMin).Length() * 0.5f);
                NavigationOrbit.Distance = Math.Clamp(
                    radius * 2.55f,
                    MathF.Max(0.05f, unifiedOrbitBaseRadius * 0.25f),
                    MathF.Max(500f, unifiedOrbitBaseRadius * 80f));
                RequestNextFrameRendering();
                return;
            }

            sceneFreeCamera.FocusBounds(itemMin, itemMax, fullMin, fullMax);
            if (activeSceneViewModel is { IsStudioCamera: false } vm)
                vm.SelectedCamera = Scene3DCameraChoice.Studio;
            scenePlanarCamera.Frame(itemMin, itemMax, fullMin, fullMax, SceneAspect, null);
            NavigationOrbit.Target = (itemMin + itemMax) * 0.5f;
            float sceneRadius = MathF.Max(0.5f, (itemMax - itemMin).Length() * 0.5f);
            NavigationOrbit.Distance = Math.Clamp(sceneRadius * 2.4f, 1.5f, 250f);

            if (activeSceneViewModel != null)
            {
                activeSceneViewModel.CameraMoveSpeed = sceneFreeCamera.MoveSpeed;
                activeSceneViewModel.UpdateCameraReadout(IsPlanarCameraActive ? scenePlanarCamera.Eye : sceneFreeCamera.Position);
            }

            RefreshScene3DShaderCameraNow();
            MarkSceneShaderDirty();
            RequestNextFrameRendering();
            SceneShaderLiveUpdateRequested?.Invoke();
        }

        public bool TeleportWalkAvatarToItem(Scene3DRenderItem item)
        {
            var vm = activeSceneViewModel;
            if (item == null || !IsWalkModeActive || vm == null)
            {
                return false;
            }

            EnsureWalkColliderIndexIfNeeded(activeSceneSnapshot, vm);
            var filter = GetActiveWalkColliderFilter();
            var targetFeet = sceneWalkController.ComputeSafeTeleportFeetPosition(
                item.WorldMin,
                item.WorldMax,
                sceneWalkController.FeetPosition,
                sceneColliderIndex,
                filter,
                out float facingYawRadians);

            sceneWalkController.Teleport(targetFeet, yawRadians: facingYawRadians, pitchRadians: -0.18f);
            UpdateWalkVisualMeshBubbleIfNeeded(activeSceneSnapshot, vm, centerOverride: targetFeet, allowAsync: true);
            sceneWalkController.InvalidateGroundSupport();
            UpdateWalkCharacterAnimationAndFootIk(0f, notify: false);
            sceneWalkController.ComputeCameraPose(sceneColliderIndex, filter, out var eye, out _, out _);
            vm.UpdateCameraReadout(eye);
            UpdateWalkStatusReadout(vm);
            EnsureSceneFlyTimerRunning();
            InvalidateSceneOcclusionCuller();
            RefreshScene3DShaderCameraNow();
            MarkSceneShaderDirty();
            RequestNextFrameRendering();
            SceneShaderLiveUpdateRequested?.Invoke();
            return true;
        }

        private void EnsureScene3DPickingHandlersAttached()
        {
            if (scene3DPickingHandlersAttached)
            {
                return;
            }

            scene3DPickingHandlersAttached = true;
            AddHandler(InputElement.PointerPressedEvent, OnScene3DPointerPressed, RoutingStrategies.Bubble, handledEventsToo: true);
            AddHandler(InputElement.PointerReleasedEvent, OnScene3DPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
            AddHandler(InputElement.PointerCaptureLostEvent, OnScene3DPointerCaptureLost, RoutingStrategies.Bubble, handledEventsToo: true);
            PropertyChanged += OnScene3DControlPropertyChanged;
        }

        private void OnScene3DControlPropertyChanged(object? sender, global::Avalonia.AvaloniaPropertyChangedEventArgs e)
        {
            if (!isScene3DMode)
            {
                return;
            }

            if (e.Property == BoundsProperty)
            {
                RefreshScene3DShaderCameraNow();
                MarkSceneShaderDirty();
                RequestOpenGlFrameIfNeeded();
                ScheduleCoalescedResizeLiveUpdate();
            }
            else if (e.Property == IsVisibleProperty && IsVisible)
            {
                RefreshScene3DShaderCameraNow();
                MarkSceneShaderDirty();
                RequestOpenGlFrameIfNeeded();
                SceneShaderLiveUpdateRequested?.Invoke();
            }
        }

        private void ScheduleCoalescedResizeLiveUpdate()
        {
            if (sceneResizeLiveUpdatePending)
            {
                return;
            }

            if (global::Avalonia.Controls.TopLevel.GetTopLevel(this) == null)
            {
                SceneShaderLiveUpdateRequested?.Invoke();
                return;
            }

            sceneResizeLiveUpdatePending = true;
            Dispatcher.UIThread.Post(() =>
            {
                sceneResizeLiveUpdatePending = false;
                if (isScene3DMode && !scene3DSuspendedByHiddenTab)
                {
                    SceneShaderLiveUpdateRequested?.Invoke();
                }
            }, DispatcherPriority.Render);
        }

        private void OnScene3DPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (!IsUnifiedSceneRendererActive || IsTransformGizmoDragging || IsWalkModeActive)
            {
                scene3DPointerDownLeft = false;
                return;
            }

            var props = e.GetCurrentPoint(this).Properties;
            if (props.IsLeftButtonPressed && !props.IsRightButtonPressed && !props.IsMiddleButtonPressed)
            {
                scene3DPointerDownLeft = true;
                scene3DPointerDownPos = e.GetPosition(this);
                scene3DPointerClickCount = e.ClickCount;
            }
            else
            {
                scene3DPointerDownLeft = false;
            }
        }

        private void OnScene3DPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
        {
            scene3DPointerDownLeft = false;
            bool wasCameraDragging = isSceneCameraPointerDragging;
            isSceneCameraPointerDragging = false;
            if (wasCameraDragging && isScene3DMode && !scene3DSuspendedByHiddenTab)
            {
                MarkSceneShaderDirty();
                RequestNextFrameRendering();
            }
        }

        private int scene3DPickRequestSeq;
        private System.Threading.CancellationTokenSource? scene3DPickCts;

        public sealed record Scene3DGpuPickRequest(
            Scene3DPreviewSnapshot Snapshot,
            IReadOnlyList<Scene3DRayPicker.AabbCandidate> Candidates,
            float ClickX,
            float ClickY,
            float ViewportWidth,
            float ViewportHeight,
            System.Numerics.Matrix4x4 ViewRightHanded,
            System.Numerics.Matrix4x4 ProjectionOpenGl,
            System.Numerics.Vector3 EyeRightHanded,
            float NearPlane,
            float FarPlane,
            bool Uses2DRenderer);

        public sealed record Scene3DGpuPickOutcome(
            Scene3DPickHit? Hit,
            bool UsedGpuPick,
            HashSet<int>? UnresolvedCandidateIndices);

        public Func<Scene3DGpuPickRequest, System.Threading.CancellationToken, System.Threading.Tasks.Task<Scene3DGpuPickOutcome?>>? Scene3DGpuPickAsync { get; set; }

        private void ApplyScene3DPickResult(Scene3DPickHit? hit, int clickCount)
        {
            scene3DSelectedItemIndex = hit?.Item.Index ?? -1;
            if (clickCount >= 2 && hit != null)
            {
                FocusCameraOnScene3DItem(hit.Item);
            }

            RequestNextFrameRendering();
            Scene3DObjectPicked?.Invoke(hit);
        }

        private void OnScene3DPointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            if (!IsUnifiedSceneRendererActive || !scene3DPointerDownLeft)
            {
                scene3DPointerDownLeft = false;
                return;
            }

            scene3DPointerDownLeft = false;
            if (e.InitialPressMouseButton != MouseButton.Left)
            {
                return;
            }

            var upPos = e.GetPosition(this);
            double dx = upPos.X - scene3DPointerDownPos.X;
            double dy = upPos.Y - scene3DPointerDownPos.Y;
            if (Math.Sqrt(dx * dx + dy * dy) >= Scene3DClickDragThresholdPx)
            {
                return;
            }

            int clickCount = scene3DPointerClickCount;
            if (TryStartAsyncGpuScene3DPick(upPos.X, upPos.Y, clickCount))
            {
                return;
            }

            var hit = TryPickScene3DAtViewportPoint(upPos.X, upPos.Y);
            ApplyScene3DPickResult(hit, clickCount);
        }

        private bool TryStartAsyncGpuScene3DPick(double x, double y, int clickCount)
        {
            var snapshot = activeSceneSnapshot;
            var vm = activeSceneViewModel;
            var gpuPick = Scene3DGpuPickAsync;
            bool isUnifiedSingle = isUnifiedAssetPreviewMode && !isScene3DMode;
            if (isUnifiedSingle
                || gpuPick == null
                || !IsUnifiedSceneRendererActive
                || snapshot == null
                || vm == null
                || !vm.IsShaderViewEnabled
                || !IsSceneShaderCompositeAllowed(ResolveCurrentScene3DDisplayMode())
                || Bounds.Width <= 1.0
                || Bounds.Height <= 1.0)
            {
                return false;
            }

            float width = (float)Bounds.Width;
            float height = (float)Bounds.Height;
            ComputeActiveScene3DMatrices(vm, width / height, out var sysView, out var sysProj, out var activeCamPos);
            GetEffectiveScene3DClipPlanes(out float nearPlane, out float farPlane);
            var sysViewProj = sysView * sysProj;
            if (!Scene3DRayPicker.CreateCameraRayFromViewportPoint((float)x, (float)y, width, height, sysViewProj, out var rayOrigin, out var rayDir))
            {
                return false;
            }

            var filters = vm.CreateFilterOptions();
            uint[]? pickLodMasks = null;
            var pickAccelerator = Scene3DCullingAccelerator.GetOrCreate(snapshot);
            if (pickAccelerator.HasLodGroups)
            {
                pickLodMasks = new uint[pickAccelerator.LodGroupCount];
                Scene3DCullingAccelerator.ExtractLodProjectionParameters(in sysProj, out float pickFovY, out bool pickIsOrtho, out float pickOrthoSize);
                pickAccelerator.EvaluateActiveLodMasks(activeCamPos, pickFovY, pickIsOrtho, pickOrthoSize, filters.EnableLodGroups, lodBias: 1f, pickLodMasks);
            }

            Scene3DLiveTransformOverride[] transformOverrides;
            lock (scene3DUploadLock)
            {
                transformOverrides = EffectiveSceneTransformOverridesLocked();
            }

            Func<Scene3DRenderItem, System.Numerics.Matrix4x4?>? worldOverride = transformOverrides.Length > 0
                ? item => FindTransformOverrideForItem(item, transformOverrides)?.WorldMatrix
                : null;

            Func<Scene3DRenderItem, bool> visibilityFilter = item =>
            {
                var ov = transformOverrides.Length > 0 ? FindTransformOverrideForItem(item, transformOverrides) : null;
                bool effectiveActive = ov != null ? ov.IsActive : item.IsActive;
                return PassesFilterWithOverride(item, filters, effectiveActive)
                    && (pickLodMasks == null || Scene3DCullingAccelerator.PassesLodMask(item, pickLodMasks));
            };

            var candidates = Scene3DRayPicker.CollectRayAabbCandidates(
                rayOrigin,
                rayDir,
                snapshot,
                visibilityFilter,
                worldOverride);

            var prevCts = scene3DPickCts;
            scene3DPickCts = null;
            if (prevCts != null)
            {
                try { prevCts.Cancel(); } catch { }
                prevCts.Dispose();
            }

            int seq = ++scene3DPickRequestSeq;
            if (candidates.Count == 0)
            {
                ApplyScene3DPickResult(null, clickCount);
                return true;
            }

            var occludersSnapshot = sceneOccluderMeshes;
            IReadOnlyDictionary<int, Scene3DOccluderMesh>? occluders = occludersSnapshot != null
                ? new SceneOccluderArrayDictionary(occludersSnapshot)
                : null;
            var gpuMeshes = sceneUniqueGpuMeshes;
            int meshCount = gpuMeshes?.Length ?? 0;

            var pickRequest = new Scene3DGpuPickRequest(
                Snapshot: snapshot,
                Candidates: candidates,
                ClickX: (float)x,
                ClickY: (float)y,
                ViewportWidth: width,
                ViewportHeight: height,
                ViewRightHanded: sysView,
                ProjectionOpenGl: sysProj,
                EyeRightHanded: activeCamPos,
                NearPlane: nearPlane,
                FarPlane: farPlane,
                Uses2DRenderer: vm.Uses2DRenderer);

            var cts = new System.Threading.CancellationTokenSource();
            scene3DPickCts = cts;
            var token = cts.Token;

            _ = gpuPick(pickRequest, token).ContinueWith(task =>
            {
                Scene3DGpuPickOutcome? outcome = null;
                if (task.IsCompletedSuccessfully)
                {
                    outcome = task.Result;
                }

                Scene3DPickHit? finalHit = null;
                if (outcome is { UsedGpuPick: true })
                {
                    finalHit = outcome.Hit;

                    // Test any non-GPU candidates (e.g. wireframe colliders or still-streaming meshes) on CPU
                    // and keep whichever surface is closer along the camera-to-mouse ray.
                    var unresolved = outcome.UnresolvedCandidateIndices;
                    if (unresolved != null && unresolved.Count > 0)
                    {
                        var cpuFallbackHit = Scene3DRayPicker.PickClosestItem(
                            rayOrigin,
                            rayDir,
                            snapshot,
                            visibilityFilter: item =>
                                unresolved.Contains(item.Index)
                                && (gpuMeshes == null || scene3DGlMeshesDeferred || ((uint)item.MeshIndex < (uint)meshCount && gpuMeshes[item.MeshIndex] != null)),
                            occluderMeshesByMeshIndex: occluders,
                            worldMatrixOverride: worldOverride);
                        if (cpuFallbackHit != null)
                        {
                            if (finalHit == null)
                            {
                                // Only allow an AABB-only fallback to replace an authoritative GPU miss if
                                // the unresolved candidate is non-enclosing (or used real triangles).
                                if (cpuFallbackHit.UsedTriangleTest || cpuFallbackHit.Distance > 0f)
                                {
                                    finalHit = cpuFallbackHit;
                                }
                            }
                            else if (cpuFallbackHit.UsedTriangleTest && cpuFallbackHit.Distance < finalHit.Distance)
                            {
                                finalHit = cpuFallbackHit;
                            }
                        }
                    }
                }
                else if (!token.IsCancellationRequested)
                {
                    finalHit = Scene3DRayPicker.PickClosestItem(
                        rayOrigin,
                        rayDir,
                        snapshot,
                        visibilityFilter: item =>
                            (gpuMeshes == null || scene3DGlMeshesDeferred || ((uint)item.MeshIndex < (uint)meshCount && gpuMeshes[item.MeshIndex] != null))
                            && visibilityFilter(item),
                        occluderMeshesByMeshIndex: occluders,
                        worldMatrixOverride: worldOverride);
                }

                Dispatcher.UIThread.Post(() =>
                {
                    if (token.IsCancellationRequested
                        || seq != scene3DPickRequestSeq
                        || !IsUnifiedSceneRendererActive
                        || !ReferenceEquals(activeSceneSnapshot, snapshot))
                    {
                        return;
                    }

                    ApplyScene3DPickResult(finalHit, clickCount);
                }, DispatcherPriority.Input);
            }, System.Threading.Tasks.TaskScheduler.Default);

            return true;
        }

        private Scene3DPickHit? TryPickScene3DAtViewportPoint(double x, double y)
        {
            var snapshot = activeSceneSnapshot;
            var vm = activeSceneViewModel;
            bool isUnifiedSingle = isUnifiedAssetPreviewMode && !isScene3DMode;
            if (!IsUnifiedSceneRendererActive || snapshot == null || (!isUnifiedSingle && vm == null) || Bounds.Width <= 1.0 || Bounds.Height <= 1.0)
            {
                return null;
            }

            float width = (float)Bounds.Width;
            float height = (float)Bounds.Height;
            System.Numerics.Matrix4x4 sysView;
            System.Numerics.Matrix4x4 sysProj;
            System.Numerics.Vector3 activeCamPos;
            if (isUnifiedSingle)
            {
                ComputeUnifiedOrbitMatrices(width / height, out sysView, out sysProj, out activeCamPos);
            }
            else
            {
                ComputeActiveScene3DMatrices(vm!, width / height, out sysView, out sysProj, out activeCamPos);
            }
            var sysViewProj = sysView * sysProj;

            if (!Scene3DRayPicker.CreateCameraRayFromViewportPoint((float)x, (float)y, width, height, sysViewProj, out var rayOrigin, out var rayDir))
            {
                return null;
            }

            var filters = isUnifiedSingle ? null : vm!.CreateFilterOptions();
            var gpuMeshes = sceneUniqueGpuMeshes;
            int meshCount = gpuMeshes?.Length ?? 0;
            var occludersSnapshot = sceneOccluderMeshes;
            IReadOnlyDictionary<int, Scene3DOccluderMesh>? occluders = occludersSnapshot != null
                ? new SceneOccluderArrayDictionary(occludersSnapshot)
                : null;

            uint[]? pickLodMasks = null;
            var pickAccelerator = Scene3DCullingAccelerator.GetOrCreate(snapshot);
            if (pickAccelerator.HasLodGroups)
            {
                pickLodMasks = new uint[pickAccelerator.LodGroupCount];
                Scene3DCullingAccelerator.ExtractLodProjectionParameters(in sysProj, out float pickFovY, out bool pickIsOrtho, out float pickOrthoSize);
                pickAccelerator.EvaluateActiveLodMasks(activeCamPos, pickFovY, pickIsOrtho, pickOrthoSize, filters == null || filters.EnableLodGroups, lodBias: 1f, pickLodMasks);
            }

            Scene3DLiveTransformOverride[] transformOverrides;
            lock (scene3DUploadLock)
            {
                transformOverrides = EffectiveSceneTransformOverridesLocked();
            }

            return Scene3DRayPicker.PickClosestItem(
                rayOrigin,
                rayDir,
                snapshot,
                visibilityFilter: item =>
                {
                    if (!(gpuMeshes == null || scene3DGlMeshesDeferred || ((uint)item.MeshIndex < (uint)meshCount && gpuMeshes[item.MeshIndex] != null)))
                    {
                        return false;
                    }
                    if (filters != null)
                    {
                        var ov = transformOverrides.Length > 0 ? FindTransformOverrideForItem(item, transformOverrides) : null;
                        bool effectiveActive = ov != null ? ov.IsActive : item.IsActive;
                        if (!PassesFilterWithOverride(item, filters, effectiveActive))
                        {
                            return false;
                        }
                    }
                    return pickLodMasks == null || Scene3DCullingAccelerator.PassesLodMask(item, pickLodMasks);
                },
                occluderMeshesByMeshIndex: occluders,
                worldMatrixOverride: transformOverrides.Length > 0
                    ? item => FindTransformOverrideForItem(item, transformOverrides)?.WorldMatrix
                    : null);
        }

        private void ComputeUnifiedOrbitMatrices(
            float aspect,
            out System.Numerics.Matrix4x4 sysView,
            out System.Numerics.Matrix4x4 sysProj,
            out System.Numerics.Vector3 activeCamPos)
        {
            float cosP = MathF.Cos(NavigationOrbit.Pitch);
            var eye = NavigationOrbit.Target + new System.Numerics.Vector3(
                MathF.Sin(NavigationOrbit.Yaw) * cosP * NavigationOrbit.Distance,
                MathF.Sin(NavigationOrbit.Pitch) * NavigationOrbit.Distance,
                MathF.Cos(NavigationOrbit.Yaw) * cosP * NavigationOrbit.Distance);
            sysView = System.Numerics.Matrix4x4.CreateLookAt(eye, NavigationOrbit.Target, System.Numerics.Vector3.UnitY);
            sysProj = ComputeOpenGlPerspectiveMatrix(aspect, fovDegrees: 50f, unifiedOrbitNear, unifiedOrbitFar);
            activeCamPos = eye;
        }

        private static System.Numerics.Matrix4x4 ComputeOpenGlPerspectiveMatrix(
            float aspectRatio,
            float fovDegrees,
            float nearPlane,
            float farPlane)
        {
            float safeAspect = float.IsFinite(aspectRatio) && aspectRatio > 0.01f ? aspectRatio : 16f / 9f;
            float fovRad = Math.Clamp(fovDegrees, 20f, 120f) * (MathF.PI / 180f);
            float near = Math.Max(0.001f, nearPlane);
            float far = Math.Max(near + 1f, farPlane);

            float yScale = 1.0f / MathF.Tan(fovRad * 0.5f);
            float xScale = yScale / safeAspect;
            float invRange = 1.0f / (near - far);

            return new System.Numerics.Matrix4x4(
                xScale, 0f, 0f, 0f,
                0f, yScale, 0f, 0f,
                0f, 0f, (far + near) * invRange, -1f,
                0f, 0f, (2f * far * near) * invRange, 0f);
        }

        private void ComputeActiveScene3DMatrices(
            Scene3DPreviewViewModel vm,
            float aspect,
            out System.Numerics.Matrix4x4 sysView,
            out System.Numerics.Matrix4x4 sysProj,
            out System.Numerics.Vector3 activeCamPos)
        {
            if (vm.UsesPlanarNavigation)
            {
                sysView = scenePlanarCamera.View;
                sysProj = scenePlanarCamera.Projection(aspect);
                activeCamPos = scenePlanarCamera.Eye;
            }
            else if (!vm.ForcePerspective && vm.SelectedCamera.Camera is { } camera)
            {
                sysView = camera.View;
                sysProj = camera.Projection(aspect);
                activeCamPos = camera.PositionRH;
            }
            else if (vm.CanUseWalkMode && vm.IsWalkModeEnabled)
            {
                if (!walkModeWasActive)
                {
                    SyncWalkModeStateFromViewModel(vm);
                }
                else
                {
                    EnsureWalkColliderIndexIfNeeded(activeSceneSnapshot, vm, allowAsync: true);
                }
                sceneWalkController.ComputeCameraPose(
                    sceneColliderIndex,
                    GetActiveWalkColliderFilter(),
                    out activeCamPos,
                    out var lookTarget,
                    out _);
                sysView = System.Numerics.Matrix4x4.CreateLookAt(activeCamPos, lookTarget, System.Numerics.Vector3.UnitY);
                sysProj = ComputeWalkProjection(aspect);
            }
            else if (vm.IsFreeCameraEnabled)
            {
                NavigationCamera.MoveSpeed = (float)vm.CameraMoveSpeed;
                sysView = NavigationCamera.ComputeViewMatrix();
                sysProj = InspectionProjection(aspect);
                activeCamPos = NavigationCamera.Position;
            }
            else
            {
                float cosP = MathF.Cos(NavigationOrbit.Pitch);
                var eye = NavigationOrbit.Target + new System.Numerics.Vector3(
                    MathF.Sin(NavigationOrbit.Yaw) * cosP * NavigationOrbit.Distance,
                    MathF.Sin(NavigationOrbit.Pitch) * NavigationOrbit.Distance,
                    MathF.Cos(NavigationOrbit.Yaw) * cosP * NavigationOrbit.Distance);
                sysView = System.Numerics.Matrix4x4.CreateLookAt(eye, NavigationOrbit.Target, System.Numerics.Vector3.UnitY);
                sysProj = InspectionProjection(aspect);
                activeCamPos = eye;
            }
        }

        private System.Numerics.Matrix4x4 InspectionProjection(float aspect) =>
            IsInspectingIn3D && inspectionSource is { NearClip: > 0 } source
                ? source.Projection(aspect, forcePerspective: true) : NavigationCamera.ComputeProjectionMatrix(aspect);

        private System.Numerics.Matrix4x4 ComputeWalkProjection(float aspect)
        {
            float savedNear = NavigationCamera.NearPlane;
            float walkNear = MathF.Min(MathF.Max(0.03f, savedNear), 0.08f);
            NavigationCamera.NearPlane = walkNear;
            var proj = InspectionProjection(aspect);
            NavigationCamera.NearPlane = savedNear;
            return proj;
        }

        internal void GetEffectiveScene3DClipPlanes(out float nearPlane, out float farPlane)
        {
            if (IsPlanarCameraActive)
            {
                nearPlane = ScenePlanarCamera.Near;
                farPlane = scenePlanarCamera.Far;
                return;
            }
            if (SelectedSceneCamera is { } camera && (!IsInspectingIn3D || camera.NearClip > 0))
            {
                nearPlane = camera.NearClip;
                farPlane = camera.FarClip;
                return;
            }
            if (IsWalkModeActive)
            {
                nearPlane = MathF.Min(MathF.Max(0.03f, NavigationCamera.NearPlane), 0.08f);
                farPlane = Math.Max(nearPlane + 10f, NavigationCamera.FarPlane);
                return;
            }
            nearPlane = Math.Max(0.02f, NavigationCamera.NearPlane);
            farPlane = Math.Max(nearPlane + 10f, NavigationCamera.FarPlane);
        }

        public void LoadFullScene3D(Scene3DPreviewSnapshot snapshot, Scene3DPreviewViewModel viewModel)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            ArgumentNullException.ThrowIfNull(viewModel);

            EnsureScene3DPickingHandlersAttached();
            StopSceneFlyTimer();
            ClearNativeMeshPresentation();
            ClearAvatarPreviewState();
            ClearMeshPreviewSource();
            ApplyMaterialResetState(resetMaterialOverrides: true);
            ReleasePreviousSceneStateBeforeSwap(snapshot);

            activeSceneSnapshot = snapshot;
            activeSceneViewModel = viewModel;
            isUnifiedAssetPreviewMode = false;
            isScene3DMode = true;
            isScene3DStreamingLoad = false;
            ClearHiddenTabSuspensionForIncomingLoad();
            ResetDeferredGlFallbackSyncStateLocked(acquireLock: true);
            scene3DSelectedItemIndex = -1;
            scene3DPointerDownLeft = false;
            isSceneCameraPointerDragging = false;
            ResetSceneCameraMoveTimestamp();
            ResetScene3DShaderCameraTracking();
            InvalidateSceneOcclusionCuller();
            lastReportedVisible = -1;
            lastReportedFrustumCulled = -1;
            lastReportedOcclusionCulled = -1;
            lastReportedFilterCulled = -1;
            lastReportedLodCulled = -1;

            ApplySceneCameraFocus(snapshot, viewModel);
            SyncScene3DSettingsFromViewModel();
            RefreshScene3DShaderCameraNow();

            int loadId = ++scene3DLoadCounter;
            ++meshLoadCounter;

            lock (scene3DUploadLock)
            {
                pendingCleanupScene3DGpuResources = false;
                pendingScene3DMeshUploads.Clear();
                System.Threading.Interlocked.Exchange(ref pendingScene3DMeshUploadBytes, 0);
                hasPendingScene3DMeshBatches = false;
                pendingResetSceneMeshes = false;
                pendingScene3DTextureUploads.Clear();
                pendingResetSceneTextures = true;
                sceneOccluderMeshes = null;
                sceneOccluderLoadId = loadId;
                activeSceneLiveMaterialOverride = null;
                ResetSessionOverridesLocked();
                ClearPendingScene3DShaderFrameLocked();
                pendingLiveOverrideGpuSync = false;
            }

            MarkSceneShaderDirty();
            RequestNextFrameRendering();
            SceneShaderLiveUpdateRequested?.Invoke();

            // Prepare ONLY unique meshes (deduplicated ~100-1,200 instead of 6,000+ instances!) on background thread
            System.Threading.Tasks.Task.Run(() =>
            {
                var uniqueList = snapshot.UniqueMeshes;
                var prepared = new PreparedUniqueMeshCpu[uniqueList.Count];

                for (int u = 0; u < uniqueList.Count; u++)
                {
                    if (loadId != scene3DLoadCounter) return;
                    prepared[u] = BuildUniqueMeshCpuPayload(uniqueList[u]);
                    // Drop any pre-built CPU geometry on the snapshot once copied into the staging batch.
                    uniqueList[u].PreparedGeometry = null;
                }

                if (loadId != scene3DLoadCounter) return;

                lock (scene3DUploadLock)
                {
                    pendingScene3DCpuMeshes = prepared;
                    hasPendingScene3DUpload = true;
                }

                Dispatcher.UIThread.Post(() =>
                {
                    if (loadId != scene3DLoadCounter || !isScene3DMode) return;
                    RequestNextFrameRendering();
                    MeshGeometryLoaded?.Invoke(false);
                });
            });
        }

        /// <summary>
        /// Enters full-scene 3D preview mode immediately without waiting for every bundle's meshes to be in RAM.
        /// Any inline/collider geometry is queued right away; remaining meshes stream in progressively via
        /// <see cref="ApplyScene3DMeshBatch"/> and CPU staging buffers are discarded immediately after GL upload.
        /// </summary>
        public void LoadFullScene3DStreaming(Scene3DPreviewSnapshot snapshot, Scene3DPreviewViewModel viewModel)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            ArgumentNullException.ThrowIfNull(viewModel);

            EnsureScene3DPickingHandlersAttached();
            StopSceneFlyTimer();
            ClearNativeMeshPresentation();
            ClearAvatarPreviewState();
            ClearMeshPreviewSource();
            ApplyMaterialResetState(resetMaterialOverrides: true);
            ReleasePreviousSceneStateBeforeSwap(snapshot);

            activeSceneSnapshot = snapshot;
            activeSceneViewModel = viewModel;
            isUnifiedAssetPreviewMode = false;
            isScene3DMode = true;
            isScene3DStreamingLoad = true;
            ClearHiddenTabSuspensionForIncomingLoad();
            ResetDeferredGlFallbackSyncStateLocked(acquireLock: true);
            scene3DSelectedItemIndex = -1;
            scene3DPointerDownLeft = false;
            isSceneCameraPointerDragging = false;
            ResetSceneCameraMoveTimestamp();
            ResetScene3DShaderCameraTracking();
            InvalidateSceneOcclusionCuller();
            lastReportedVisible = -1;
            lastReportedFrustumCulled = -1;
            lastReportedOcclusionCulled = -1;
            lastReportedFilterCulled = -1;
            lastReportedLodCulled = -1;

            ApplySceneCameraFocus(snapshot, viewModel);
            SyncScene3DSettingsFromViewModel();
            RefreshScene3DShaderCameraNow();

            int loadId = ++scene3DLoadCounter;
            ++meshLoadCounter;

            List<PendingScene3DMeshUpload>? initialInlineMeshes = null;
            long initialBytes = 0;
            var uniqueList = snapshot.UniqueMeshes;
            for (int u = 0; u < uniqueList.Count; u++)
            {
                var um = uniqueList[u];
                if (um.PreparedGeometry is { IsValid: true } prebuilt)
                {
                    initialInlineMeshes ??= new List<PendingScene3DMeshUpload>(16);
                    initialInlineMeshes.Add(new PendingScene3DMeshUpload(loadId, um.MeshIndex, prebuilt));
                    initialBytes += prebuilt.EstimatedCpuBytes;
                }
                else if (um.ColliderGeometry != null)
                {
                    var colPayload = Scene3DMeshGeometryBuilder.BuildFromCollider(um.ColliderGeometry);
                    if (colPayload.IsValid)
                    {
                        initialInlineMeshes ??= new List<PendingScene3DMeshUpload>(16);
                        initialInlineMeshes.Add(new PendingScene3DMeshUpload(loadId, um.MeshIndex, colPayload));
                        initialBytes += colPayload.EstimatedCpuBytes;
                    }
                }
            }

            lock (scene3DUploadLock)
            {
                pendingCleanupScene3DGpuResources = false;
                pendingScene3DCpuMeshes = null;
                hasPendingScene3DUpload = false;
                pendingScene3DMeshUploads.Clear();
                pendingScene3DTextureUploads.Clear();
                pendingResetSceneMeshes = true;
                pendingResetSceneTextures = true;
                sceneOccluderMeshes = null;
                sceneOccluderLoadId = loadId;
                activeSceneLiveMaterialOverride = null;
                ResetSessionOverridesLocked();
                ClearPendingScene3DShaderFrameLocked();
                pendingLiveOverrideGpuSync = false;

                if (initialInlineMeshes != null && initialInlineMeshes.Count > 0)
                {
                    pendingScene3DMeshUploads.AddRange(initialInlineMeshes);
                    System.Threading.Interlocked.Exchange(ref pendingScene3DMeshUploadBytes, initialBytes);
                    hasPendingScene3DMeshBatches = true;
                }
                else
                {
                    System.Threading.Interlocked.Exchange(ref pendingScene3DMeshUploadBytes, 0);
                    hasPendingScene3DMeshBatches = false;
                }
            }

            if (initialInlineMeshes != null && initialInlineMeshes.Count > 0 && Scene3DMeshBatchReceived != null)
            {
                var inlinePairs = new (int MeshIndex, Scene3DMeshGeometryPayload Payload)[initialInlineMeshes.Count];
                for (int i = 0; i < initialInlineMeshes.Count; i++)
                {
                    inlinePairs[i] = (initialInlineMeshes[i].MeshIndex, initialInlineMeshes[i].Payload);
                }
                Scene3DMeshBatchReceived.Invoke(snapshot, inlinePairs);
            }

            MarkSceneShaderDirty();
            RequestOpenGlFrameIfNeeded();
            SceneShaderLiveUpdateRequested?.Invoke();
            MeshGeometryLoaded?.Invoke(false);
        }

        public void LoadUnifiedAssetScene(
            Scene3DPreviewSnapshot snapshot,
            IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>? initialTextures = null,
            bool preserveCamera = false)
        {
            ArgumentNullException.ThrowIfNull(snapshot);

            EnsureScene3DPickingHandlersAttached();
            StopSceneFlyTimer();
            ClearNativeMeshPresentation();
            ClearAvatarPreviewState();
            ClearMeshPreviewSource();
            ApplyMaterialResetState(resetMaterialOverrides: !preserveCamera);
            ReleasePreviousSceneStateBeforeSwap(snapshot);

            activeSceneSnapshot = snapshot;
            activeSceneViewModel = null;
            isScene3DMode = false;
            isScene3DStreamingLoad = false;
            isUnifiedAssetPreviewMode = true;
            ClearHiddenTabSuspensionForIncomingLoad();
            ResetDeferredGlFallbackSyncStateLocked(acquireLock: true);
            scene3DSelectedItemIndex = -1;
            scene3DPointerDownLeft = false;
            _scene3DDisplayMode = Scene3DDisplayMode.LitPbr;
            _scene3DUseSceneLights = snapshot.SceneLights.Count > 0;

            int loadId = ++scene3DLoadCounter;
            ++meshLoadCounter;

            var uniqueList = snapshot.UniqueMeshes;
            var initialMeshes = new List<PendingScene3DMeshUpload>(uniqueList.Count);
            long initialBytes = 0;
            for (int u = 0; u < uniqueList.Count; u++)
            {
                var um = uniqueList[u];
                Scene3DMeshGeometryPayload? payload = null;
                if (um.PreparedGeometry is { IsValid: true } prebuilt)
                {
                    payload = prebuilt;
                    um.PreparedGeometry = null;
                }
                else
                {
                    var cpu = BuildUniqueMeshCpuPayload(um);
                    if (cpu.InterleavedPosNormUv.Length >= SceneVertexFloatStride && cpu.Indices.Length >= 3)
                    {
                        payload = new Scene3DMeshGeometryPayload
                        {
                            InterleavedPosNormUv = cpu.InterleavedPosNormUv,
                            Indices = cpu.Indices,
                            OccluderMesh = cpu.OccluderMesh
                        };
                    }
                }

                if (payload is { IsValid: true })
                {
                    initialMeshes.Add(new PendingScene3DMeshUpload(loadId, um.MeshIndex, payload));
                    initialBytes += payload.EstimatedCpuBytes;
                }
            }

            lock (scene3DUploadLock)
            {
                pendingCleanupScene3DGpuResources = false;
                pendingScene3DCpuMeshes = null;
                hasPendingScene3DUpload = false;
                pendingScene3DMeshUploads.Clear();
                pendingScene3DTextureUploads.Clear();
                pendingResetSceneMeshes = true;
                pendingResetSceneTextures = true;
                if (!preserveCamera)
                {
                    activeSceneLiveMaterialOverride = null;
                    ResetSessionOverridesLocked();
                    pendingLiveOverrideGpuSync = false;
                }
                else
                {
                    if (activeSceneLiveMaterialOverride != null)
                    {
                        pendingLiveOverrideGpuSync = true;
                    }
                    pendingSessionMaterialGpuSync = true;
                }

                if (initialMeshes.Count > 0)
                {
                    pendingScene3DMeshUploads.AddRange(initialMeshes);
                    System.Threading.Interlocked.Exchange(ref pendingScene3DMeshUploadBytes, initialBytes);
                    hasPendingScene3DMeshBatches = true;
                }
                else
                {
                    System.Threading.Interlocked.Exchange(ref pendingScene3DMeshUploadBytes, 0);
                    hasPendingScene3DMeshBatches = false;
                }

                if (initialTextures != null && initialTextures.Count > 0)
                {
                    for (int i = 0; i < initialTextures.Count; i++)
                    {
                        var tex = initialTextures[i];
                        if (tex.TextureIndex >= 0 && tex.Rgba is { Length: > 0 } && tex.Width > 0 && tex.Height > 0)
                        {
                            pendingScene3DTextureUploads.Add(new PendingScene3DTextureUpload(
                                loadId, tex.TextureIndex, tex.Rgba, tex.Width, tex.Height, tex.PreserveAlpha));
                        }
                    }
                }
            }

            ApplyUnifiedAssetCameraFocus(snapshot, preserveCamera);
            RequestNextFrameRendering();
            MeshGeometryLoaded?.Invoke(false);
        }

        private void ApplyUnifiedAssetCameraFocus(Scene3DPreviewSnapshot snapshot, bool preserveCamera)
        {
            var fMin = snapshot.FocusBoundsMin;
            var fMax = snapshot.FocusBoundsMax;
            if ((fMax - fMin).LengthSquared() < 1e-6f)
            {
                fMin = snapshot.BoundsMin;
                fMax = snapshot.BoundsMax;
            }

            var center = (fMin + fMax) * 0.5f;
            float radius = MathF.Max(0.01f, (fMax - fMin).Length() * 0.5f);
            unifiedOrbitBaseRadius = radius;
            unifiedOrbitNear = Math.Clamp(radius * 0.01f, 0.001f, 0.5f);
            unifiedOrbitFar = Math.Max(100f, radius * 200f);

            if (!preserveCamera)
            {
                NavigationOrbit.Target = center;
                NavigationOrbit.Distance = radius * 2.55f;
                ApplyUnifiedOrbitPresetAngles(viewPreset);
            }
        }

        private void ApplyUnifiedOrbitPresetAngles(MeshPreviewViewPreset preset)
        {
            switch (preset)
            {
                case MeshPreviewViewPreset.Front:
                    NavigationOrbit.Yaw = 0f;
                    NavigationOrbit.Pitch = 0f;
                    break;
                case MeshPreviewViewPreset.Back:
                    NavigationOrbit.Yaw = MathF.PI;
                    NavigationOrbit.Pitch = 0f;
                    break;
                case MeshPreviewViewPreset.Left:
                    NavigationOrbit.Yaw = -MathF.PI * 0.5f;
                    NavigationOrbit.Pitch = 0f;
                    break;
                case MeshPreviewViewPreset.Right:
                    NavigationOrbit.Yaw = MathF.PI * 0.5f;
                    NavigationOrbit.Pitch = 0f;
                    break;
                case MeshPreviewViewPreset.Top:
                    NavigationOrbit.Yaw = 0f;
                    NavigationOrbit.Pitch = 1.52f;
                    break;
                default:
                    NavigationOrbit.Yaw = 0.65f;
                    NavigationOrbit.Pitch = 0.35f;
                    break;
            }
        }

        internal void ApplyUnifiedOrbitViewPreset(MeshPreviewViewPreset preset)
        {
            ApplyUnifiedOrbitPresetAngles(preset);
            RequestNextFrameRendering();
        }

        internal void ResetUnifiedOrbitView()
        {
            if (activeSceneSnapshot != null)
            {
                ApplyUnifiedAssetCameraFocus(activeSceneSnapshot, preserveCamera: false);
            }
            else
            {
                ApplyUnifiedOrbitPresetAngles(viewPreset);
            }
            RequestNextFrameRendering();
        }

        internal void RotateUnifiedOrbit(float deltaYawRadians, float deltaPitchRadians)
        {
            NavigationOrbit.Yaw += deltaYawRadians;
            NavigationOrbit.Pitch = Math.Clamp(NavigationOrbit.Pitch + deltaPitchRadians, -1.52f, 1.52f);
            RequestNextFrameRendering();
        }

        internal void FocusUnifiedSubMesh(int subMeshIndex)
        {
            var snapshot = activeSceneSnapshot;
            if (!isUnifiedAssetPreviewMode || snapshot == null || (uint)subMeshIndex >= (uint)snapshot.Items.Count)
            {
                return;
            }

            scene3DSelectedItemIndex = subMeshIndex;
            FocusCameraOnScene3DItem(snapshot.Items[subMeshIndex]);
        }

        /// <summary>
        /// Streams compact right-handed GPU-ready mesh payloads from an ephemeral bundle reader directly
        /// to OpenGL VRAM while the user navigates the scene; CPU arrays are released right after upload.
        /// </summary>
        public void ApplyScene3DMeshBatch(
            Scene3DPreviewSnapshot expectedSnapshot,
            IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> batch,
            bool forceGlUpload = false)
        {
            if (expectedSnapshot == null || batch == null || batch.Count == 0)
            {
                return;
            }

            bool deferGlUpload = ShouldDeferOpenGlStreamingUploads(forceGlUpload);
            bool addedAny = false;
            bool occludersUpdated = false;
            lock (scene3DUploadLock)
            {
                if (!IsUnifiedSceneRendererActive || !ReferenceEquals(activeSceneSnapshot, expectedSnapshot))
                {
                    return;
                }

                int currentLoadId = scene3DLoadCounter;
                if (deferGlUpload)
                {
                    int expectedSlots = expectedSnapshot.UniqueMeshCount;
                    int maxIdx = expectedSlots;
                    for (int i = 0; i < batch.Count; i++)
                    {
                        var item = batch[i];
                        if (item.MeshIndex >= 0 && item.Payload != null && item.Payload.IsValid)
                        {
                            addedAny = true;
                            if (item.MeshIndex + 1 > maxIdx)
                            {
                                maxIdx = item.MeshIndex + 1;
                            }
                        }
                    }

                    if (addedAny)
                    {
                        scene3DGlMeshesDeferred = true;
                        if (scene3DGlMeshSyncInFlight)
                        {
                            scene3DGlMeshDeferredWhileSyncing = true;
                        }
                        if (maxIdx > 0 && ShouldRetainCpuOccluderMeshes())
                        {
                            var occluders = EnsureOccluderArrayCapacityLocked(currentLoadId, maxIdx);
                            for (int i = 0; i < batch.Count; i++)
                            {
                                var item = batch[i];
                                if (item.Payload != null && item.Payload.IsValid && (uint)item.MeshIndex < (uint)occluders.Length)
                                {
                                    occluders[item.MeshIndex] = item.Payload.OccluderMesh;
                                    occludersUpdated = true;
                                }
                            }
                        }
                    }
                }
                else
                {
                    long addedBytes = 0;
                    for (int i = 0; i < batch.Count; i++)
                    {
                        var item = batch[i];
                        if (item.MeshIndex >= 0 && item.Payload != null && item.Payload.IsValid)
                        {
                            pendingScene3DMeshUploads.Add(new PendingScene3DMeshUpload(currentLoadId, item.MeshIndex, item.Payload));
                            addedBytes += item.Payload.EstimatedCpuBytes;
                            addedAny = true;
                        }
                    }

                    if (addedAny)
                    {
                        System.Threading.Interlocked.Add(ref pendingScene3DMeshUploadBytes, addedBytes);
                        hasPendingScene3DMeshBatches = true;
                    }
                }
            }

            if (addedAny)
            {
                if (occludersUpdated)
                {
                    System.Threading.Interlocked.Increment(ref sceneOccluderMeshVersion);
                    InvalidateSceneOcclusionCuller();
                }

                if (isScene3DMode && !forceGlUpload)
                {
                    Scene3DMeshBatchReceived?.Invoke(expectedSnapshot, batch);
                    MarkSceneShaderDirty();
                }

                if (!deferGlUpload)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (IsUnifiedSceneRendererActive && ReferenceEquals(activeSceneSnapshot, expectedSnapshot))
                        {
                            RequestNextFrameRendering();
                        }
                    }, DispatcherPriority.Render);
                }
            }
        }

        public long GetPendingScene3DMeshUploadBytes()
            => System.Threading.Interlocked.Read(ref pendingScene3DMeshUploadBytes);

        public int GetPendingScene3DTextureUploadCount()
        {
            lock (scene3DUploadLock)
            {
                return pendingScene3DTextureUploads.Count;
            }
        }

        /// <summary>
        /// Streams decoded RGBA textures from the existing preview texture pipeline onto the GPU
        /// incrementally while the user is already navigating the 3D scene.
        /// </summary>
        public void ApplyScene3DTextureBatch(
            Scene3DPreviewSnapshot expectedSnapshot,
            IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)> batch,
            bool forceGlUpload = false)
        {
            if (expectedSnapshot == null || batch == null || batch.Count == 0)
            {
                return;
            }

            bool deferGlUpload = ShouldDeferOpenGlStreamingUploads(forceGlUpload);
            lock (scene3DUploadLock)
            {
                if (!IsUnifiedSceneRendererActive || !ReferenceEquals(activeSceneSnapshot, expectedSnapshot))
                {
                    return;
                }

                if (deferGlUpload)
                {
                    scene3DGlTexturesDeferred = true;
                    if (scene3DGlTextureSyncInFlight)
                    {
                        scene3DGlTextureDeferredWhileSyncing = true;
                    }
                }
                else
                {
                    int currentLoadId = scene3DLoadCounter;
                    for (int i = 0; i < batch.Count; i++)
                    {
                        var item = batch[i];
                        if (item.TextureIndex >= 0 && item.Rgba is { Length: > 0 } && item.Width > 0 && item.Height > 0)
                        {
                            pendingScene3DTextureUploads.Add(new PendingScene3DTextureUpload(
                                currentLoadId, item.TextureIndex, item.Rgba, item.Width, item.Height, item.PreserveAlpha));
                        }
                    }
                }
            }

            if (!deferGlUpload)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (IsUnifiedSceneRendererActive && ReferenceEquals(activeSceneSnapshot, expectedSnapshot))
                    {
                        RequestNextFrameRendering();
                    }
                }, DispatcherPriority.Render);
            }
        }

        private void ApplySceneCameraFocus(Scene3DPreviewSnapshot snapshot, Scene3DPreviewViewModel viewModel)
        {
            var fMin = snapshot.FocusBoundsMin;
            var fMax = snapshot.FocusBoundsMax;
            if ((fMax - fMin).LengthSquared() < 1e-6f)
            {
                fMin = snapshot.BoundsMin;
                fMax = snapshot.BoundsMax;
            }

            sceneFreeCamera.FocusBounds(fMin, fMax, snapshot.BoundsMin, snapshot.BoundsMax);
            scenePlanarCamera.Frame(fMin, fMax, snapshot.BoundsMin, snapshot.BoundsMax, SceneAspect, viewModel.SelectedCamera.Camera);
            studioOrbit.Target = (fMin + fMax) * 0.5f;
            float radius = MathF.Max(1f, (fMax - fMin).Length() * 0.5f);
            studioOrbit.Distance = Math.Clamp(radius * 1.5f, 3f, 400f);
            studioOrbit.Yaw = 0.65f;
            studioOrbit.Pitch = 0.42f;
            inspectionSource = null;
            AlignInspectionCamera(snapshot, viewModel);

            viewModel.CameraMoveSpeed = sceneFreeCamera.MoveSpeed;
            viewModel.UpdateCameraReadout(viewModel.UsesPlanarNavigation ? scenePlanarCamera.Eye : viewModel.SelectedCamera.Camera?.PositionRH ?? sceneFreeCamera.Position);
        }

        private void AlignInspectionCamera(Scene3DPreviewSnapshot snapshot, Scene3DPreviewViewModel vm)
        {
            if (!vm.ForcePerspective || vm.SelectedCamera.Camera is not { } source || ReferenceEquals(source, inspectionSource)) return;
            inspectionSource = source;
            var forward = source.ForwardRH;
            cameraInspection.Position = source.PositionRH;
            cameraInspection.YawRadians = MathF.Atan2(forward.X, forward.Z);
            cameraInspection.PitchRadians = Math.Clamp(MathF.Asin(Math.Clamp(forward.Y, -1, 1)),
                -FreeFlyCameraState.MaxPitchRadians, FreeFlyCameraState.MaxPitchRadians);
            cameraInspection.NearPlane = sceneFreeCamera.NearPlane;
            cameraInspection.FarPlane = sceneFreeCamera.FarPlane;
            cameraInspection.FovDegrees = source.FieldOfView;
            var center = (snapshot.FocusBoundsMin + snapshot.FocusBoundsMax) * 0.5f;
            cameraOrbit.Distance = MathF.Max(0.1f, System.Numerics.Vector3.Distance(center, source.PositionRH));
            cameraOrbit.Target = source.PositionRH + forward * cameraOrbit.Distance;
            cameraOrbit.Yaw = MathF.Atan2(-forward.X, -forward.Z);
            cameraOrbit.Pitch = -cameraInspection.PitchRadians;
        }

        public void ResetSceneFreeCamera()
        {
            if (activeSceneSnapshot != null && activeSceneViewModel != null)
            {
                ApplySceneCameraFocus(activeSceneSnapshot, activeSceneViewModel);
                activeSceneViewModel.SelectedCamera = Scene3DCameraChoice.Studio;
                if (IsWalkModeActive)
                {
                    var filter = GetActiveWalkColliderFilter();
                    sceneWalkController.SyncFromFreeCamera(NavigationCamera, sceneColliderIndex, filter, snapToGroundIfWithinProbe: false);
                    UpdateWalkVisualMeshBubbleIfNeeded(activeSceneSnapshot, activeSceneViewModel);
                    sceneWalkController.InvalidateGroundSupport();
                    EnsureSceneFlyTimerRunning();
                }
                RefreshScene3DShaderCameraNow();
                MarkSceneShaderDirty();
                RequestNextFrameRendering();
                SceneShaderLiveUpdateRequested?.Invoke();
            }
        }

        internal bool TryCaptureScene3DCameraPose(out System.Numerics.Vector3 position, out float yaw, out float pitch)
        {
            if (!isScene3DMode || isUnifiedAssetPreviewMode || activeSceneViewModel == null)
            {
                position = default;
                yaw = 0f;
                pitch = 0f;
                return false;
            }

            if (IsWalkModeActive)
            {
                var filter = GetActiveWalkColliderFilter();
                sceneWalkController.ComputeCameraPose(sceneColliderIndex, filter, out var walkEye, out _, out _);
                position = walkEye;
                yaw = sceneWalkController.YawRadians;
                pitch = sceneWalkController.PitchRadians;
            }
            else if (activeSceneViewModel.IsFreeCameraEnabled)
            {
                position = NavigationCamera.Position;
                yaw = NavigationCamera.YawRadians;
                pitch = NavigationCamera.PitchRadians;
            }
            else
            {
                float cosP = MathF.Cos(NavigationOrbit.Pitch);
                var eye = NavigationOrbit.Target + new System.Numerics.Vector3(
                    MathF.Sin(NavigationOrbit.Yaw) * cosP * NavigationOrbit.Distance,
                    MathF.Sin(NavigationOrbit.Pitch) * NavigationOrbit.Distance,
                    MathF.Cos(NavigationOrbit.Yaw) * cosP * NavigationOrbit.Distance);
                var dir = NavigationOrbit.Target - eye;
                float len = dir.Length();
                if (len > 1e-5f)
                {
                    dir /= len;
                    yaw = MathF.Atan2(dir.X, dir.Z);
                    pitch = Math.Clamp(
                        MathF.Asin(Math.Clamp(dir.Y, -0.999f, 0.999f)),
                        -FreeFlyCameraState.MaxPitchRadians,
                        FreeFlyCameraState.MaxPitchRadians);
                }
                else
                {
                    yaw = NavigationCamera.YawRadians;
                    pitch = NavigationCamera.PitchRadians;
                }
                position = eye;
            }

            if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z)
                || !float.IsFinite(yaw) || !float.IsFinite(pitch))
            {
                position = default;
                yaw = 0f;
                pitch = 0f;
                return false;
            }

            return true;
        }

        internal bool TryRestoreScene3DCameraPose(System.Numerics.Vector3 position, float yaw, float pitch)
        {
            if (!isScene3DMode || isUnifiedAssetPreviewMode || activeSceneViewModel == null)
            {
                return false;
            }

            if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z)
                || !float.IsFinite(yaw) || !float.IsFinite(pitch))
            {
                return false;
            }

            float clampedPitch = Math.Clamp(pitch, -FreeFlyCameraState.MaxPitchRadians, FreeFlyCameraState.MaxPitchRadians);
            var navCam = NavigationCamera;
            navCam.Position = position;
            navCam.YawRadians = yaw;
            navCam.PitchRadians = clampedPitch;

            if (!activeSceneViewModel.IsFreeCameraEnabled)
            {
                Scene3DWalkController.SyncOrbitFromFreeCamera(
                    navCam,
                    MathF.Max(0.5f, NavigationOrbit.Distance),
                    out var orbitTarget,
                    out float orbitYaw,
                    out float orbitPitch,
                    out float orbitDist);
                NavigationOrbit.Target = orbitTarget;
                NavigationOrbit.Yaw = orbitYaw;
                NavigationOrbit.Pitch = orbitPitch;
                NavigationOrbit.Distance = orbitDist;
            }

            if (IsWalkModeActive)
            {
                EnsureWalkColliderIndexIfNeeded(activeSceneSnapshot, activeSceneViewModel, allowAsync: true, initialBubbleCenter: position);
                if (sceneColliderIndex != null)
                {
                    UpdateWalkVisualMeshBubbleIfNeeded(activeSceneSnapshot, activeSceneViewModel, centerOverride: position, allowAsync: true, allowAsyncInitialBuild: true);
                }
                var filter = GetActiveWalkColliderFilter();
                sceneWalkController.SyncFromFreeCamera(navCam, sceneColliderIndex, filter, snapToGroundIfWithinProbe: false);
                sceneWalkController.InvalidateGroundSupport();
                EnsureSceneFlyTimerRunning();
                sceneWalkController.ComputeCameraPose(sceneColliderIndex, filter, out var walkEye, out _, out _);
                activeSceneViewModel.UpdateCameraReadout(walkEye);
            }
            else
            {
                activeSceneViewModel.UpdateCameraReadout(position);
            }

            InvalidateSceneOcclusionCuller();
            RefreshScene3DShaderCameraNow();
            MarkSceneShaderDirty();
            RequestOpenGlFrameIfNeeded();
            SceneShaderLiveUpdateRequested?.Invoke();
            return true;
        }

        internal void ApplySelectedSceneCamera()
        {
            if (!isScene3DMode || activeSceneViewModel == null || isUnifiedAssetPreviewMode) return;
            if (activeSceneSnapshot != null) AlignInspectionCamera(activeSceneSnapshot, activeSceneViewModel);
            if (activeSceneSnapshot is { } snapshot && !ReferenceEquals(SelectedSceneCamera, scenePlanarCamera.Source))
                scenePlanarCamera.Frame(snapshot.FocusBoundsMin, snapshot.FocusBoundsMax, snapshot.BoundsMin, snapshot.BoundsMax, SceneAspect, SelectedSceneCamera);
            StopSceneFlyTimer();
            InvalidateSceneOcclusionCuller();
            lock (scene3DUploadLock) ClearPendingScene3DShaderFrameLocked();
            ComputeActiveScene3DMatrices(activeSceneViewModel, 1f, out _, out _, out var eye);
            activeSceneViewModel.UpdateCameraReadout(eye);
            RefreshScene3DShaderCameraNow();
            NotifySceneShaderOptionsChanged();
        }

        public void SyncScene3DSettingsFromViewModel()
        {
            if (!isScene3DMode || activeSceneViewModel == null) return;
            var vm = activeSceneViewModel;
            NavigationCamera.MoveSpeed = (float)vm.CameraMoveSpeed;
            int modeIndex = Math.Clamp(vm.SelectedDisplayModeIndex, 0, (int)Scene3DDisplayMode.ShadingHeatmap);
            lastSyncedVmDisplayModeIndex = modeIndex;
            _scene3DDisplayMode = (Scene3DDisplayMode)modeIndex;
            lastSyncedVmUseSceneLights = vm.UseSceneLights;
            _scene3DUseSceneLights = vm.UseSceneLights;

            // Sync Mesh Debug Inspection Mode (0 cost when None)
            var nextDebugMode = vm.MeshDebugMode;
            if (_scene3DMeshDebugMode != nextDebugMode)
            {
                _scene3DMeshDebugMode = nextDebugMode;
                pendingReleaseMeshDebugVbos = true;
            }

            // Sync Walk Mode transitions & config (preserves Free Cam 100% when OFF)
            SyncWalkModeStateFromViewModel(vm);

            // Sync Spatial Overlays (0 bytes / 0 draws when all OFF)
            SyncSpatialOverlayStateFromViewModel(vm);

            ComputeActiveScene3DMatrices(vm, SceneAspect, out _, out _, out var eye);
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
                activeSceneSnapshot?.SceneLights,
                _scene3DUseSceneLights,
                activeSceneSnapshot?.Environment, eye);
            vm.UpdateLightingSummary(lighting.SummaryText);
            if (!vm.IsShaderViewEnabled || !IsSceneShaderCompositeAllowedForCurrentModes(_scene3DDisplayMode))
            {
                EnsureDeferredGlMeshesWhenCpuOccludersNeeded();
                RequestDeferredGlFallbackSyncIfNeeded();
            }
            else
            {
                ReleaseCpuOccludersIfShaderGpuHiZActive();
            }
            RefreshScene3DShaderCameraNow();
            MarkSceneShaderDirty();
            RequestOpenGlFrameIfNeeded();
        }

        internal void ClearScene3DMode()
        {
            ClearNativeMeshPresentation();
            NativeScenePresentationActive = false;
            ReleaseWalkMouseLookLock(pauseHover: false);
            StopSceneFlyTimer();
            DisableTransformGizmo();
            isScene3DMode = false;
            isScene3DStreamingLoad = false;
            isUnifiedAssetPreviewMode = false;
            ClearHiddenTabSuspensionForIncomingLoad();
            ResetDeferredGlFallbackSyncStateLocked(acquireLock: true);
            scene3DSelectedItemIndex = -1;
            scene3DPointerDownLeft = false;
            isSceneCameraPointerDragging = false;
            ResetSceneCameraMoveTimestamp();
            ResetScene3DShaderCameraTracking();
            InvalidateSceneOcclusionCuller();
            activeSceneSnapshot?.ReleaseRetainedUnityAssets();
            activeSceneSnapshot?.ReleasePreparedMeshGeometries();
            ReleaseWalkAndOverlayCpuResources();
            _scene3DMeshDebugMode = Scene3DMeshDebugMode.None;
            pendingReleaseOverlayGlBuffers = true;
            pendingReleaseWalkAvatarGlBuffers = true;
            pendingReleaseMeshDebugVbos = true;
            activeSceneSnapshot = null;
            activeSceneViewModel = null;
            ++scene3DLoadCounter;
            lock (scene3DUploadLock)
            {
                pendingScene3DCpuMeshes = null;
                hasPendingScene3DUpload = false;
                pendingScene3DMeshUploads.Clear();
                System.Threading.Interlocked.Exchange(ref pendingScene3DMeshUploadBytes, 0);
                hasPendingScene3DMeshBatches = false;
                pendingResetSceneMeshes = false;
                pendingResetSceneTextures = false;
                pendingScene3DTextureUploads.Clear();
                activeSceneLiveMaterialOverride = null;
                ResetSessionOverridesLocked();
                ClearPendingScene3DShaderFrameLocked();
                pendingLiveOverrideGpuSync = false;
                pendingCleanupScene3DGpuResources = true;
            }

            MarkSceneShaderDirty();
            lock (scene3DUploadLock)
            {
                sceneOccluderMeshes = null;
                sceneOccluderLoadId = -1;
                sceneShaderGpuHiZActive = false;
            }
            sceneOccludedIndicesScratch.Clear();
            sceneFrustumVisibleScratch.Clear();
            sceneFrustumEvalCache.ClearAndTrim();
            sceneOverrideMatchesScratch.Clear();
            sceneOverrideBitsetScratch = Array.Empty<ulong>();
            sceneActiveLodMasksScratch = Array.Empty<uint>();
            sceneShaderActiveLodMasksScratch = Array.Empty<uint>();
            lastReportedLodCulled = -1;
            ClearSceneShaderViewCaches();
            sceneOpaqueCullableBuckets.Clear();
            sceneOpaqueDoubleSidedBuckets.Clear();
            sceneOverlayBuckets.Clear();
            sceneOpaqueCullableSpansScratch.Clear();
            sceneOpaqueDoubleSidedSpansScratch.Clear();
            sceneOverlaySpansScratch.Clear();
            sceneInstanceScratch = Array.Empty<float>();
            RequestOpenGlFrameIfNeeded();
        }

        private void InvalidateSceneOcclusionCuller()
        {
            PublishSceneOcclusionVisibilitySnapshot(null);
        }

        private void TryCleanupPendingScene3DGpuResources()
        {
            TryReleasePendingSceneShaderTextures();

            bool shouldCleanup = false;
            lock (scene3DUploadLock)
            {
                if (pendingCleanupScene3DGpuResources && !IsUnifiedSceneRendererActive)
                {
                    pendingCleanupScene3DGpuResources = false;
                    shouldCleanup = true;
                }
            }

            if (shouldCleanup)
            {
                CleanupScene3DGpuResources();
            }
        }

        private void ResetDeferredGlFallbackSyncStateLocked(bool acquireLock)
        {
            if (acquireLock)
            {
                lock (scene3DUploadLock)
                {
                    ResetDeferredGlFallbackSyncStateLocked(acquireLock: false);
                }
                return;
            }

            scene3DGlMeshesDeferred = false;
            scene3DGlTexturesDeferred = false;
            scene3DGlMeshSyncInFlight = false;
            scene3DGlTextureSyncInFlight = false;
            scene3DGlMeshDeferredWhileSyncing = false;
            scene3DGlTextureDeferredWhileSyncing = false;
        }

        private Scene3DOccluderMesh?[] EnsureOccluderArrayCapacityLocked(int loadId, int minCapacity)
        {
            var current = sceneOccluderMeshes;
            if (sceneOccluderLoadId != loadId || current == null)
            {
                var fresh = new Scene3DOccluderMesh?[minCapacity];
                sceneOccluderLoadId = loadId;
                sceneOccluderMeshes = fresh;
                return fresh;
            }

            if (current.Length < minCapacity)
            {
                var resized = new Scene3DOccluderMesh?[minCapacity];
                Array.Copy(current, resized, current.Length);
                sceneOccluderMeshes = resized;
                return resized;
            }

            return current;
        }

        private void CleanupScene3DMeshResources(bool clearOccluders = true)
        {
            CleanupSceneShaderComposite();
            CleanupScene3DSessionMeshOverrides();
            CleanupSceneAnimationMeshes();
            if (sceneUniqueGpuMeshes != null)
            {
                for (int i = 0; i < sceneUniqueGpuMeshes.Length; i++)
                {
                    var m = sceneUniqueGpuMeshes[i];
                    if (m == null) continue;
                    if (m.Vao != 0) GL.DeleteVertexArray(m.Vao);
                    if (m.VertexVbo != 0) GL.DeleteBuffer(m.VertexVbo);
                    if (m.ElementEbo != 0) GL.DeleteBuffer(m.ElementEbo);
                    if (m.WireframeEbo != 0) GL.DeleteBuffer(m.WireframeEbo);
                    if (m.DebugAttrVbo != 0) GL.DeleteBuffer(m.DebugAttrVbo);
                }
                sceneUniqueGpuMeshes = null;
            }

            if (clearOccluders)
            {
                lock (scene3DUploadLock)
                {
                    sceneOccluderMeshes = null;
                    sceneOccluderLoadId = -1;
                }
            }

            if (sceneInstanceVbo != 0)
            {
                GL.DeleteBuffer(sceneInstanceVbo);
                sceneInstanceVbo = 0;
            }
            sceneInstanceVboCapacityInstances = 0;
        }

        private void CleanupScene3DLiveOverrideTextures()
        {
            DeleteTextureIfCreated(ref liveOverrideBaseTexId);
            DeleteTextureIfCreated(ref liveOverrideNormalTexId);
            DeleteTextureIfCreated(ref liveOverrideMaskTexId);
            DeleteTextureIfCreated(ref liveOverrideEmissionTexId);
            uploadedLiveBasePayload = null;
            uploadedLiveNormalPayload = null;
            uploadedLiveMaskPayload = null;
            uploadedLiveEmissionPayload = null;
            liveOverrideBaseHasAlpha = false;
            lock (scene3DUploadLock)
            {
                if (activeSceneLiveMaterialOverride != null)
                {
                    pendingLiveOverrideGpuSync = true;
                }
            }
        }

        private void CleanupScene3DTextureResources()
        {
            if (sceneGpuTextureIds != null)
            {
                for (int i = 0; i < sceneGpuTextureIds.Length; i++)
                {
                    if (sceneGpuTextureIds[i] != 0)
                    {
                        GL.DeleteTexture(sceneGpuTextureIds[i]);
                    }
                }
                sceneGpuTextureIds = null;
                sceneGpuTextureHasAlpha = null;
            }
            CleanupScene3DLiveOverrideTextures();
            CleanupScene3DSessionMaterialTextures();
            CleanupScene3DSessionTextureOverrides();
            uploadedSceneTextureLoadId = 0;
        }

        private void CleanupScene3DGpuResources()
        {
            CleanupScene3DMeshResources();
            CleanupScene3DTextureResources();
            CleanupScene3DLiveOverrideTextures();
            CleanupScene3DSessionMaterialTextures();
            if (sceneSelectionBoxVao != 0)
            {
                GL.DeleteVertexArray(sceneSelectionBoxVao);
                sceneSelectionBoxVao = 0;
            }
            if (sceneSelectionBoxVbo != 0)
            {
                GL.DeleteBuffer(sceneSelectionBoxVbo);
                sceneSelectionBoxVbo = 0;
            }
            DeleteProgramIfCreated(ref pgmScenePbrInstancedID);
            scenePbrShaderCompileAttempted = false;
            CancelAndDisposePendingVisualMeshBubbleBuild();
            CleanupSceneWalkAndOverlayGlResources();
            CleanupScene3DGizmoResources();
        }

        private void EnsureScene3DPbrShaderReady()
        {
            if (pgmScenePbrInstancedID != 0 || scenePbrShaderCompileAttempted)
            {
                return;
            }

            scenePbrShaderCompileAttempted = true;
            try
            {
                string glslVersion = isGles ? "#version 300 es" : "#version 330 core";
                string precision = isGles ? "precision mediump float;" : "";
                pgmScenePbrInstancedID = CreateShaderProgram(
                    glslVersion,
                    precision,
                    vsScenePbrInstancedSource,
                    fsScenePbrInstancedSource,
                    nameof(pgmScenePbrInstancedID));
                uniformViewMatrixScenePbr = GL.GetUniformLocation(pgmScenePbrInstancedID, "viewMatrix");
                uniformProjMatrixScenePbr = GL.GetUniformLocation(pgmScenePbrInstancedID, "projMatrix");
                uniformScenePbrCameraPos = GL.GetUniformLocation(pgmScenePbrInstancedID, "uCameraPos");
                uniformScenePbrBaseMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uBaseMap");
                uniformScenePbrNormalMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uNormalMap");
                uniformScenePbrMaskMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uMaskMap");
                uniformScenePbrEmissionMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uEmissionMap");
                uniformScenePbrHasTexture = GL.GetUniformLocation(pgmScenePbrInstancedID, "uHasTexture");
                uniformScenePbrAlphaTest = GL.GetUniformLocation(pgmScenePbrInstancedID, "uAlphaTest");
                uniformScenePbrHasNormalMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uHasNormalMap");
                uniformScenePbrNormalScale = GL.GetUniformLocation(pgmScenePbrInstancedID, "uNormalScale");
                uniformScenePbrHasMaskMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uHasMaskMap");
                uniformScenePbrMaskPackingKind = GL.GetUniformLocation(pgmScenePbrInstancedID, "uMaskPackingKind");
                uniformScenePbrHasEmissionMap = GL.GetUniformLocation(pgmScenePbrInstancedID, "uHasEmissionMap");
                uniformScenePbrIsDoubleSided = GL.GetUniformLocation(pgmScenePbrInstancedID, "uIsDoubleSided");
                uniformScenePbrIsToon = GL.GetUniformLocation(pgmScenePbrInstancedID, "uIsToon");
                uniformScenePbrDisplayMode = GL.GetUniformLocation(pgmScenePbrInstancedID, "uDisplayMode");
                uniformScenePbrMeshDebugMode = GL.GetUniformLocation(pgmScenePbrInstancedID, "uMeshDebugMode");
                uniformScenePbrShadingMode = GL.GetUniformLocation(pgmScenePbrInstancedID, "uShadingMode");
                uniformScenePbrKeyLightDir = GL.GetUniformLocation(pgmScenePbrInstancedID, "uKeyLightDir");
                uniformScenePbrKeyLightColor = GL.GetUniformLocation(pgmScenePbrInstancedID, "uKeyLightColor");
                uniformScenePbrFillLightDir = GL.GetUniformLocation(pgmScenePbrInstancedID, "uFillLightDir");
                uniformScenePbrFillLightColor = GL.GetUniformLocation(pgmScenePbrInstancedID, "uFillLightColor");
                uniformScenePbrAmbientColor = GL.GetUniformLocation(pgmScenePbrInstancedID, "uAmbientColor");
            }
            catch
            {
                pgmScenePbrInstancedID = 0;
            }
        }

        private void TryUploadPendingScene3DMeshes()
        {
            PreparedUniqueMeshCpu[]? cpuMeshes = null;
            List<PendingScene3DMeshUpload>? meshBatch = null;
            List<PendingScene3DTextureUpload>? texBatch = null;
            bool uploadFullMeshes = false;
            bool resetMeshes = false;
            bool resetTextures = false;
            int currentLoadId = scene3DLoadCounter;
            int expectedMeshSlots = activeSceneSnapshot?.UniqueMeshCount ?? 0;
            int expectedTextureSlots = activeSceneSnapshot?.UniqueTextureCount ?? 0;

            lock (scene3DUploadLock)
            {
                if (pendingResetSceneMeshes)
                {
                    resetMeshes = true;
                    pendingResetSceneMeshes = false;
                }

                if (pendingResetSceneTextures)
                {
                    resetTextures = true;
                    pendingResetSceneTextures = false;
                }

                if (hasPendingScene3DUpload)
                {
                    cpuMeshes = pendingScene3DCpuMeshes;
                    pendingScene3DCpuMeshes = null;
                    hasPendingScene3DUpload = false;
                    uploadFullMeshes = true;
                }

                if (pendingScene3DMeshUploads.Count > 0)
                {
                    meshBatch = new List<PendingScene3DMeshUpload>(pendingScene3DMeshUploads);
                    pendingScene3DMeshUploads.Clear();
                    System.Threading.Interlocked.Exchange(ref pendingScene3DMeshUploadBytes, 0);
                    hasPendingScene3DMeshBatches = false;
                }

                if (pendingScene3DTextureUploads.Count > 0)
                {
                    texBatch = new List<PendingScene3DTextureUpload>(pendingScene3DTextureUploads);
                    pendingScene3DTextureUploads.Clear();
                }
            }

            // Reset GPU textures ONLY once when switching to a brand-new scene snapshot —
            // NEVER wipe textures that already streamed in for the current snapshot while meshes were building!
            if (resetTextures && uploadedSceneTextureLoadId != currentLoadId)
            {
                CleanupScene3DTextureResources();
                uploadedSceneTextureLoadId = currentLoadId;
                if (expectedTextureSlots > 0)
                {
                    sceneGpuTextureIds = new int[expectedTextureSlots];
                    sceneGpuTextureHasAlpha = new bool[expectedTextureSlots];
                }
            }

            bool occludersUpdated = false;
            // Reset GPU mesh buffers ONLY once per scene snapshot when streaming meshes incrementally.
            // Preserve early deferred occluders already populated for currentLoadId under scene3DUploadLock.
            if (resetMeshes && uploadedSceneMeshLoadId != currentLoadId)
            {
                CleanupScene3DMeshResources(clearOccluders: false);
                uploadedSceneMeshLoadId = currentLoadId;
                EnsureSceneInstanceVboAllocated();
                if (expectedMeshSlots > 0)
                {
                    sceneUniqueGpuMeshes = new SceneUniqueGpuMesh[expectedMeshSlots];
                    lock (scene3DUploadLock)
                    {
                        EnsureOccluderArrayCapacityLocked(currentLoadId, expectedMeshSlots);
                    }
                }
                occludersUpdated = true;
            }

            if (uploadFullMeshes)
            {
                CleanupScene3DMeshResources(clearOccluders: true);
                uploadedSceneMeshLoadId = currentLoadId;
                if (cpuMeshes != null && cpuMeshes.Length > 0)
                {
                    EnsureSceneInstanceVboAllocated();
                    sceneUniqueGpuMeshes = new SceneUniqueGpuMesh[cpuMeshes.Length];
                    lock (scene3DUploadLock)
                    {
                        EnsureOccluderArrayCapacityLocked(currentLoadId, cpuMeshes.Length);
                    }
                    for (int i = 0; i < cpuMeshes.Length; i++)
                    {
                        var cpu = cpuMeshes[i];
                        if (cpu == null || cpu.InterleavedPosNormUv.Length == 0 || cpu.Indices.Length < 3)
                        {
                            continue;
                        }

                        UploadSingleSceneGpuMesh(currentLoadId, i, cpu.InterleavedPosNormUv, cpu.Indices, cpu.OccluderMesh);
                    }

                    GL.BindVertexArray(0);
                    GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
                }
                occludersUpdated = true;
            }

            if (meshBatch != null && meshBatch.Count > 0)
            {
                int maxIdx = expectedMeshSlots;
                for (int i = 0; i < meshBatch.Count; i++)
                {
                    if (meshBatch[i].LoadId == currentLoadId && meshBatch[i].MeshIndex + 1 > maxIdx)
                    {
                        maxIdx = meshBatch[i].MeshIndex + 1;
                    }
                }

                if (maxIdx > 0)
                {
                    EnsureSceneInstanceVboAllocated();
                    if (sceneUniqueGpuMeshes == null || sceneUniqueGpuMeshes.Length < maxIdx)
                    {
                        var oldMeshes = sceneUniqueGpuMeshes;
                        sceneUniqueGpuMeshes = new SceneUniqueGpuMesh[maxIdx];
                        if (oldMeshes != null) Array.Copy(oldMeshes, sceneUniqueGpuMeshes, oldMeshes.Length);
                    }
                    lock (scene3DUploadLock)
                    {
                        EnsureOccluderArrayCapacityLocked(currentLoadId, maxIdx);
                    }

                    for (int i = 0; i < meshBatch.Count; i++)
                    {
                        var item = meshBatch[i];
                        if (item.LoadId != currentLoadId || (uint)item.MeshIndex >= (uint)sceneUniqueGpuMeshes.Length)
                        {
                            continue;
                        }

                        var payload = item.Payload;
                        if (payload == null || !payload.IsValid)
                        {
                            continue;
                        }

                        UploadSingleSceneGpuMesh(currentLoadId, item.MeshIndex, payload.InterleavedPosNormUv, payload.Indices, payload.OccluderMesh);
                        occludersUpdated = true;
                    }

                    GL.BindVertexArray(0);
                    GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
                }
            }

            if (occludersUpdated)
            {
                System.Threading.Interlocked.Increment(ref sceneOccluderMeshVersion);
                InvalidateSceneOcclusionCuller();
                if (isScene3DMode)
                {
                    MarkSceneShaderDirty();
                }
            }

            if (texBatch != null && texBatch.Count > 0)
            {
                int maxIdx = expectedTextureSlots;
                for (int i = 0; i < texBatch.Count; i++)
                {
                    if (texBatch[i].LoadId == currentLoadId && texBatch[i].TextureIndex + 1 > maxIdx)
                    {
                        maxIdx = texBatch[i].TextureIndex + 1;
                    }
                }

                if (sceneGpuTextureIds == null || sceneGpuTextureIds.Length < maxIdx)
                {
                    var oldIds = sceneGpuTextureIds;
                    var oldAlpha = sceneGpuTextureHasAlpha;
                    sceneGpuTextureIds = new int[maxIdx];
                    sceneGpuTextureHasAlpha = new bool[maxIdx];
                    if (oldIds != null) Array.Copy(oldIds, sceneGpuTextureIds, oldIds.Length);
                    if (oldAlpha != null) Array.Copy(oldAlpha, sceneGpuTextureHasAlpha, oldAlpha.Length);
                }

                for (int i = 0; i < texBatch.Count; i++)
                {
                    var item = texBatch[i];
                    if (item.LoadId != currentLoadId || (uint)item.TextureIndex >= (uint)sceneGpuTextureIds.Length)
                    {
                        continue;
                    }

                    if (sceneGpuTextureIds[item.TextureIndex] != 0)
                    {
                        GL.DeleteTexture(sceneGpuTextureIds[item.TextureIndex]);
                    }

                    int texId = GL.GenTexture();
                    GL.BindTexture(TextureTarget.Texture2D, texId);
                    GL.TexImage2D(
                        TextureTarget.Texture2D,
                        0,
                        PixelInternalFormat.Rgba8,
                        item.Width,
                        item.Height,
                        0,
                        PixelFormat.Rgba,
                        PixelType.UnsignedByte,
                        item.Rgba);
                    GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.LinearMipmapLinear);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);

                    sceneGpuTextureIds[item.TextureIndex] = texId;
                    sceneGpuTextureHasAlpha![item.TextureIndex] = item.PreserveAlpha && HasTransparentPixels(item.Rgba);
                }

                GL.BindTexture(TextureTarget.Texture2D, 0);
            }

            SyncLiveOverrideGpuTextures();
        }

        private void SyncLiveOverrideGpuTextures()
        {
            MaterialLivePreviewOverride? liveOverride;
            bool needsSync;
            lock (scene3DUploadLock)
            {
                needsSync = pendingLiveOverrideGpuSync;
                liveOverride = activeSceneLiveMaterialOverride;
                pendingLiveOverrideGpuSync = false;
            }

            if (!needsSync)
            {
                return;
            }

            if (liveOverride == null)
            {
                CleanupScene3DLiveOverrideTextures();
                return;
            }

            var desiredBase = liveOverride.BaseColorTextureMode == LiveTextureOverrideMode.Replace
                ? liveOverride.BaseColorTexture
                : null;
            var desiredNormal = liveOverride.NormalTextureMode == LiveTextureOverrideMode.Replace
                ? liveOverride.NormalTexture
                : null;
            var desiredMask = liveOverride.MaskTextureMode == LiveTextureOverrideMode.Replace
                ? liveOverride.MaskTexture
                : null;
            var desiredEmission = liveOverride.EmissionTextureMode == LiveTextureOverrideMode.Replace
                ? liveOverride.EmissionTexture
                : null;

            bool anyBound = false;
            anyBound |= SyncSingleLiveOverrideTexture(desiredBase, ref uploadedLiveBasePayload, ref liveOverrideBaseTexId);
            liveOverrideBaseHasAlpha = liveOverrideBaseTexId != 0 && uploadedLiveBasePayload is { HasAlpha: true };
            anyBound |= SyncSingleLiveOverrideTexture(desiredNormal, ref uploadedLiveNormalPayload, ref liveOverrideNormalTexId);
            anyBound |= SyncSingleLiveOverrideTexture(desiredMask, ref uploadedLiveMaskPayload, ref liveOverrideMaskTexId);
            anyBound |= SyncSingleLiveOverrideTexture(desiredEmission, ref uploadedLiveEmissionPayload, ref liveOverrideEmissionTexId);

            if (anyBound)
            {
                GL.BindTexture(TextureTarget.Texture2D, 0);
            }
        }

        private static bool SyncSingleLiveOverrideTexture(
            MaterialLiveTexturePayload? desired,
            ref MaterialLiveTexturePayload? uploaded,
            ref int glTexId)
        {
            if (ReferenceEquals(desired, uploaded))
            {
                return false;
            }

            DeleteTextureIfCreated(ref glTexId);
            uploaded = desired;
            if (desired == null || desired.RgbaBytes == null || desired.Width <= 0 || desired.Height <= 0)
            {
                uploaded = null;
                return false;
            }

            int expectedBytes = checked(desired.Width * desired.Height * 4);
            if (desired.RgbaBytes.Length < expectedBytes)
            {
                uploaded = null;
                return false;
            }

            glTexId = UploadLiveOverrideSceneTexture(desired);
            return glTexId != 0;
        }

        private static int UploadLiveOverrideSceneTexture(MaterialLiveTexturePayload payload)
        {
            int texId = GL.GenTexture();
            GL.BindTexture(TextureTarget.Texture2D, texId);
            GL.TexImage2D(
                TextureTarget.Texture2D,
                0,
                PixelInternalFormat.Rgba,
                payload.Width,
                payload.Height,
                0,
                PixelFormat.Rgba,
                PixelType.UnsignedByte,
                payload.RgbaBytes);
            GL.GenerateMipmap(GenerateMipmapTarget.Texture2D);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.LinearMipmapLinear);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);
            return texId;
        }

        private void EnsureSceneInstanceVboAllocated()
        {
            if (sceneInstanceVbo != 0)
            {
                return;
            }

            const int initialInstanceCapacity = 1024;
            GL.GenBuffers(1, out sceneInstanceVbo);
            GL.BindBuffer(BufferTarget.ArrayBuffer, sceneInstanceVbo);
            GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(initialInstanceCapacity * InstanceByteStride), IntPtr.Zero, BufferUsageHint.StreamDraw);
            sceneInstanceVboCapacityInstances = initialInstanceCapacity;
        }

        private void UploadSingleSceneGpuMesh(
            int loadId,
            int meshIndex,
            float[] interleavedPosNormUv,
            int[] indices,
            Scene3DOccluderMesh? occluderMesh)
        {
            var existing = sceneUniqueGpuMeshes![meshIndex];
            if (existing != null)
            {
                if (existing.Vao != 0) GL.DeleteVertexArray(existing.Vao);
                if (existing.VertexVbo != 0) GL.DeleteBuffer(existing.VertexVbo);
                if (existing.ElementEbo != 0) GL.DeleteBuffer(existing.ElementEbo);
                if (existing.WireframeEbo != 0) GL.DeleteBuffer(existing.WireframeEbo);
                if (existing.DebugAttrVbo != 0) GL.DeleteBuffer(existing.DebugAttrVbo);
            }

            lock (scene3DUploadLock)
            {
                var occluders = EnsureOccluderArrayCapacityLocked(loadId, meshIndex + 1);
                occluders[meshIndex] = occluderMesh;
            }
            sceneUniqueGpuMeshes[meshIndex] = CreateSceneGpuMesh(interleavedPosNormUv, indices);
        }

        private SceneUniqueGpuMesh CreateSceneGpuMesh(float[] interleavedPosNormUv, int[] indices)
        {
            int meshVao = GL.GenVertexArray();
            GL.BindVertexArray(meshVao);

            int vbo = GL.GenBuffer();
            GL.BindBuffer(BufferTarget.ArrayBuffer, vbo);
            GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(interleavedPosNormUv.Length * sizeof(float)), interleavedPosNormUv, BufferUsageHint.StaticDraw);
            GL.EnableVertexAttribArray(0);
            GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, SceneVertexByteStride, 0);
            GL.EnableVertexAttribArray(1);
            GL.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, SceneVertexByteStride, 3 * sizeof(float));
            GL.EnableVertexAttribArray(2);
            GL.VertexAttribPointer(2, 2, VertexAttribPointerType.Float, false, SceneVertexByteStride, 6 * sizeof(float));

            int ebo = GL.GenBuffer();
            GL.BindBuffer(BufferTarget.ElementArrayBuffer, ebo);
            GL.BufferData(BufferTarget.ElementArrayBuffer, (IntPtr)(indices.Length * sizeof(int)), indices, BufferUsageHint.StaticDraw);

            int wireframeEbo = 0;
            int wireframeIndexCount = 0;
            if (isGles && indices.Length >= 3)
            {
                var lineIndices = BuildTriangleEdgeLineIndices(indices);
                if (lineIndices.Length >= 2)
                {
                    wireframeEbo = GL.GenBuffer();
                    GL.BindBuffer(BufferTarget.ElementArrayBuffer, wireframeEbo);
                    GL.BufferData(BufferTarget.ElementArrayBuffer, (IntPtr)(lineIndices.Length * sizeof(int)), lineIndices, BufferUsageHint.StaticDraw);
                    wireframeIndexCount = lineIndices.Length;
                    GL.BindBuffer(BufferTarget.ElementArrayBuffer, ebo);
                }
            }

            // Enable per-instance attribute slots (4..11) on this VAO with divisor = 1
            GL.BindBuffer(BufferTarget.ArrayBuffer, sceneInstanceVbo);
            for (int col = 0; col < 4; col++)
            {
                int loc = 4 + col;
                GL.EnableVertexAttribArray(loc);
                GL.VertexAttribPointer(loc, 4, VertexAttribPointerType.Float, false, InstanceByteStride, col * 16);
                GL.VertexAttribDivisor(loc, 1);
            }
            GL.EnableVertexAttribArray(8);
            GL.VertexAttribPointer(8, 4, VertexAttribPointerType.Float, false, InstanceByteStride, 64);
            GL.VertexAttribDivisor(8, 1);
            GL.EnableVertexAttribArray(9);
            GL.VertexAttribPointer(9, 4, VertexAttribPointerType.Float, false, InstanceByteStride, 80);
            GL.VertexAttribDivisor(9, 1);
            GL.EnableVertexAttribArray(10);
            GL.VertexAttribPointer(10, 4, VertexAttribPointerType.Float, false, InstanceByteStride, 96);
            GL.VertexAttribDivisor(10, 1);
            GL.EnableVertexAttribArray(11);
            GL.VertexAttribPointer(11, 4, VertexAttribPointerType.Float, false, InstanceByteStride, 112);
            GL.VertexAttribDivisor(11, 1);

            return new SceneUniqueGpuMesh
            {
                Vao = meshVao,
                VertexVbo = vbo,
                ElementEbo = ebo,
                VertexCount = interleavedPosNormUv.Length / SceneVertexFloatStride,
                IndexCount = indices.Length,
                WireframeEbo = wireframeEbo,
                WireframeIndexCount = wireframeIndexCount
            };
        }

        private void RenderFullScene3DInstancedPass()
        {
            SyncSessionTextureGpuOverrides();
            SyncSessionMeshGpuOverrides();
            SyncSceneAnimationMeshGpu();
            var gpuMeshes = ApplySceneAnimationMeshes(ApplySessionMeshOverrides(sceneUniqueGpuMeshes), out var animatedItemMeshIndices);
            var snapshot = activeSceneSnapshot;
            var vm = activeSceneViewModel;
            bool isUnifiedSingle = isUnifiedAssetPreviewMode && !isScene3DMode;
            if (isUnifiedSingle && !showMesh)
            {
                return;
            }

            if (snapshot == null || (!isUnifiedSingle && vm == null))
            {
                return;
            }

            float width = (float)Math.Max(1.0, Bounds.Width);
            float height = (float)Math.Max(1.0, Bounds.Height);
            float aspect = width / height;

            System.Numerics.Matrix4x4 sysView;
            System.Numerics.Matrix4x4 sysProj;
            System.Numerics.Vector3 activeCamPos;
            if (isUnifiedSingle)
            {
                ComputeUnifiedOrbitMatrices(aspect, out sysView, out sysProj, out activeCamPos);
            }
            else
            {
                ComputeActiveScene3DMatrices(vm!, aspect, out sysView, out sysProj, out activeCamPos);
            }

            var sysViewProj = sysView * sysProj;
            ViewFrustum? frustum = (!isUnifiedSingle && vm!.EnableFrustumCulling)
                ? ViewFrustum.FromViewProjection(sysViewProj)
                : null;
            Scene3DShaderFrame? sceneShaderFrame = null;
            bool unifiedPresented = false;
            bool waitingForShaderFrame = false;
            if (!isUnifiedSingle)
            {
                if (pendingReleaseMeshDebugVbos)
                {
                    pendingReleaseMeshDebugVbos = false;
                    ReleaseSceneMeshDebugAttributeVbos();
                }
                if (pendingReleaseOverlayGlBuffers && (vm == null || !vm.HasActiveSpatialOverlays))
                {
                    pendingReleaseOverlayGlBuffers = false;
                    ReleaseSceneOverlayLineGlBuffers();
                }
                if (pendingReleaseWalkAvatarGlBuffers && !IsWalkModeActive)
                {
                    pendingReleaseWalkAvatarGlBuffers = false;
                    pendingReleaseWalkCharacterGlOnly = false;
                    ReleaseSceneWalkAvatarGlBuffers();
                }
                else if (pendingReleaseWalkCharacterGlOnly)
                {
                    pendingReleaseWalkCharacterGlOnly = false;
                    ReleaseSceneWalkCharacterGlOnly();
                }

                var activeDisplayMode = ResolveCurrentScene3DDisplayMode();
                _ = ResolveCurrentScene3DUseSceneLights(vm);
                GetEffectiveScene3DClipPlanes(out float activeNearPlane, out float activeFarPlane);
                bool shaderCompositeAllowed = IsSceneShaderCompositeAllowedForCurrentModes(activeDisplayMode);
                if (shaderCompositeAllowed)
                {
                    sceneShaderFrame = CompositeScene3DShaderFrame(sysView, sysProj, activeCamPos, activeNearPlane, activeFarPlane, out unifiedPresented);
                    waitingForShaderFrame = ShouldWaitForSceneShaderFrame(vm!, unifiedPresented);
                }
                else
                {
                    // Diagnostic modes (Wireframe / Albedo / Normals / Shading Heatmap / UVs / Tangents / Bone Weights)
                    // render 100% via OpenGL without compositing or hiding real-shader items, while keeping camera state fresh.
                    UpdateScene3DShaderCameraSnapshot(sysView, sysProj, activeCamPos, activeNearPlane, activeFarPlane);
                    TryReleasePendingSceneShaderTextures();
                }

                if ((!vm!.IsShaderViewEnabled || !shaderCompositeAllowed)
                    && (scene3DGlMeshesDeferred || scene3DGlTexturesDeferred))
                {
                    Dispatcher.UIThread.Post(RequestDeferredGlFallbackSyncIfNeeded, DispatcherPriority.Background);
                }
            }

            bool inspectionShading = !waitingForShaderFrame && !unifiedPresented;
            if (inspectionShading)
                EnsureScene3DPbrShaderReady();
            bool usePbrShader = inspectionShading && pgmScenePbrInstancedID != 0;
            int activeProgram = usePbrShader ? pgmScenePbrInstancedID : pgmSceneInstancedID;
            bool hasGlDrawResources = gpuMeshes != null && activeProgram != 0 && sceneInstanceVbo != 0;
            if (!unifiedPresented && !hasGlDrawResources)
            {
                return;
            }

            var sceneShaderHandled = unifiedPresented ? null : sceneShaderFrame?.RenderedItemIndices;

            foreach (var list in sceneOpaqueCullableBuckets.Values) list.Clear();
            foreach (var list in sceneOpaqueDoubleSidedBuckets.Values) list.Clear();
            foreach (var list in sceneOverlayBuckets.Values) list.Clear();
            sceneFrustumVisibleScratch.Clear();

            var filters = isUnifiedSingle ? null : vm!.CreateFilterOptions();
            var items = snapshot.Items;
            int meshCount = gpuMeshes?.Length ?? 0;
            var gpuTextures = sceneGpuTextureIds;
            var gpuTexAlpha = sceneGpuTextureHasAlpha;
            ApplySessionTextureOverrides(ref gpuTextures, ref gpuTexAlpha);
            var singleAssetTints = isUnifiedSingle ? materialTintOverrides : null;
            bool enableSceneTextures = !isUnifiedSingle || useTextures;
            int visibleOpaque = 0;
            int visibleOverlay = 0;
            int visibleUnified = 0;
            int culledFrustum = 0;
            int culledOcclusion = 0;
            int culledFilter = 0;
            int culledLod = 0;

            SyncSessionMaterialGpuTextures();
            MaterialLivePreviewOverride? liveOverride;
            Scene3DLiveTransformOverride[] transformOverrides;
            lock (scene3DUploadLock)
            {
                liveOverride = activeSceneLiveMaterialOverride;
                transformOverrides = EffectiveSceneTransformOverridesLocked();
            }
            var sessionSlots = sessionMaterialSlotsFrame;

            var accelerator = Scene3DCullingAccelerator.GetOrCreate(snapshot);

            bool deferredGlForShaderView = ShouldDeferOpenGlStreamingUploads();
            bool unifiedOverlayOnly = unifiedPresented
                && !isUnifiedSingle
                && (filters == null || !filters.ShowColliders || deferredGlForShaderView || accelerator.ColliderSlots.Length == 0);
            if (unifiedOverlayOnly
                && lastUnifiedOverlayOnlyValid
                && ReferenceEquals(lastUnifiedOverlayOnlySnapshot, snapshot)
                && sysViewProj == lastUnifiedOverlayOnlyViewProj)
            {
                var fastGlView = ToOpenTkMatrix(sysView);
                var fastGlProj = ToOpenTkMatrix(sysProj);
                if (vm != null && ResolveEffectiveSpatialOverlayFlags(vm) != Scene3DSpatialOverlayFlags.None)
                {
                    RenderScene3DSpatialOverlays(snapshot, vm, ref fastGlView, ref fastGlProj);
                }
                if (IsWalkModeActive && sceneWalkController.IsThirdPerson)
                {
                    RenderScene3DWalkAvatar(ref fastGlView, ref fastGlProj, activeCamPos, sceneShaderFrame, unifiedPresented);
                }
                if ((uint)scene3DSelectedItemIndex < (uint)items.Count)
                {
                    var selectedItem = items[scene3DSelectedItemIndex];
                    RenderSelectedScene3DHighlight(selectedItem, snapshot, transformOverrides.Length > 0 ? FindTransformOverrideForItem(selectedItem, transformOverrides) : null, ref fastGlView, ref fastGlProj);
                }
                if (IsTransformGizmoActive)
                {
                    RenderScene3DTransformGizmo(ref fastGlView, ref fastGlProj, activeCamPos);
                }
                GL.Disable(EnableCap.CullFace);
                GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
                return;
            }

            if (unifiedOverlayOnly)
            {
                lastUnifiedOverlayOnlySnapshot = snapshot;
                lastUnifiedOverlayOnlyViewProj = sysViewProj;
                lastUnifiedOverlayOnlyValid = true;
            }
            else
            {
                lastUnifiedOverlayOnlyValid = false;
            }
            var activeLodMasks = EvaluateSceneActiveLodMasks(
                accelerator,
                in sysProj,
                activeCamPos,
                filters == null || filters.EnableLodGroups,
                ref sceneActiveLodMasksScratch);
            bool hasLodMasks = !activeLodMasks.IsEmpty;
            bool includeInactive = filters == null || filters.ShowInactiveObjects;
            int scanCount = includeInactive ? accelerator.TotalCount : accelerator.ActiveCount;
            bool useFrustum = frustum.HasValue;
            if (useFrustum)
            {
                accelerator.EvaluateFrustumIntoCache(in sysViewProj, frustum!.Value, includeInactive, sceneFrustumEvalCache);
            }

            bool hasTransformOverrides = transformOverrides.Length > 0;
            if (hasTransformOverrides)
            {
                accelerator.ResolveOverriddenSlots(transformOverrides, sceneOverrideMatchesScratch, ref sceneOverrideBitsetScratch);
            }
            else
            {
                sceneOverrideMatchesScratch.Clear();
            }

            bool hasOutOfRangeLayers = false;
            ulong visibleLayerMask = filters != null
                ? Scene3DCullingAccelerator.BuildVisibleLayerMask(filters.VisibleLayers, out hasOutOfRangeLayers)
                : ulong.MaxValue;

            var origIndexSpan = accelerator.OriginalItemIndices;
            var meshIndexSpan = accelerator.MeshIndices;
            var flagsSpan = accelerator.PackedFlagsAndLayers;

            // Account for filtered inactive items in O(1)/O(UniqueMeshCount) without scanning [ActiveCount..TotalCount).
            if (!includeInactive && filters != null && accelerator.InactiveCount > 0)
            {
                if (waitingForShaderFrame)
                {
                    if (gpuMeshes != null && accelerator.InactiveColliderTotalCount > 0)
                    {
                        var colliderSlots = accelerator.ColliderSlots;
                        for (int ci = 0; ci < colliderSlots.Length; ci++)
                        {
                            int cSlot = colliderSlots[ci];
                            if (cSlot < accelerator.ActiveCount) continue;
                            int cMeshIdx = meshIndexSpan[cSlot];
                            if ((uint)cMeshIdx < (uint)meshCount && gpuMeshes[cMeshIdx] != null)
                            {
                                culledFilter++;
                            }
                        }
                    }
                }
                else if (unifiedPresented)
                {
                    culledFilter += accelerator.InactiveRendererTotalCount;
                    if (gpuMeshes != null && accelerator.InactiveColliderTotalCount > 0)
                    {
                        var colliderSlots = accelerator.ColliderSlots;
                        for (int ci = 0; ci < colliderSlots.Length; ci++)
                        {
                            int cSlot = colliderSlots[ci];
                            if (cSlot < accelerator.ActiveCount) continue;
                            int cMeshIdx = meshIndexSpan[cSlot];
                            if ((uint)cMeshIdx < (uint)meshCount && gpuMeshes[cMeshIdx] != null)
                            {
                                culledFilter++;
                            }
                        }
                    }
                }
                else if (gpuMeshes != null && meshCount > 0)
                {
                    var inactiveByMesh = accelerator.InactiveCountByMesh;
                    int meshLimit = Math.Min(inactiveByMesh.Length, meshCount);
                    for (int m = 0; m < meshLimit; m++)
                    {
                        int c = inactiveByMesh[m];
                        if (c > 0 && gpuMeshes[m] != null)
                        {
                            culledFilter += c;
                        }
                    }
                }
            }

            if (waitingForShaderFrame)
            {
                // While waiting for the first shader frame, only colliders are eligible.
                var colliderSlots = accelerator.ColliderSlots;
                for (int ci = 0; ci < colliderSlots.Length; ci++)
                {
                    int slot = colliderSlots[ci];
                    if (slot >= scanCount) continue;
                    if (hasTransformOverrides && ((sceneOverrideBitsetScratch[slot >> 6] >> (slot & 63)) & 1UL) != 0)
                    {
                        continue;
                    }

                    int meshIdx = meshIndexSpan[slot];
                    if (gpuMeshes == null || (uint)meshIdx >= (uint)meshCount || gpuMeshes[meshIdx] == null)
                    {
                        continue;
                    }

                    if (filters != null && !accelerator.PassesStaticFilter(slot, filters, visibleLayerMask, hasOutOfRangeLayers))
                    {
                        culledFilter++;
                        continue;
                    }

                    if (useFrustum && !sceneFrustumEvalCache.IsSlotInsideFrustum(slot))
                    {
                        culledFrustum++;
                        continue;
                    }

                    sceneFrustumVisibleScratch.Add(items[origIndexSpan[slot]]);
                }
            }
            else
            {
                for (int slot = 0; slot < scanCount; slot++)
                {
                    if (hasTransformOverrides && ((sceneOverrideBitsetScratch[slot >> 6] >> (slot & 63)) & 1UL) != 0)
                    {
                        continue;
                    }

                    uint flags = flagsSpan[slot];
                    bool isCollider = (flags & Scene3DCullingAccelerator.FlagIsCollider) != 0;
                    int meshIdx = meshIndexSpan[slot];
                    bool hasGlMesh = gpuMeshes != null && (uint)meshIdx < (uint)meshCount && gpuMeshes[meshIdx] != null;
                    if (!hasGlMesh && !(unifiedPresented && !isCollider))
                    {
                        continue;
                    }

                    if (filters != null && !accelerator.PassesStaticFilter(slot, filters, visibleLayerMask, hasOutOfRangeLayers))
                    {
                        culledFilter++;
                        continue;
                    }

                    if (hasLodMasks && !accelerator.PassesLodMask(slot, activeLodMasks))
                    {
                        culledLod++;
                        continue;
                    }

                    if (useFrustum && !sceneFrustumEvalCache.IsSlotInsideFrustum(slot))
                    {
                        culledFrustum++;
                        continue;
                    }

                    sceneFrustumVisibleScratch.Add(items[origIndexSpan[slot]]);
                }
            }

            if (sceneOverrideMatchesScratch.Count > 0)
            {
                for (int m = 0; m < sceneOverrideMatchesScratch.Count; m++)
                {
                    var (slot, transformOverride) = sceneOverrideMatchesScratch[m];
                    var item = items[origIndexSpan[slot]];
                    if (waitingForShaderFrame && !item.IsCollider)
                    {
                        continue;
                    }

                    int meshIdx = item.MeshIndex;
                    bool hasGlMesh = gpuMeshes != null && (uint)meshIdx < (uint)meshCount && gpuMeshes[meshIdx] != null;
                    if (!hasGlMesh && !(unifiedPresented && !item.IsCollider))
                    {
                        continue;
                    }

                    if (!includeInactive && filters != null && slot >= accelerator.ActiveCount)
                    {
                        culledFilter--;
                    }

                    ComputeEffectiveWorldBounds(item, snapshot, transformOverride, out _, out var effectiveMin, out var effectiveMax, out bool effectiveIsActive);
                    if (filters != null && !PassesFilterWithOverride(item, filters, effectiveIsActive))
                    {
                        culledFilter++;
                        continue;
                    }

                    if (hasLodMasks && !accelerator.PassesLodMask(slot, activeLodMasks))
                    {
                        culledLod++;
                        continue;
                    }

                    if (frustum.HasValue && !frustum.Value.IntersectsAabb(effectiveMin, effectiveMax))
                    {
                        culledFrustum++;
                        continue;
                    }

                    sceneFrustumVisibleScratch.Add(item);
                }

                Scene3DCullingAccelerator.ClearOverrideBitset(sceneOverrideMatchesScratch, sceneOverrideBitsetScratch);
            }

            bool runOcclusion = ShouldRunCpuOcclusionCulling(
                isUnifiedSingle,
                vm?.IsShaderViewEnabled == true,
                ResolveCurrentScene3DDisplayMode(),
                vm?.EnableOcclusionCulling == true)
                && sceneFrustumVisibleScratch.Count > 0;
            if (runOcclusion)
            {
                int currentMeshVersion = System.Threading.Volatile.Read(ref sceneOccluderMeshVersion);
                GetEffectiveScene3DClipPlanes(out float occlusionNear, out _);
                sceneOcclusionCuller.BeginFrame(sysViewProj, activeCamPos, occlusionNear, width, height);
                var occludersSnapshot = sceneOccluderMeshes;
                if (occludersSnapshot != null)
                {
                    sceneOcclusionCuller.RasterizeOccluders(sceneFrustumVisibleScratch, occludersSnapshot, gpuTexAlpha,
                        drawnItems: unifiedPresented ? sceneShaderFrame!.RenderedItemIndices : null);
                }

                sceneOccludedIndicesScratch.Clear();
                int write = 0;
                for (int i = 0; i < sceneFrustumVisibleScratch.Count; i++)
                {
                    var item = sceneFrustumVisibleScratch[i];
                    bool isShaderHandled = sceneShaderHandled != null && sceneShaderHandled.Contains(item.Index);
                    var transformOverride = transformOverrides.Length > 0 ? FindTransformOverrideForItem(item, transformOverrides) : null;
                    bool hasTransformOverride = transformOverride != null;
                    int effectiveMeshIdx = animatedItemMeshIndices != null && animatedItemMeshIndices.TryGetValue(item.Index, out int animMeshIdx)
                        ? animMeshIdx
                        : item.MeshIndex;
                    bool hasAnimatedMesh = effectiveMeshIdx != item.MeshIndex;
                    if (!hasTransformOverride && !hasAnimatedMesh && sceneOcclusionCuller.IsOccluded(item, enableSmallFeatureCulling: true))
                    {
                        sceneOccludedIndicesScratch.Add(item.Index);
                        if (!isShaderHandled)
                        {
                            culledOcclusion++;
                        }
                        continue;
                    }

                    if (unifiedPresented)
                    {
                        if (item.IsCollider && filters is { ShowColliders: true })
                        {
                            sceneFrustumVisibleScratch[write++] = item;
                        }
                        else
                        {
                            visibleUnified++;
                        }
                        continue;
                    }

                    if (isShaderHandled)
                    {
                        continue;
                    }

                    sceneFrustumVisibleScratch[write++] = item;
                }

                sceneFrustumVisibleScratch.RemoveRange(write, sceneFrustumVisibleScratch.Count - write);

                PublishSceneOcclusionVisibilitySnapshot(SceneOcclusionVisibilitySnapshot.Create(
                    snapshot,
                    sysViewProj,
                    width,
                    height,
                    currentMeshVersion,
                    sceneOccludedIndicesScratch));
            }
            else
            {
                if (!isUnifiedSingle && System.Threading.Volatile.Read(ref latestSceneOcclusionSnapshot) != null)
                {
                    InvalidateSceneOcclusionCuller();
                }

                if (unifiedPresented && sceneFrustumVisibleScratch.Count > 0)
                {
                    int write = 0;
                    for (int i = 0; i < sceneFrustumVisibleScratch.Count; i++)
                    {
                        var item = sceneFrustumVisibleScratch[i];
                        if (item.IsCollider && filters is { ShowColliders: true })
                        {
                            sceneFrustumVisibleScratch[write++] = item;
                        }
                        else
                        {
                            visibleUnified++;
                        }
                    }

                    sceneFrustumVisibleScratch.RemoveRange(write, sceneFrustumVisibleScratch.Count - write);
                }
                else if (sceneShaderHandled != null && sceneFrustumVisibleScratch.Count > 0)
                {
                    int write = 0;
                    for (int i = 0; i < sceneFrustumVisibleScratch.Count; i++)
                    {
                        var item = sceneFrustumVisibleScratch[i];
                        if (!sceneShaderHandled.Contains(item.Index))
                        {
                            sceneFrustumVisibleScratch[write++] = item;
                        }
                    }

                    sceneFrustumVisibleScratch.RemoveRange(write, sceneFrustumVisibleScratch.Count - write);
                }
            }

            static int ResolveUploadedTexIndex(int[]? textures, int idx)
                => (textures != null && (uint)idx < (uint)textures.Length && textures[idx] != 0) ? idx : -1;

            static int ResolveLiveChannelTexIndex(LiveTextureOverrideMode mode, int sentinel, int liveGlTexId, int fallbackOriginalIdx)
                => mode switch
                {
                    LiveTextureOverrideMode.Clear => -1,
                    LiveTextureOverrideMode.Replace => liveGlTexId != 0 ? sentinel : fallbackOriginalIdx,
                    _ => fallbackOriginalIdx
                };

            for (int i = 0; i < sceneFrustumVisibleScratch.Count; i++)
            {
                var item = sceneFrustumVisibleScratch[i];
                var transformOverride = transformOverrides.Length > 0 ? FindTransformOverrideForItem(item, transformOverrides) : null;
                bool hasTransformOverride = transformOverride != null;
                int effectiveMeshIdx = animatedItemMeshIndices != null && animatedItemMeshIndices.TryGetValue(item.Index, out int animMeshIdx)
                    ? animMeshIdx
                    : item.MeshIndex;
                if (gpuMeshes == null || (uint)effectiveMeshIdx >= (uint)meshCount || gpuMeshes[effectiveMeshIdx] == null)
                {
                    continue;
                }

                var effectiveWorldMatrix = hasTransformOverride ? transformOverride!.WorldMatrix : item.WorldMatrix;
                bool effectiveIsActive = hasTransformOverride ? transformOverride!.IsActive : item.IsActive;

                var itemOverride = ResolveItemMaterialOverride(item, liveOverride, sessionSlots, out int sessionSlotIndex);
                bool isLiveOverridden = itemOverride != null;
                int baseSentinel = LiveOverrideBaseTexSentinel;
                int normalSentinel = LiveOverrideNormalTexSentinel;
                int maskSentinel = LiveOverrideMaskTexSentinel;
                int emissionSentinel = LiveOverrideEmissionTexSentinel;
                int overrideBaseTexId = liveOverrideBaseTexId;
                int overrideNormalTexId = liveOverrideNormalTexId;
                int overrideMaskTexId = liveOverrideMaskTexId;
                int overrideEmissionTexId = liveOverrideEmissionTexId;
                if (sessionSlotIndex >= 0)
                {
                    var slot = sessionSlots[sessionSlotIndex];
                    baseSentinel = EncodeSessionSentinel(sessionSlotIndex, SessionChannelBase);
                    normalSentinel = EncodeSessionSentinel(sessionSlotIndex, SessionChannelNormal);
                    maskSentinel = EncodeSessionSentinel(sessionSlotIndex, SessionChannelMask);
                    emissionSentinel = EncodeSessionSentinel(sessionSlotIndex, SessionChannelEmission);
                    overrideBaseTexId = slot.BaseTexId;
                    overrideNormalTexId = slot.NormalTexId;
                    overrideMaskTexId = slot.MaskTexId;
                    overrideEmissionTexId = slot.EmissionTexId;
                }

                int origTexIdx = ResolveUploadedTexIndex(gpuTextures, item.TextureIndex);
                int origNormalIdx = usePbrShader ? ResolveUploadedTexIndex(gpuTextures, item.NormalTextureIndex) : -1;
                int origMaskIdx = usePbrShader ? ResolveUploadedTexIndex(gpuTextures, item.MaskTextureIndex) : -1;
                int origEmissionIdx = usePbrShader ? ResolveUploadedTexIndex(gpuTextures, item.EmissionTextureIndex) : -1;

                int effectiveTexIdx = isLiveOverridden
                    ? ResolveLiveChannelTexIndex(itemOverride!.BaseColorTextureMode, baseSentinel, overrideBaseTexId, origTexIdx)
                    : origTexIdx;
                int effectiveNormalIdx = (usePbrShader && isLiveOverridden)
                    ? ResolveLiveChannelTexIndex(itemOverride!.NormalTextureMode, normalSentinel, overrideNormalTexId, origNormalIdx)
                    : origNormalIdx;
                int effectiveMaskIdx = (usePbrShader && isLiveOverridden)
                    ? ResolveLiveChannelTexIndex(itemOverride!.MaskTextureMode, maskSentinel, overrideMaskTexId, origMaskIdx)
                    : origMaskIdx;
                int effectiveEmissionIdx = (usePbrShader && isLiveOverridden)
                    ? ResolveLiveChannelTexIndex(itemOverride!.EmissionTextureMode, emissionSentinel, overrideEmissionTexId, origEmissionIdx)
                    : origEmissionIdx;

                float effectiveNormalScale = isLiveOverridden ? itemOverride!.NormalScale : item.NormalScale;
                int normalScaleQuantized = effectiveNormalIdx != -1
                    ? Math.Clamp((int)MathF.Round(effectiveNormalScale * 100f), 0, 400)
                    : 100;

                int effectiveMaskPackingKind = 0;
                if (effectiveMaskIdx != -1)
                {
                    if (isLiveOverridden)
                    {
                        effectiveMaskPackingKind = itemOverride!.MaskPackingKind > 0
                            ? itemOverride.MaskPackingKind
                            : (itemOverride.MaskTextureMode == LiveTextureOverrideMode.Replace
                                ? (item.MaskPackingKind > 0 ? item.MaskPackingKind : 1)
                                : item.MaskPackingKind);
                    }
                    else
                    {
                        effectiveMaskPackingKind = item.MaskPackingKind;
                    }
                }

                int effectiveAlphaMode = isLiveOverridden ? itemOverride!.AlphaMode : item.AlphaMode;
                bool effectiveIsDoubleSided = isLiveOverridden ? itemOverride!.IsDoubleSided : item.IsDoubleSided;
                bool effectiveIsToon = isLiveOverridden ? itemOverride!.IsToon : item.IsToon;
                int effectiveShadingMode = isLiveOverridden ? (int)itemOverride!.ShadingMode : (int)item.ShadingMode;
                float effectiveTintW = isLiveOverridden ? itemOverride!.Tint.W : item.Tint.W;
                if (!isLiveOverridden && singleAssetTints != null && (uint)item.Index < (uint)singleAssetTints.Length)
                {
                    effectiveTintW *= singleAssetTints[item.Index].W;
                }

                var bucketKey = new SceneBatchKey(
                    MeshIndex: effectiveMeshIdx,
                    TexIndex: effectiveTexIdx,
                    NormalTexIndex: effectiveNormalIdx,
                    MaskTexIndex: effectiveMaskIdx,
                    MaskPackingKind: effectiveMaskPackingKind,
                    EmissionTexIndex: effectiveEmissionIdx,
                    AlphaMode: effectiveAlphaMode,
                    IsDoubleSided: effectiveIsDoubleSided,
                    IsToon: effectiveIsToon,
                    NormalScaleQuantized: normalScaleQuantized,
                    ShadingMode: effectiveShadingMode);

                bool texHasAlpha = enableSceneTextures
                    && (effectiveTexIdx == LiveOverrideBaseTexSentinel
                        ? liveOverrideBaseHasAlpha
                        : sessionSlotIndex >= 0 && effectiveTexIdx == baseSentinel
                        ? sessionSlots[sessionSlotIndex].BaseHasAlpha
                        : (effectiveTexIdx >= 0
                            && gpuTexAlpha != null
                            && effectiveTexIdx < gpuTexAlpha.Length
                            && gpuTexAlpha[effectiveTexIdx]));
                bool isOverlay = item.IsCollider || !effectiveIsActive || effectiveAlphaMode == 2 || effectiveTintW < 0.95f;

                Dictionary<SceneBatchKey, List<Scene3DRenderItem>> targetMap;
                if (isOverlay)
                {
                    targetMap = sceneOverlayBuckets;
                    visibleOverlay++;
                }
                else
                {
                    bool preserveAlpha = isLiveOverridden ? effectiveAlphaMode != 0 : item.PreserveAlpha;
                    // Keep backface culling enabled only for full multi-object Scene 3D navigation.
                    // Standalone Asset List Mesh/ModelGroup previews keep CullFace disabled (matching Blender
                    // solid view and the original mesh previewer) so open shells, mirrored prefab meshes, and
                    // custom Cull-Off VFX materials never render inside-out when previewed standalone.
                    bool canBackfaceCull = !isUnifiedSingle
                        && !effectiveIsDoubleSided
                        && effectiveAlphaMode == 0
                        && !preserveAlpha
                        && !texHasAlpha
                        && Scene3DOcclusionCuller.ComputeUpper3x3Determinant(effectiveWorldMatrix) >= 0f;
                    targetMap = canBackfaceCull ? sceneOpaqueCullableBuckets : sceneOpaqueDoubleSidedBuckets;
                    visibleOpaque++;
                }

                if (!targetMap.TryGetValue(bucketKey, out var bucket))
                {
                    bucket = new List<Scene3DRenderItem>(4);
                    targetMap[bucketKey] = bucket;
                }
                bucket.Add(item);
            }

            int visibleTotal = visibleOpaque + visibleOverlay;
            int telemetryVisible = unifiedPresented ? (visibleUnified + visibleOverlay) : visibleTotal;
            if (!isUnifiedSingle
                && vm != null
                && (telemetryVisible != lastReportedVisible
                    || culledFrustum != lastReportedFrustumCulled
                    || culledOcclusion != lastReportedOcclusionCulled
                    || culledFilter != lastReportedFilterCulled
                    || culledLod != lastReportedLodCulled))
            {
                lastReportedVisible = telemetryVisible;
                lastReportedFrustumCulled = culledFrustum;
                lastReportedOcclusionCulled = culledOcclusion;
                lastReportedFilterCulled = culledFilter;
                lastReportedLodCulled = culledLod;
                var camPosCopy = activeCamPos;
                var vmCopy = vm;
                Dispatcher.UIThread.Post(() =>
                {
                    vmCopy.UpdateTelemetry(telemetryVisible, culledFrustum, culledFilter, culledOcclusion, culledLod);
                    vmCopy.UpdateCameraReadout(camPosCopy);
                }, DispatcherPriority.Background);
            }

            if (visibleTotal == 0 && sceneShaderFrame == null)
            {
                return;
            }

            var glView = ToOpenTkMatrix(sysView);
            var glProj = ToOpenTkMatrix(sysProj);

            if (visibleTotal > 0 && hasGlDrawResources && gpuMeshes != null)
            {
            // Pack ALL visible instance matrices + tints + UV scale/offset into a single contiguous buffer -> 1 GPU upload!
            int requiredFloats = visibleTotal * InstanceFloatStride;
            if (sceneInstanceScratch.Length < requiredFloats)
            {
                sceneInstanceScratch = new float[Math.Max(requiredFloats, sceneInstanceScratch.Length * 2)];
            }

            int writeCursor = 0;
            PackBucketsToSpans(sceneOpaqueCullableBuckets, sceneOpaqueCullableSpansScratch, snapshot, activeCamPos, liveOverride, transformOverrides, sessionSlots, singleAssetTints, ref writeCursor);
            PackBucketsToSpans(sceneOpaqueDoubleSidedBuckets, sceneOpaqueDoubleSidedSpansScratch, snapshot, activeCamPos, liveOverride, transformOverrides, sessionSlots, singleAssetTints, ref writeCursor);
            PackBucketsToSpans(sceneOverlayBuckets, sceneOverlaySpansScratch, snapshot, activeCamPos, liveOverride, transformOverrides, sessionSlots, singleAssetTints, ref writeCursor);

            // Sort opaque spans front-to-back to maximize GPU Early-Z rejection, overlays back-to-front for blending
            if (sceneOpaqueCullableSpansScratch.Count > 1)
            {
                sceneOpaqueCullableSpansScratch.Sort(CompareSpanFrontToBack);
            }
            if (sceneOpaqueDoubleSidedSpansScratch.Count > 1)
            {
                sceneOpaqueDoubleSidedSpansScratch.Sort(CompareSpanFrontToBack);
            }
            if (sceneOverlaySpansScratch.Count > 1)
            {
                sceneOverlaySpansScratch.Sort(CompareSpanBackToFront);
            }

            // Reuse persistent VBO capacity with BufferSubData instead of reallocating BufferData every frame
            GL.BindBuffer(BufferTarget.ArrayBuffer, sceneInstanceVbo);
            if (writeCursor > sceneInstanceVboCapacityInstances)
            {
                int newCapacity = Math.Max(writeCursor, Math.Max(1024, sceneInstanceVboCapacityInstances * 2));
                sceneInstanceVboCapacityInstances = newCapacity;
                GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(newCapacity * InstanceByteStride), IntPtr.Zero, BufferUsageHint.StreamDraw);
            }
            GL.BufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, (IntPtr)(writeCursor * InstanceByteStride), sceneInstanceScratch);

            GL.UseProgram(activeProgram);

            Scene3DDisplayMode primaryDisplayMode = isUnifiedSingle && wireFrameMode == 1
                ? Scene3DDisplayMode.Wireframe
                : _scene3DDisplayMode;
            if (usePbrShader)
            {
                var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting(snapshot.SceneLights, _scene3DUseSceneLights, snapshot.Environment, activeCamPos);
                GL.UniformMatrix4(uniformViewMatrixScenePbr, false, ref glView);
                GL.UniformMatrix4(uniformProjMatrixScenePbr, false, ref glProj);
                if (uniformScenePbrCameraPos >= 0)
                {
                    GL.Uniform3(uniformScenePbrCameraPos, activeCamPos.X, activeCamPos.Y, activeCamPos.Z);
                }
                if (uniformScenePbrBaseMap >= 0) GL.Uniform1(uniformScenePbrBaseMap, 0);
                if (uniformScenePbrNormalMap >= 0) GL.Uniform1(uniformScenePbrNormalMap, 1);
                if (uniformScenePbrMaskMap >= 0) GL.Uniform1(uniformScenePbrMaskMap, 2);
                if (uniformScenePbrEmissionMap >= 0) GL.Uniform1(uniformScenePbrEmissionMap, 3);
                if (uniformScenePbrDisplayMode >= 0) GL.Uniform1(uniformScenePbrDisplayMode, (int)primaryDisplayMode);
                if (uniformScenePbrMeshDebugMode >= 0) GL.Uniform1(uniformScenePbrMeshDebugMode, isUnifiedSingle ? 0 : (int)_scene3DMeshDebugMode);
                if (!isUnifiedSingle && _scene3DMeshDebugMode != Scene3DMeshDebugMode.None)
                {
                    GL.VertexAttrib4(3, 0f, 0f, 0f, 0f);
                }
                if (uniformScenePbrKeyLightDir >= 0) GL.Uniform3(uniformScenePbrKeyLightDir, lighting.KeyLightDirection.X, lighting.KeyLightDirection.Y, lighting.KeyLightDirection.Z);
                if (uniformScenePbrKeyLightColor >= 0) GL.Uniform3(uniformScenePbrKeyLightColor, lighting.KeyLightColor.X, lighting.KeyLightColor.Y, lighting.KeyLightColor.Z);
                if (uniformScenePbrFillLightDir >= 0) GL.Uniform3(uniformScenePbrFillLightDir, lighting.FillLightDirection.X, lighting.FillLightDirection.Y, lighting.FillLightDirection.Z);
                if (uniformScenePbrFillLightColor >= 0) GL.Uniform3(uniformScenePbrFillLightColor, lighting.FillLightColor.X, lighting.FillLightColor.Y, lighting.FillLightColor.Z);
                if (uniformScenePbrAmbientColor >= 0) GL.Uniform3(uniformScenePbrAmbientColor, lighting.AmbientColor.X, lighting.AmbientColor.Y, lighting.AmbientColor.Z);
            }
            else
            {
                GL.UniformMatrix4(uniformViewMatrixSceneInstanced, false, ref glView);
                GL.UniformMatrix4(uniformProjMatrixSceneInstanced, false, ref glProj);
                if (uniformSceneInstancedCameraPos >= 0)
                {
                    GL.Uniform3(uniformSceneInstancedCameraPos, activeCamPos.X, activeCamPos.Y, activeCamPos.Z);
                }
                GL.Uniform1(uniformSceneInstancedMainTex, 0);
            }

            int boundBaseTexId = -1;
            int boundNormalTexId = -1;
            int boundMaskTexId = -1;
            int boundEmissionTexId = -1;
            int boundHasTex = -1;
            int boundAlphaTest = -1;
            int boundHasNormal = -1;
            int boundNormalScaleQ = -1;
            int boundHasMask = -1;
            int boundMaskKind = -1;
            int boundHasEmission = -1;
            int boundDoubleSided = -1;
            int boundToon = -1;
            int boundShadingMode = -1;

            void BindBatchMaterialState(in SceneBatchKey key)
            {
                int baseTexId = 0;
                int alphaTest = 0;
                if (enableSceneTextures)
                {
                    if (key.TexIndex == LiveOverrideBaseTexSentinel)
                    {
                        baseTexId = liveOverrideBaseTexId;
                        alphaTest = (baseTexId != 0 && liveOverrideBaseHasAlpha) ? 1 : 0;
                    }
                    else if (TryDecodeSessionSentinel(key.TexIndex, out int baseSlotIndex, out _))
                    {
                        var slot = (uint)baseSlotIndex < (uint)sessionSlots.Length ? sessionSlots[baseSlotIndex] : null;
                        baseTexId = slot?.BaseTexId ?? 0;
                        alphaTest = (baseTexId != 0 && slot!.BaseHasAlpha) ? 1 : 0;
                    }
                    else
                    {
                        baseTexId = (key.TexIndex >= 0 && gpuTextures != null && key.TexIndex < gpuTextures.Length) ? gpuTextures[key.TexIndex] : 0;
                        alphaTest = (baseTexId != 0 && gpuTexAlpha != null && key.TexIndex < gpuTexAlpha.Length && gpuTexAlpha[key.TexIndex]) ? 1 : 0;
                    }
                }
                int hasTex = baseTexId != 0 ? 1 : 0;

                if (hasTex != boundHasTex)
                {
                    GL.Uniform1(usePbrShader ? uniformScenePbrHasTexture : uniformSceneInstancedHasTexture, hasTex);
                    boundHasTex = hasTex;
                }
                if (alphaTest != boundAlphaTest)
                {
                    GL.Uniform1(usePbrShader ? uniformScenePbrAlphaTest : uniformSceneInstancedAlphaTest, alphaTest);
                    boundAlphaTest = alphaTest;
                }
                if (baseTexId != 0 && baseTexId != boundBaseTexId)
                {
                    GL.ActiveTexture(TextureUnit.Texture0);
                    GL.BindTexture(TextureTarget.Texture2D, baseTexId);
                    boundBaseTexId = baseTexId;
                }

                if (!usePbrShader)
                {
                    return;
                }

                int normalTexId = enableSceneTextures
                    ? (key.NormalTexIndex == LiveOverrideNormalTexSentinel
                        ? liveOverrideNormalTexId
                        : key.NormalTexIndex <= SessionOverrideSentinelBase
                        ? ResolveSessionSentinelTexId(sessionSlots, key.NormalTexIndex)
                        : ((key.NormalTexIndex >= 0 && gpuTextures != null && key.NormalTexIndex < gpuTextures.Length) ? gpuTextures[key.NormalTexIndex] : 0))
                    : 0;
                int hasNormal = normalTexId != 0 ? 1 : 0;
                if (hasNormal != boundHasNormal)
                {
                    if (uniformScenePbrHasNormalMap >= 0) GL.Uniform1(uniformScenePbrHasNormalMap, hasNormal == 1 ? 1.0f : 0.0f);
                    boundHasNormal = hasNormal;
                }
                if (hasNormal == 1)
                {
                    if (key.NormalScaleQuantized != boundNormalScaleQ)
                    {
                        if (uniformScenePbrNormalScale >= 0) GL.Uniform1(uniformScenePbrNormalScale, key.NormalScaleQuantized * 0.01f);
                        boundNormalScaleQ = key.NormalScaleQuantized;
                    }
                    if (normalTexId != boundNormalTexId)
                    {
                        GL.ActiveTexture(TextureUnit.Texture1);
                        GL.BindTexture(TextureTarget.Texture2D, normalTexId);
                        boundNormalTexId = normalTexId;
                    }
                }

                int maskTexId = enableSceneTextures
                    ? (key.MaskTexIndex == LiveOverrideMaskTexSentinel
                        ? liveOverrideMaskTexId
                        : key.MaskTexIndex <= SessionOverrideSentinelBase
                        ? ResolveSessionSentinelTexId(sessionSlots, key.MaskTexIndex)
                        : ((key.MaskTexIndex >= 0 && gpuTextures != null && key.MaskTexIndex < gpuTextures.Length) ? gpuTextures[key.MaskTexIndex] : 0))
                    : 0;
                int hasMask = maskTexId != 0 && key.MaskPackingKind > 0 ? 1 : 0;
                if (hasMask != boundHasMask)
                {
                    if (uniformScenePbrHasMaskMap >= 0) GL.Uniform1(uniformScenePbrHasMaskMap, hasMask == 1 ? 1.0f : 0.0f);
                    boundHasMask = hasMask;
                }
                if (hasMask == 1)
                {
                    if (key.MaskPackingKind != boundMaskKind)
                    {
                        if (uniformScenePbrMaskPackingKind >= 0) GL.Uniform1(uniformScenePbrMaskPackingKind, key.MaskPackingKind);
                        boundMaskKind = key.MaskPackingKind;
                    }
                    if (maskTexId != boundMaskTexId)
                    {
                        GL.ActiveTexture(TextureUnit.Texture2);
                        GL.BindTexture(TextureTarget.Texture2D, maskTexId);
                        boundMaskTexId = maskTexId;
                    }
                }

                int emissionTexId = enableSceneTextures
                    ? (key.EmissionTexIndex == LiveOverrideEmissionTexSentinel
                        ? liveOverrideEmissionTexId
                        : key.EmissionTexIndex <= SessionOverrideSentinelBase
                        ? ResolveSessionSentinelTexId(sessionSlots, key.EmissionTexIndex)
                        : ((key.EmissionTexIndex >= 0 && gpuTextures != null && key.EmissionTexIndex < gpuTextures.Length) ? gpuTextures[key.EmissionTexIndex] : 0))
                    : 0;
                int hasEmission = emissionTexId != 0 ? 1 : 0;
                if (hasEmission != boundHasEmission)
                {
                    if (uniformScenePbrHasEmissionMap >= 0) GL.Uniform1(uniformScenePbrHasEmissionMap, hasEmission == 1 ? 1.0f : 0.0f);
                    boundHasEmission = hasEmission;
                }
                if (hasEmission == 1 && emissionTexId != boundEmissionTexId)
                {
                    GL.ActiveTexture(TextureUnit.Texture3);
                    GL.BindTexture(TextureTarget.Texture2D, emissionTexId);
                    boundEmissionTexId = emissionTexId;
                }

                int isDs = key.IsDoubleSided ? 1 : 0;
                if (isDs != boundDoubleSided)
                {
                    if (uniformScenePbrIsDoubleSided >= 0) GL.Uniform1(uniformScenePbrIsDoubleSided, isDs == 1 ? 1.0f : 0.0f);
                    boundDoubleSided = isDs;
                }

                int isToon = key.IsToon ? 1 : 0;
                if (isToon != boundToon)
                {
                    if (uniformScenePbrIsToon >= 0) GL.Uniform1(uniformScenePbrIsToon, isToon == 1 ? 1.0f : 0.0f);
                    boundToon = isToon;
                }

                if (key.ShadingMode != boundShadingMode)
                {
                    if (uniformScenePbrShadingMode >= 0) GL.Uniform1(uniformScenePbrShadingMode, key.ShadingMode);
                    boundShadingMode = key.ShadingMode;
                }
            }

            void DrawAllSceneSpans(bool drawLines = false, bool pushSolidDepthForWireOverlay = false)
            {
                // 1) Solid single-sided positive-determinant opaque pass (front-to-back + hardware backface culling)
                GL.DepthMask(true);
                if (pushSolidDepthForWireOverlay)
                {
                    GL.Enable(EnableCap.PolygonOffsetFill);
                    GL.PolygonOffset(1.0f, 1.0f);
                }

                if (sceneOpaqueCullableSpansScratch.Count > 0)
                {
                    if (!drawLines)
                    {
                        GL.Enable(EnableCap.CullFace);
                        GL.CullFace(CullFaceMode.Back);
                        GL.FrontFace(FrontFaceDirection.Ccw);
                    }
                    else
                    {
                        GL.Disable(EnableCap.CullFace);
                    }
                    for (int i = 0; i < sceneOpaqueCullableSpansScratch.Count; i++)
                    {
                        var span = sceneOpaqueCullableSpansScratch[i];
                        BindBatchMaterialState(span.Key);
                        var meshGpu = gpuMeshes[span.Key.MeshIndex];
                        if (!isUnifiedSingle && _scene3DMeshDebugMode is Scene3DMeshDebugMode.Tangents or Scene3DMeshDebugMode.BoneWeights)
                        {
                            EnsureMeshDebugAttributeVboForMesh(snapshot, span.Key.MeshIndex, meshGpu, _scene3DMeshDebugMode);
                        }
                        DrawInstancedMeshSpan(meshGpu, span.BaseInstance, span.Count, drawLines);
                    }
                }

                // 2) Double-sided opaque / cutout / negative-determinant mirrored pass (CullFace disabled)
                GL.Disable(EnableCap.CullFace);
                if (sceneOpaqueDoubleSidedSpansScratch.Count > 0)
                {
                    for (int i = 0; i < sceneOpaqueDoubleSidedSpansScratch.Count; i++)
                    {
                        var span = sceneOpaqueDoubleSidedSpansScratch[i];
                        BindBatchMaterialState(span.Key);
                        var meshGpu = gpuMeshes[span.Key.MeshIndex];
                        if (!isUnifiedSingle && _scene3DMeshDebugMode is Scene3DMeshDebugMode.Tangents or Scene3DMeshDebugMode.BoneWeights)
                        {
                            EnsureMeshDebugAttributeVboForMesh(snapshot, span.Key.MeshIndex, meshGpu, _scene3DMeshDebugMode);
                        }
                        DrawInstancedMeshSpan(meshGpu, span.BaseInstance, span.Count, drawLines);
                    }
                }

                if (pushSolidDepthForWireOverlay)
                {
                    GL.Disable(EnableCap.PolygonOffsetFill);
                }

                // 3) Translucent colliders / inactive overlays pass
                if (sceneOverlaySpansScratch.Count > 0)
                {
                    GL.DepthMask(false);
                    if (!drawLines)
                    {
                        GL.Enable(EnableCap.PolygonOffsetFill);
                        GL.PolygonOffset(pushSolidDepthForWireOverlay ? 0.5f : -1.5f, pushSolidDepthForWireOverlay ? 0.5f : -1.5f);
                    }
                    for (int i = 0; i < sceneOverlaySpansScratch.Count; i++)
                    {
                        var span = sceneOverlaySpansScratch[i];
                        BindBatchMaterialState(span.Key);
                        var meshGpu = gpuMeshes[span.Key.MeshIndex];
                        if (!isUnifiedSingle && _scene3DMeshDebugMode is Scene3DMeshDebugMode.Tangents or Scene3DMeshDebugMode.BoneWeights)
                        {
                            EnsureMeshDebugAttributeVboForMesh(snapshot, span.Key.MeshIndex, meshGpu, _scene3DMeshDebugMode);
                        }
                        DrawInstancedMeshSpan(meshGpu, span.BaseInstance, span.Count, drawLines);
                    }
                    if (!drawLines)
                    {
                        GL.Disable(EnableCap.PolygonOffsetFill);
                    }
                    GL.DepthMask(true);
                }
            }

            bool isWireframeOnly = primaryDisplayMode == Scene3DDisplayMode.Wireframe;
            bool isOverlayWireframe = isUnifiedSingle && wireFrameMode == 2 && !isWireframeOnly;

            if (!isGles)
            {
                if (isWireframeOnly)
                {
                    GL.PolygonMode(MaterialFace.FrontAndBack, PolygonMode.Line);
                }

                try
                {
                    DrawAllSceneSpans(drawLines: false, pushSolidDepthForWireOverlay: isOverlayWireframe);

                    if (isOverlayWireframe)
                    {
                        if (usePbrShader && uniformScenePbrDisplayMode >= 0)
                        {
                            GL.Uniform1(uniformScenePbrDisplayMode, (int)Scene3DDisplayMode.Wireframe);
                        }
                        GL.Enable(EnableCap.PolygonOffsetLine);
                        GL.PolygonOffset(-1.0f, -1.0f);
                        GL.PolygonMode(MaterialFace.FrontAndBack, PolygonMode.Line);
                        DrawAllSceneSpans(drawLines: false);
                    }
                }
                finally
                {
                    if (isOverlayWireframe)
                    {
                        GL.Disable(EnableCap.PolygonOffsetLine);
                        GL.Disable(EnableCap.PolygonOffsetFill);
                    }
                    if (isWireframeOnly || isOverlayWireframe)
                    {
                        GL.PolygonMode(MaterialFace.FrontAndBack, PolygonMode.Fill);
                    }
                }
            }
            else
            {
                try
                {
                    if (isWireframeOnly)
                    {
                        DrawAllSceneSpans(drawLines: true);
                    }
                    else if (isOverlayWireframe)
                    {
                        DrawAllSceneSpans(drawLines: false, pushSolidDepthForWireOverlay: true);
                        if (usePbrShader && uniformScenePbrDisplayMode >= 0)
                        {
                            GL.Uniform1(uniformScenePbrDisplayMode, (int)Scene3DDisplayMode.Wireframe);
                        }
                        DrawAllSceneSpans(drawLines: true);
                    }
                    else
                    {
                        DrawAllSceneSpans(drawLines: false);
                    }
                }
                finally
                {
                    if (isOverlayWireframe)
                    {
                        GL.Disable(EnableCap.PolygonOffsetFill);
                    }
                }
            }
            }

            if (!isUnifiedSingle && !unifiedPresented && IsSceneShaderCompositeAllowedForCurrentModes(_scene3DDisplayMode) && sceneShaderFrame != null)
            {
                CompositeScene3DShaderTransparentFrame(sceneShaderFrame);
            }

            // 3.5) Optional batched Spatial Wireframe Overlays (0 draws & 0 bytes when OFF)
            if (!isUnifiedSingle && vm != null && ResolveEffectiveSpatialOverlayFlags(vm) != Scene3DSpatialOverlayFlags.None)
            {
                RenderScene3DSpatialOverlays(snapshot, vm, ref glView, ref glProj);
            }

            // 3.6) 3rd-person Walk Mode Character Avatar (0 draws when Walk Mode is OFF or 1st-person)
            if (!isUnifiedSingle && IsWalkModeActive && sceneWalkController.IsThirdPerson)
            {
                RenderScene3DWalkAvatar(ref glView, ref glProj, activeCamPos, sceneShaderFrame, unifiedPresented);
            }

            // 4) Selection highlight wireframe bounding box for currently picked 3D object
            if ((uint)scene3DSelectedItemIndex < (uint)items.Count)
            {
                var selectedItem = items[scene3DSelectedItemIndex];
                RenderSelectedScene3DHighlight(selectedItem, snapshot, transformOverrides.Length > 0 ? FindTransformOverrideForItem(selectedItem, transformOverrides) : null, ref glView, ref glProj);
            }

            // 5) Interactive 3D Transform gizmo (Translate XYZ arrows / Rotate XYZ rings / Scale XYZ handles)
            if (IsTransformGizmoActive)
            {
                RenderScene3DTransformGizmo(ref glView, ref glProj, activeCamPos);
            }

            GL.Disable(EnableCap.CullFace);
            for (int unit = 3; unit >= 0; unit--)
            {
                GL.ActiveTexture(TextureUnit.Texture0 + unit);
                GL.BindTexture(TextureTarget.Texture2D, 0);
            }
            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
        }

        private void RenderSelectedScene3DHighlight(
            Scene3DRenderItem selectedItem,
            Scene3DPreviewSnapshot? snapshot,
            Scene3DLiveTransformOverride? transformOverride,
            ref Matrix4 glView,
            ref Matrix4 glProj)
        {
            if (pgmYellowID == 0)
            {
                return;
            }

            ComputeEffectiveWorldBounds(selectedItem, snapshot, transformOverride, out _, out var min, out var max, out _);
            var pad = System.Numerics.Vector3.Max(new System.Numerics.Vector3(0.01f), (max - min) * 0.01f);
            min -= pad;
            max += pad;

            float x0 = min.X, y0 = min.Y, z0 = min.Z;
            float x1 = max.X, y1 = max.Y, z1 = max.Z;
            var v = sceneSelectionBoxVertsScratch;
            int p = 0;

            void AddEdge(float ax, float ay, float az, float bx, float by, float bz)
            {
                v[p++] = ax; v[p++] = ay; v[p++] = az;
                v[p++] = bx; v[p++] = by; v[p++] = bz;
            }

            // Bottom rectangle
            AddEdge(x0, y0, z0, x1, y0, z0);
            AddEdge(x1, y0, z0, x1, y0, z1);
            AddEdge(x1, y0, z1, x0, y0, z1);
            AddEdge(x0, y0, z1, x0, y0, z0);
            // Top rectangle
            AddEdge(x0, y1, z0, x1, y1, z0);
            AddEdge(x1, y1, z0, x1, y1, z1);
            AddEdge(x1, y1, z1, x0, y1, z1);
            AddEdge(x0, y1, z1, x0, y1, z0);
            // Vertical pillars
            AddEdge(x0, y0, z0, x0, y1, z0);
            AddEdge(x1, y0, z0, x1, y1, z0);
            AddEdge(x1, y0, z1, x1, y1, z1);
            AddEdge(x0, y0, z1, x0, y1, z1);

            if (sceneSelectionBoxVao == 0)
            {
                sceneSelectionBoxVao = GL.GenVertexArray();
                sceneSelectionBoxVbo = GL.GenBuffer();
                GL.BindVertexArray(sceneSelectionBoxVao);
                GL.BindBuffer(BufferTarget.ArrayBuffer, sceneSelectionBoxVbo);
                GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(v.Length * sizeof(float)), v, BufferUsageHint.StreamDraw);
                GL.EnableVertexAttribArray(0);
                GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 3 * sizeof(float), 0);
            }
            else
            {
                GL.BindVertexArray(sceneSelectionBoxVao);
                GL.BindBuffer(BufferTarget.ArrayBuffer, sceneSelectionBoxVbo);
                GL.BufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, (IntPtr)(v.Length * sizeof(float)), v);
            }

            var identity = Matrix4.Identity;
            GL.UseProgram(pgmYellowID);
            GL.UniformMatrix4(uniformModelMatrixYellow, false, ref identity);
            GL.UniformMatrix4(uniformViewMatrixYellow, false, ref glView);
            GL.UniformMatrix4(uniformProjMatrixYellow, false, ref glProj);

            GL.Disable(EnableCap.DepthTest);
            GL.DrawArrays(PrimitiveType.Lines, 0, 24);
            GL.Enable(EnableCap.DepthTest);
            GL.BindVertexArray(0);
        }

        private void PackBucketsToSpans(
            Dictionary<SceneBatchKey, List<Scene3DRenderItem>> buckets,
            List<SceneDrawSpan> dstSpans,
            Scene3DPreviewSnapshot? snapshot,
            System.Numerics.Vector3 cameraPos,
            MaterialLivePreviewOverride? liveOverride,
            Scene3DLiveTransformOverride[] transformOverrides,
            SessionMaterialSlot[] sessionSlots,
            OpenTK.Mathematics.Vector4[]? singleAssetTints,
            ref int writeCursor)
        {
            dstSpans.Clear();
            foreach (var kvp in buckets)
            {
                var bucket = kvp.Value;
                if (bucket.Count == 0) continue;
                int baseInst = writeCursor;
                float minDistSq = float.PositiveInfinity;
                for (int k = 0; k < bucket.Count; k++)
                {
                    var item = bucket[k];
                    var transformOverride = transformOverrides.Length > 0 ? FindTransformOverrideForItem(item, transformOverrides) : null;
                    ComputeEffectiveWorldBounds(item, snapshot, transformOverride, out var effectiveWorld, out var effectiveMin, out var effectiveMax, out var effectiveIsActive);
                    var itemOverride = ResolveItemMaterialOverride(item, liveOverride, sessionSlots, out _);
                    WriteInstanceToBuffer(item, effectiveWorld, effectiveIsActive, itemOverride, singleAssetTints, sceneInstanceScratch, writeCursor * InstanceFloatStride);
                    writeCursor++;

                    var closest = System.Numerics.Vector3.Clamp(cameraPos, effectiveMin, effectiveMax);
                    float dSq = System.Numerics.Vector3.DistanceSquared(cameraPos, closest);
                    if (dSq < minDistSq) minDistSq = dSq;
                }
                dstSpans.Add(new SceneDrawSpan(kvp.Key, baseInst, bucket.Count, minDistSq));
            }
        }

        private void DrawInstancedMeshSpan(SceneUniqueGpuMesh gpuMesh, int baseInstance, int instanceCount, bool drawLines = false)
        {
            GL.BindVertexArray(gpuMesh.Vao);
            bool useWireframeLines = drawLines && gpuMesh.WireframeEbo != 0 && gpuMesh.WireframeIndexCount >= 2;
            PrimitiveType primitiveType = useWireframeLines ? PrimitiveType.Lines : PrimitiveType.Triangles;
            int drawCount = useWireframeLines ? gpuMesh.WireframeIndexCount : gpuMesh.IndexCount;

            if (useWireframeLines)
            {
                GL.BindBuffer(BufferTarget.ElementArrayBuffer, gpuMesh.WireframeEbo);
            }

            try
            {
                if (supportsBaseInstanceDraw)
                {
                    GL.DrawElementsInstancedBaseInstance(
                        primitiveType,
                        drawCount,
                        DrawElementsType.UnsignedInt,
                        IntPtr.Zero,
                        instanceCount,
                        baseInstance);
                    return;
                }

                GL.BindBuffer(BufferTarget.ArrayBuffer, sceneInstanceVbo);
                IntPtr baseByteOffset = (IntPtr)(baseInstance * InstanceByteStride);
                GL.VertexAttribPointer(4, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 0);
                GL.VertexAttribPointer(5, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 16);
                GL.VertexAttribPointer(6, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 32);
                GL.VertexAttribPointer(7, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 48);
                GL.VertexAttribPointer(8, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 64);
                GL.VertexAttribPointer(9, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 80);
                GL.VertexAttribPointer(10, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 96);
                GL.VertexAttribPointer(11, 4, VertexAttribPointerType.Float, false, InstanceByteStride, baseByteOffset + 112);

                GL.DrawElementsInstanced(primitiveType, drawCount, DrawElementsType.UnsignedInt, IntPtr.Zero, instanceCount);
            }
            finally
            {
                if (useWireframeLines)
                {
                    GL.BindBuffer(BufferTarget.ElementArrayBuffer, gpuMesh.ElementEbo);
                }
            }
        }

        private static void WriteInstanceToBuffer(
            Scene3DRenderItem item,
            System.Numerics.Matrix4x4 effectiveWorldMatrix,
            bool effectiveIsActive,
            MaterialLivePreviewOverride? liveOverride,
            OpenTK.Mathematics.Vector4[]? singleAssetTints,
            float[] dst,
            int offset)
        {
            var m = effectiveWorldMatrix;
            // Row-vector System.Numerics.Matrix4x4 memory layout matches GLSL column-major mat4 directly
            dst[offset + 0] = m.M11; dst[offset + 1] = m.M12; dst[offset + 2] = m.M13; dst[offset + 3] = m.M14;
            dst[offset + 4] = m.M21; dst[offset + 5] = m.M22; dst[offset + 6] = m.M23; dst[offset + 7] = m.M24;
            dst[offset + 8] = m.M31; dst[offset + 9] = m.M32; dst[offset + 10] = m.M33; dst[offset + 11] = m.M34;
            dst[offset + 12] = m.M41; dst[offset + 13] = m.M42; dst[offset + 14] = m.M43; dst[offset + 15] = m.M44;

            bool useOverride = !item.IsCollider && liveOverride != null;

            var t = useOverride ? liveOverride!.Tint : item.Tint;
            if (!useOverride && singleAssetTints != null && (uint)item.Index < (uint)singleAssetTints.Length)
            {
                var tintOverride = singleAssetTints[item.Index];
                t = new System.Numerics.Vector4(
                    t.X * tintOverride.X,
                    t.Y * tintOverride.Y,
                    t.Z * tintOverride.Z,
                    t.W * tintOverride.W);
            }
            if (!effectiveIsActive && item.IsActive)
            {
                t = new System.Numerics.Vector4(t.X, t.Y, t.Z, MathF.Min(t.W, 0.38f));
            }
            dst[offset + 16] = t.X;
            dst[offset + 17] = t.Y;
            dst[offset + 18] = t.Z;
            dst[offset + 19] = t.W;

            var uv = useOverride ? liveOverride!.UvScaleOffset : item.UvScaleOffset;
            dst[offset + 20] = uv.X;
            dst[offset + 21] = uv.Y;
            dst[offset + 22] = uv.Z;
            dst[offset + 23] = uv.W;

            dst[offset + 24] = useOverride ? liveOverride!.Metallic : item.Metallic;
            dst[offset + 25] = useOverride ? liveOverride!.Roughness : item.Roughness;
            dst[offset + 26] = useOverride ? liveOverride!.AlphaCutoff : item.AlphaCutoff;
            dst[offset + 27] = (useOverride ? liveOverride!.IsUnlit : item.IsUnlit) ? 1f : 0f;

            var em = useOverride ? liveOverride!.EmissionColor : item.EmissionColor;
            dst[offset + 28] = em.X;
            dst[offset + 29] = em.Y;
            dst[offset + 30] = em.Z;
            dst[offset + 31] = useOverride ? liveOverride!.AlphaMode : item.AlphaMode;
        }

        internal static PreparedUniqueMeshCpu BuildUniqueMeshCpuPayloadForTests(Scene3DUniqueMesh unique)
            => BuildUniqueMeshCpuPayload(unique);

        private static PreparedUniqueMeshCpu BuildUniqueMeshCpuPayload(Scene3DUniqueMesh unique)
        {
            var payload = Scene3DMeshGeometryBuilder.BuildFromUniqueMesh(unique);
            return new PreparedUniqueMeshCpu
            {
                InterleavedPosNormUv = payload.InterleavedPosNormUv,
                Indices = payload.Indices,
                OccluderMesh = payload.OccluderMesh
            };
        }

        private static Matrix4 ToOpenTkMatrix(System.Numerics.Matrix4x4 m) => new(
            m.M11, m.M12, m.M13, m.M14,
            m.M21, m.M22, m.M23, m.M24,
            m.M31, m.M32, m.M33, m.M34,
            m.M41, m.M42, m.M43, m.M44);

        // Walk Mode Avatar & Memory-Less Spatial Overlays / Mesh Debug Helpers

        private Scene3DSpatialOverlayFlags ResolveEffectiveSpatialOverlayFlags(Scene3DPreviewViewModel? vm)
            => vm?.ActiveSpatialOverlayFlags ?? Scene3DSpatialOverlayFlags.None;

        private ColliderQueryFilter GetActiveWalkColliderFilter()
        {
            var vm = activeSceneViewModel;
            bool visualOnly = vm?.UseVisualMeshColliders == true;
            return new ColliderQueryFilter
            {
                LayerMask = vm?.VisibleLayerMask ?? uint.MaxValue,
                RejectAllLayers = vm?.HasAllLayersHidden == true,
                IncludeTriggers = false,
                IncludeInactive = vm?.ShowInactiveObjects == true,
                IncludeVisualFallback = visualOnly || (vm?.WalkUseVisualMeshFallback ?? true),
                OnlyVisualFallback = visualOnly
            };
        }

        internal bool IsWalkColliderPreparationPending
        {
            get
            {
                bool indexBusy = false;
                if (colliderIndexAsyncLock != null)
                {
                    lock (colliderIndexAsyncLock)
                    {
                        indexBusy = colliderIndexBuildInFlight || hasPendingPreparedColliderIndex;
                    }
                }
                if (indexBusy)
                {
                    return true;
                }

                var vm = activeSceneViewModel;
                if (vm is { CanUseWalkMode: true, IsWalkModeEnabled: true, UseVisualMeshColliders: true, HasAllLayersHidden: false }
                    && sceneColliderIndex is not { HasVisualMeshProximityBubble: true }
                    && visualBubbleAsyncLock != null)
                {
                    lock (visualBubbleAsyncLock)
                    {
                        return visualBubbleBuildInFlight || hasPendingPreparedVisualBubble;
                    }
                }

                return false;
            }
        }

        private bool ShouldUseAsyncWalkColliderBuild(bool allowAsync) =>
            allowAsync && (global::Avalonia.Controls.TopLevel.GetTopLevel(this) != null || isScene3DStreamingLoad);

        private void CancelAndDisposePendingColliderIndexBuild()
        {
            if (colliderIndexAsyncLock == null)
            {
                return;
            }

            System.Threading.CancellationTokenSource? ctsToCancel;
            Scene3DColliderIndex? stalePrepared;
            lock (colliderIndexAsyncLock)
            {
                colliderIndexBuildGeneration++;
                ctsToCancel = colliderIndexBuildCts;
                colliderIndexBuildCts = null;
                colliderIndexBuildInFlight = false;
                colliderIndexBuildSnapshot = null;
                stalePrepared = pendingPreparedColliderIndex;
                pendingPreparedColliderIndex = null;
                pendingPreparedColliderIndexSnapshot = null;
                hasPendingPreparedColliderIndex = false;
            }

            if (ctsToCancel != null)
            {
                try { ctsToCancel.Cancel(); } catch { }
            }
            stalePrepared?.Dispose();
        }

        private bool TryApplyPendingColliderIndexOnUiThread(Scene3DPreviewViewModel? vm)
        {
            if (!hasPendingPreparedColliderIndex || colliderIndexAsyncLock == null)
            {
                return false;
            }

            Scene3DColliderIndex? prepared;
            Scene3DPreviewSnapshot? preparedSnapshot;
            bool preparedFallback;
            bool preparedSkipNative;
            lock (colliderIndexAsyncLock)
            {
                prepared = pendingPreparedColliderIndex;
                preparedSnapshot = pendingPreparedColliderIndexSnapshot;
                preparedFallback = pendingPreparedColliderIndexUsedVisualFallback;
                preparedSkipNative = pendingPreparedColliderIndexSkippedNativeColliders;
                pendingPreparedColliderIndex = null;
                pendingPreparedColliderIndexSnapshot = null;
                hasPendingPreparedColliderIndex = false;
            }

            if (prepared == null)
            {
                return false;
            }

            bool walkActive = vm is { CanUseWalkMode: true, IsWalkModeEnabled: true };
            bool needColliderOverlay = vm != null && (ResolveEffectiveSpatialOverlayFlags(vm) & Scene3DSpatialOverlayFlags.Colliders) != 0;
            bool needIndex = walkActive || needColliderOverlay;
            bool expectedSkipNative = walkActive && vm!.UseVisualMeshColliders && !needColliderOverlay;
            bool expectedFallback = !(walkActive && vm!.UseVisualMeshColliders) && vm!.WalkUseVisualMeshFallback;

            if (!needIndex
                || !ReferenceEquals(activeSceneSnapshot, preparedSnapshot)
                || preparedFallback != expectedFallback
                || preparedSkipNative != expectedSkipNative)
            {
                prepared.Dispose();
                return false;
            }

            CancelAndDisposePendingVisualMeshBubbleBuild();
            if (sceneColliderIndex != null)
            {
                sceneColliderIndex.Dispose();
            }

            sceneColliderIndex = prepared;
            sceneColliderIndexSnapshot = preparedSnapshot;
            sceneColliderIndexUsedVisualFallback = preparedFallback;
            sceneColliderIndexSkippedNativeColliders = preparedSkipNative;
            sceneSpatialOverlayDirty = true;
            if (walkActive)
            {
                sceneWalkController.InvalidateGroundSupport();
                UpdateWalkStatusReadout(vm!);
            }
            return true;
        }

        private void ApplyPendingColliderIndexFromDispatcher()
        {
            if (scene3DSuspendedByHiddenTab || _suspendedForHiddenTab)
            {
                return;
            }

            var vm = activeSceneViewModel;
            if (TryApplyPendingColliderIndexOnUiThread(vm) && vm != null)
            {
                if (IsWalkModeActive)
                {
                    EnsureSceneFlyTimerRunning();
                    RefreshScene3DShaderCameraNow();
                    MarkSceneShaderDirty();
                    RequestOpenGlFrameIfNeeded();
                    SceneShaderLiveUpdateRequested?.Invoke();
                }
                else
                {
                    InvalidateSceneOverlay();
                    RequestOpenGlFrameIfNeeded();
                }
            }
        }

        private void StartAsyncColliderIndexBuild(
            Scene3DPreviewSnapshot snapshot,
            bool wantFullFallback,
            bool skipNativeColliders,
            bool wantInitialVisualBubble,
            System.Numerics.Vector3 initialBubbleCenter,
            bool includeInactive,
            uint layerMask)
        {
            if (colliderIndexAsyncLock == null)
            {
                return;
            }

            if (scene3DSuspendedByHiddenTab || _suspendedForHiddenTab)
            {
                colliderBuildCancelledByHiddenTab = true;
                return;
            }

            System.Threading.CancellationTokenSource cts;
            int buildGen;
            lock (colliderIndexAsyncLock)
            {
                if (colliderIndexBuildInFlight
                    && ReferenceEquals(colliderIndexBuildSnapshot, snapshot)
                    && colliderIndexBuildWantFullFallback == wantFullFallback
                    && colliderIndexBuildSkipNativeColliders == skipNativeColliders)
                {
                    return;
                }
            }

            CancelAndDisposePendingColliderIndexBuild();
            lock (colliderIndexAsyncLock)
            {
                colliderIndexBuildInFlight = true;
                colliderIndexBuildSnapshot = snapshot;
                colliderIndexBuildWantFullFallback = wantFullFallback;
                colliderIndexBuildSkipNativeColliders = skipNativeColliders;
                buildGen = ++colliderIndexBuildGeneration;
                cts = new System.Threading.CancellationTokenSource();
                colliderIndexBuildCts = cts;
            }

            var occArr = sceneOccluderMeshes;
            IReadOnlyDictionary<int, Scene3DOccluderMesh>? occMap = occArr != null
                ? new SceneOccluderArrayDictionary(occArr)
                : null;
            var scopeFactory = Scene3DBeginLazyResolveScope;
            var fallbackResolveMesh = Scene3DResolveMeshForDebug;
            var fallbackResolveTerrain = Scene3DResolveTerrainData;

            _ = System.Threading.Tasks.Task.Run(() =>
            {
                Scene3DColliderIndex? built = null;
                try
                {
                    using var resolveScope = scopeFactory != null
                        ? scopeFactory(cts.Token)
                        : new Scene3DLazyResolveScope(fallbackResolveMesh, fallbackResolveTerrain);

                    built = Scene3DColliderIndex.BuildFromSnapshot(
                        snapshot,
                        includeVisualMeshFallbackWhenNoColliders: wantFullFallback,
                        occluderMeshes: occMap,
                        resolveTerrainData: resolveScope.ResolveTerrainData,
                        skipNativeColliders: skipNativeColliders,
                        resolveMesh: resolveScope.ResolveMesh);

                    cts.Token.ThrowIfCancellationRequested();

                    if (wantInitialVisualBubble)
                    {
                        var preparedBubble = built.PrepareVisualMeshProximityBubble(
                            snapshot,
                            initialBubbleCenter,
                            Scene3DColliderIndex.DefaultVisualMeshBubbleRadius,
                            occMap,
                            resolveMesh: resolveScope.ResolveMesh,
                            includeInactive: includeInactive,
                            layerMask: layerMask,
                            resolveTerrainData: resolveScope.ResolveTerrainData,
                            cancellationToken: cts.Token);
                        if (preparedBubble != null)
                        {
                            if (!built.ApplyPreparedVisualMeshProximityBubble(preparedBubble))
                            {
                                preparedBubble.Dispose();
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    built?.Dispose();
                    built = null;
                }
                catch
                {
                    built?.Dispose();
                    built = null;
                }
                finally
                {
                    Scene3DColliderIndex? toDispose = null;
                    bool shouldNotifyUi = false;
                    lock (colliderIndexAsyncLock)
                    {
                        if (ReferenceEquals(colliderIndexBuildCts, cts))
                        {
                            colliderIndexBuildCts = null;
                            colliderIndexBuildInFlight = false;
                        }

                        if (built != null && buildGen == colliderIndexBuildGeneration && !cts.IsCancellationRequested)
                        {
                            toDispose = pendingPreparedColliderIndex;
                            pendingPreparedColliderIndex = built;
                            pendingPreparedColliderIndexSnapshot = snapshot;
                            pendingPreparedColliderIndexUsedVisualFallback = wantFullFallback;
                            pendingPreparedColliderIndexSkippedNativeColliders = skipNativeColliders;
                            hasPendingPreparedColliderIndex = true;
                            built = null;
                            shouldNotifyUi = true;
                        }
                        else
                        {
                            toDispose = built;
                            built = null;
                        }
                    }

                    toDispose?.Dispose();
                    cts.Dispose();

                    if (shouldNotifyUi)
                    {
                        try
                        {
                            Dispatcher.UIThread.Post(ApplyPendingColliderIndexFromDispatcher, DispatcherPriority.Render);
                        }
                        catch
                        {
                        }
                    }
                }
            });
        }

        private void EnsureWalkColliderIndexIfNeeded(
            Scene3DPreviewSnapshot? snapshot,
            Scene3DPreviewViewModel? vm,
            bool allowAsync = false,
            System.Numerics.Vector3? initialBubbleCenter = null)
        {
            if (snapshot == null || vm == null)
            {
                ReleaseSceneColliderIndex();
                return;
            }

            if (hasPendingPreparedColliderIndex)
            {
                TryApplyPendingColliderIndexOnUiThread(vm);
            }

            bool walkActive = vm.CanUseWalkMode && vm.IsWalkModeEnabled;
            bool needColliderOverlay = (ResolveEffectiveSpatialOverlayFlags(vm) & Scene3DSpatialOverlayFlags.Colliders) != 0;
            bool needIndex = walkActive || needColliderOverlay;
            if (!needIndex)
            {
                ReleaseSceneColliderIndex();
                return;
            }

            bool skipNativeColliders = walkActive && vm.UseVisualMeshColliders && !needColliderOverlay;
            bool wantFullFallback = !(walkActive && vm.UseVisualMeshColliders) && vm.WalkUseVisualMeshFallback;
            if (sceneColliderIndex != null
                && !sceneColliderIndex.IsDisposed
                && ReferenceEquals(sceneColliderIndexSnapshot, snapshot)
                && sceneColliderIndexUsedVisualFallback == wantFullFallback
                && sceneColliderIndexSkippedNativeColliders == skipNativeColliders)
            {
                return;
            }

            if (ShouldUseAsyncWalkColliderBuild(allowAsync))
            {
                if (sceneColliderIndex != null)
                {
                    CancelAndDisposePendingVisualMeshBubbleBuild();
                    sceneColliderIndex.Dispose();
                    sceneColliderIndex = null;
                    sceneColliderIndexSnapshot = null;
                    sceneColliderIndexUsedVisualFallback = false;
                    sceneColliderIndexSkippedNativeColliders = false;
                }

                bool wantInitialBubble = walkActive && vm.UseVisualMeshColliders && !vm.HasAllLayersHidden;
                var bubbleCenter = initialBubbleCenter ?? sceneWalkController.FeetPosition;
                StartAsyncColliderIndexBuild(
                    snapshot,
                    wantFullFallback,
                    skipNativeColliders,
                    wantInitialBubble,
                    bubbleCenter,
                    vm.ShowInactiveObjects,
                    vm.VisibleLayerMask);
                return;
            }

            ReleaseSceneColliderIndex();

            // Reuse any already-built CPU occluder meshes without duplicating arrays
            var occArr = sceneOccluderMeshes;
            IReadOnlyDictionary<int, Scene3DOccluderMesh>? occMap = occArr != null
                ? new SceneOccluderArrayDictionary(occArr)
                : null;

            using var resolveScope = BeginScene3DLazyResolveScopeOrFallback(System.Threading.CancellationToken.None);
            sceneColliderIndex = Scene3DColliderIndex.BuildFromSnapshot(
                snapshot,
                includeVisualMeshFallbackWhenNoColliders: wantFullFallback,
                occluderMeshes: occMap,
                resolveTerrainData: resolveScope.ResolveTerrainData,
                skipNativeColliders: skipNativeColliders,
                resolveMesh: resolveScope.ResolveMesh);
            sceneColliderIndexSnapshot = snapshot;
            sceneColliderIndexUsedVisualFallback = wantFullFallback;
            sceneColliderIndexSkippedNativeColliders = skipNativeColliders;
            sceneSpatialOverlayDirty = true;
            if (walkActive)
            {
                sceneWalkController.InvalidateGroundSupport();
            }
        }

        private Scene3DLazyResolveScope BeginScene3DLazyResolveScopeOrFallback(System.Threading.CancellationToken cancellationToken)
        {
            var factory = Scene3DBeginLazyResolveScope;
            if (factory != null)
            {
                return factory(cancellationToken);
            }
            return new Scene3DLazyResolveScope(Scene3DResolveMeshForDebug, Scene3DResolveTerrainData);
        }

        private void CancelAndDisposePendingVisualMeshBubbleBuild()
        {
            if (visualBubbleAsyncLock == null)
            {
                return;
            }

            System.Threading.CancellationTokenSource? ctsToCancel;
            PreparedVisualMeshProximityBubble? stalePrepared;
            lock (visualBubbleAsyncLock)
            {
                visualBubbleBuildGeneration++;
                ctsToCancel = visualBubbleBuildCts;
                visualBubbleBuildCts = null;
                visualBubbleBuildInFlight = false;
                stalePrepared = pendingPreparedVisualBubble;
                pendingPreparedVisualBubble = null;
                pendingPreparedVisualBubbleTargetIndex = null;
                hasPendingPreparedVisualBubble = false;
                pendingVisualBubbleInvalidatesGround = false;
            }

            if (ctsToCancel != null)
            {
                try { ctsToCancel.Cancel(); } catch { }
            }
            stalePrepared?.Dispose();
        }

        private bool TryApplyPendingVisualMeshBubbleOnUiThread(Scene3DPreviewViewModel? vm)
        {
            if (!hasPendingPreparedVisualBubble || visualBubbleAsyncLock == null)
            {
                return false;
            }

            PreparedVisualMeshProximityBubble? prepared;
            Scene3DColliderIndex? targetIndex;
            bool invalidatesGround;
            lock (visualBubbleAsyncLock)
            {
                prepared = pendingPreparedVisualBubble;
                targetIndex = pendingPreparedVisualBubbleTargetIndex;
                invalidatesGround = pendingVisualBubbleInvalidatesGround;
                pendingPreparedVisualBubble = null;
                pendingPreparedVisualBubbleTargetIndex = null;
                hasPendingPreparedVisualBubble = false;
                pendingVisualBubbleInvalidatesGround = false;
            }

            if (prepared == null)
            {
                return false;
            }

            var activeIndex = sceneColliderIndex;
            bool valid = vm != null
                && vm.CanUseWalkMode
                && vm.IsWalkModeEnabled
                && vm.UseVisualMeshColliders
                && !vm.HasAllLayersHidden
                && activeIndex != null
                && !activeIndex.IsDisposed
                && ReferenceEquals(activeIndex, targetIndex)
                && ReferenceEquals(activeSceneSnapshot, prepared.Snapshot)
                && prepared.IncludeInactive == vm.ShowInactiveObjects
                && prepared.LayerMask == vm.VisibleLayerMask;

            if (!valid)
            {
                prepared.Dispose();
                return false;
            }

            if (!activeIndex!.ApplyPreparedVisualMeshProximityBubble(prepared))
            {
                prepared.Dispose();
                return false;
            }

            if (invalidatesGround)
            {
                sceneWalkController.InvalidateGroundSupport();
            }

            UpdateWalkStatusReadout(vm!);
            return true;
        }

        private void ApplyPendingVisualMeshBubbleFromDispatcher()
        {
            var vm = activeSceneViewModel;
            if (TryApplyPendingVisualMeshBubbleOnUiThread(vm) && vm != null && IsWalkModeActive)
            {
                EnsureSceneFlyTimerRunning();
                RequestOpenGlFrameIfNeeded();
            }
        }

        private void StartAsyncVisualMeshBubbleBuild(
            Scene3DColliderIndex targetIndex,
            Scene3DPreviewSnapshot snapshot,
            System.Numerics.Vector3 targetCenter,
            bool includeInactive,
            uint layerMask,
            bool invalidatesGround)
        {
            if (visualBubbleAsyncLock == null)
            {
                return;
            }

            System.Threading.CancellationTokenSource cts;
            int buildGen;
            lock (visualBubbleAsyncLock)
            {
                if (visualBubbleBuildInFlight)
                {
                    return;
                }
                visualBubbleBuildInFlight = true;
                buildGen = ++visualBubbleBuildGeneration;
                cts = new System.Threading.CancellationTokenSource();
                visualBubbleBuildCts = cts;
            }

            var occArr = sceneOccluderMeshes;
            IReadOnlyDictionary<int, Scene3DOccluderMesh>? occMap = occArr != null
                ? new SceneOccluderArrayDictionary(occArr)
                : null;
            var scopeFactory = Scene3DBeginLazyResolveScope;
            var fallbackResolveMesh = Scene3DResolveMeshForDebug;
            var fallbackResolveTerrain = Scene3DResolveTerrainData;

            _ = System.Threading.Tasks.Task.Run(() =>
            {
                PreparedVisualMeshProximityBubble? prepared = null;
                try
                {
                    using var resolveScope = scopeFactory != null
                        ? scopeFactory(cts.Token)
                        : new Scene3DLazyResolveScope(fallbackResolveMesh, fallbackResolveTerrain);

                    prepared = targetIndex.PrepareVisualMeshProximityBubble(
                        snapshot,
                        targetCenter,
                        Scene3DColliderIndex.DefaultVisualMeshBubbleRadius,
                        occMap,
                        resolveMesh: resolveScope.ResolveMesh,
                        includeInactive: includeInactive,
                        layerMask: layerMask,
                        resolveTerrainData: resolveScope.ResolveTerrainData,
                        cancellationToken: cts.Token);
                }
                catch (OperationCanceledException)
                {
                    prepared?.Dispose();
                    prepared = null;
                }
                catch
                {
                    prepared?.Dispose();
                    prepared = null;
                }
                finally
                {
                    PreparedVisualMeshProximityBubble? toDispose = null;
                    bool shouldNotifyUi = false;
                    lock (visualBubbleAsyncLock)
                    {
                        if (ReferenceEquals(visualBubbleBuildCts, cts))
                        {
                            visualBubbleBuildCts = null;
                            visualBubbleBuildInFlight = false;
                        }

                        if (prepared != null && buildGen == visualBubbleBuildGeneration && !cts.IsCancellationRequested)
                        {
                            toDispose = pendingPreparedVisualBubble;
                            pendingPreparedVisualBubble = prepared;
                            pendingPreparedVisualBubbleTargetIndex = targetIndex;
                            pendingVisualBubbleInvalidatesGround = invalidatesGround;
                            hasPendingPreparedVisualBubble = true;
                            prepared = null;
                            shouldNotifyUi = true;
                        }
                        else
                        {
                            toDispose = prepared;
                            prepared = null;
                        }
                    }

                    toDispose?.Dispose();
                    cts.Dispose();

                    if (shouldNotifyUi)
                    {
                        try
                        {
                            Dispatcher.UIThread.Post(ApplyPendingVisualMeshBubbleFromDispatcher, DispatcherPriority.Render);
                        }
                        catch
                        {
                            // Headless or shutdown fallback: next timer tick or teardown cleans up pendingPreparedVisualBubble.
                        }
                    }
                }
            });
        }

        private void UpdateWalkVisualMeshBubbleIfNeeded(
            Scene3DPreviewSnapshot? snapshot,
            Scene3DPreviewViewModel? vm,
            System.Numerics.Vector3? centerOverride = null,
            bool allowAsync = false,
            bool allowAsyncInitialBuild = false)
        {
            var index = sceneColliderIndex;
            if (index == null || index.IsDisposed || snapshot == null || vm == null)
            {
                return;
            }

            // Apply any completed background bubble atomically in O(1) before checking whether another build is needed.
            if (hasPendingPreparedVisualBubble)
            {
                TryApplyPendingVisualMeshBubbleOnUiThread(vm);
            }

            bool wantBubble = vm.CanUseWalkMode && vm.IsWalkModeEnabled && vm.UseVisualMeshColliders;
            if (!wantBubble)
            {
                CancelAndDisposePendingVisualMeshBubbleBuild();
                if (index.HasVisualMeshProximityBubble)
                {
                    index.ClearVisualMeshProximityBubble();
                    sceneWalkController.InvalidateGroundSupport();
                    if (vm.CanUseWalkMode && vm.IsWalkModeEnabled)
                    {
                        EnsureSceneFlyTimerRunning();
                    }
                }
                return;
            }

            if (vm.HasAllLayersHidden)
            {
                CancelAndDisposePendingVisualMeshBubbleBuild();
                if (index.HasVisualMeshProximityBubble)
                {
                    index.ClearVisualMeshProximityBubble();
                    sceneWalkController.InvalidateGroundSupport();
                    EnsureSceneFlyTimerRunning();
                }
                return;
            }

            var bubbleCenter = centerOverride ?? sceneWalkController.FeetPosition;

            // Fast 0 B/tick steady-state check while avatar remains within 16 m of current 48 m bubble center.
            if (!index.NeedsVisualMeshBubbleUpdate(
                    snapshot,
                    bubbleCenter,
                    Scene3DColliderIndex.DefaultVisualMeshBubbleRecenterThreshold,
                    vm.ShowInactiveObjects,
                    vm.VisibleLayerMask))
            {
                return;
            }

            // During active Walk Mode, stream both initial and recentered 48 m bubbles on a single-flight
            // background worker so scene switches and 60 FPS navigation never hitch the UI thread.
            bool useAsyncInitial = allowAsyncInitialBuild && ShouldUseAsyncWalkColliderBuild(allowAsync);
            bool useAsyncRecenter = allowAsync && centerOverride == null && index.HasVisualMeshProximityBubble;
            if (useAsyncInitial || useAsyncRecenter)
            {
                if (visualBubbleBuildInFlight)
                {
                    return;
                }

                var targetCenter = bubbleCenter;
                if (useAsyncRecenter && !useAsyncInitial)
                {
                    var horizVel = sceneWalkController.Velocity;
                    horizVel.Y = 0f;
                    float horizSpeedSq = horizVel.LengthSquared();
                    if (horizSpeedSq > 0.25f)
                    {
                        float horizSpeed = MathF.Sqrt(horizSpeedSq);
                        float leadDist = MathF.Min(horizSpeed * 0.75f, 6.0f);
                        targetCenter += horizVel * (leadDist / horizSpeed);
                    }
                }

                StartAsyncVisualMeshBubbleBuild(
                    index,
                    snapshot,
                    targetCenter,
                    vm.ShowInactiveObjects,
                    vm.VisibleLayerMask,
                    invalidatesGround: !index.HasVisualMeshProximityBubble);
                return;
            }

            CancelAndDisposePendingVisualMeshBubbleBuild();

            var occArr = sceneOccluderMeshes;
            IReadOnlyDictionary<int, Scene3DOccluderMesh>? occMap = occArr != null
                ? new SceneOccluderArrayDictionary(occArr)
                : null;

            using var resolveScope = BeginScene3DLazyResolveScopeOrFallback(System.Threading.CancellationToken.None);
            if (index.UpdateVisualMeshProximityBubble(
                    snapshot,
                    bubbleCenter,
                    Scene3DColliderIndex.DefaultVisualMeshBubbleRadius,
                    Scene3DColliderIndex.DefaultVisualMeshBubbleRecenterThreshold,
                    occMap,
                    resolveMesh: resolveScope.ResolveMesh,
                    includeInactive: vm.ShowInactiveObjects,
                    layerMask: vm.VisibleLayerMask,
                    resolveTerrainData: resolveScope.ResolveTerrainData))
            {
                sceneWalkController.InvalidateGroundSupport();
                EnsureSceneFlyTimerRunning();
            }
        }

        private void ReleaseSceneColliderIndex()
        {
            CancelAndDisposePendingColliderIndexBuild();
            CancelAndDisposePendingVisualMeshBubbleBuild();
            if (sceneColliderIndex != null)
            {
                sceneColliderIndex.Dispose();
                sceneColliderIndex = null;
            }
            sceneColliderIndexSnapshot = null;
            sceneColliderIndexUsedVisualFallback = false;
            sceneColliderIndexSkippedNativeColliders = false;
        }

        private void ReleaseWalkAndOverlayCpuResources(bool preserveWalkCharacter = false)
        {
            walkModeWasActive = false;
            walkStatusInitialized = false;
            walkStatusLastColliderCount = -1;
            walkStatusLastVisualBubbleCount = -1;
            ReleaseWalkMouseLookLock(pauseHover: false);
            if (!preserveWalkCharacter)
            {
                ReleaseSceneWalkCharacterCpuResources();
            }
            ReleaseSceneColliderIndex();
            if (sceneSpatialOverlayBuffer != null)
            {
                sceneSpatialOverlayBuffer.Dispose();
                sceneSpatialOverlayBuffer = null;
            }
            sceneSpatialOverlayBuiltFlags = Scene3DSpatialOverlayFlags.None;
            sceneSpatialOverlayBuiltSnapshot = null;
            sceneSpatialOverlayDirty = false;
        }

        private void SyncWalkModeStateFromViewModel(Scene3DPreviewViewModel vm)
        {
            bool walkNow = vm.CanUseWalkMode && vm.IsWalkModeEnabled;

            // Update capsule & camera config unconditionally (pure value-type writes, zero allocs)
            bool prevThirdPerson = sceneWalkController.IsThirdPerson;
            int prevWalkAssetId = sceneWalkCharacterInstanceId;
            bool prevWalkWasRigged = HasActiveAnimatedWalkCharacter;
            ref var cfg = ref sceneWalkController.Config;
            cfg.Height = (float)vm.WalkCapsuleHeight;
            cfg.Radius = (float)vm.WalkCapsuleRadius;
            cfg.WalkSpeed = (float)vm.WalkMoveSpeed;
            cfg.StepOffset = (float)vm.WalkStepOffset;
            sceneWalkController.IsThirdPerson = vm.IsThirdPersonWalkCamera;
            SyncWalkAvatarModeFromViewModel(vm);
            bool walkAvatarOrPerspectiveChanged = prevThirdPerson != sceneWalkController.IsThirdPerson
                || prevWalkAssetId != sceneWalkCharacterInstanceId
                || prevWalkWasRigged != HasActiveAnimatedWalkCharacter
                || (walkNow && sceneWalkController.IsThirdPerson && ShouldUseRiggedWalkCharacter() && !HasActiveAnimatedWalkCharacter && !WalkAvatarLoadFailed);

            int colliderSettingsHash = HashCode.Combine(
                vm.ShowInactiveObjects,
                vm.ShowTriggers,
                vm.VisibleLayerMask,
                vm.HasAllLayersHidden,
                vm.UseVisualMeshColliders,
                vm.WalkUseVisualMeshFallback,
                vm.WalkCapsuleHeight,
                HashCode.Combine(vm.WalkCapsuleRadius, vm.WalkStepOffset));

            if (walkNow && !walkModeWasActive)
            {
                walkModeWasActive = true;
                lastWalkColliderSettingsHash = colliderSettingsHash;
                walkStatusInitialized = false;
                walkStatusLastVisualBubbleCount = -1;
                ReleaseWalkMouseLookLock(pauseHover: false);
                walkHoverLookInitialized = false;

                if (!vm.IsFreeCameraEnabled)
                {
                    Scene3DWalkController.SyncFreeCameraFromOrbit(
                        NavigationCamera,
                        NavigationOrbit.Target,
                        NavigationOrbit.Yaw,
                        NavigationOrbit.Pitch,
                        NavigationOrbit.Distance);
                }
                EnsureWalkColliderIndexIfNeeded(activeSceneSnapshot, vm, allowAsync: true, initialBubbleCenter: NavigationCamera.Position);
                if (sceneColliderIndex != null)
                {
                    UpdateWalkVisualMeshBubbleIfNeeded(activeSceneSnapshot, vm, centerOverride: NavigationCamera.Position, allowAsync: true, allowAsyncInitialBuild: true);
                }
                var filter = GetActiveWalkColliderFilter();
                sceneWalkController.SyncFromFreeCamera(NavigationCamera, sceneColliderIndex, filter, snapToGroundIfWithinProbe: false);
                sceneWalkController.ComputeCameraPose(sceneColliderIndex, filter, out var eye, out _, out _);
                UpdateWalkCharacterAnimationAndFootIk(0f, notify: false);
                vm.UpdateCameraReadout(eye);
                UpdateWalkStatusReadout(vm);
                // Always start physics loop on Walk Mode entry so gravity and ground-support settle
                // take effect immediately without requiring WASD input!
                EnsureSceneFlyTimerRunning();
                RefreshScene3DShaderCameraNow();
            }
            else if (!walkNow && walkModeWasActive)
            {
                walkModeWasActive = false;
                lastWalkColliderSettingsHash = 0;
                walkStatusInitialized = false;
                walkStatusLastColliderCount = -1;
                walkStatusLastVisualBubbleCount = -1;
                ReleaseWalkMouseLookLock(pauseHover: false);
                var filter = GetActiveWalkColliderFilter();
                sceneWalkController.SyncToFreeCamera(NavigationCamera, sceneColliderIndex, filter);
                if (!vm.IsFreeCameraEnabled)
                {
                    float desiredOrbitDist = sceneWalkController.IsThirdPerson
                        ? MathF.Max(0.5f, sceneWalkController.CurrentSpringArmDistance)
                        : NavigationOrbit.Distance;
                    Scene3DWalkController.SyncOrbitFromFreeCamera(
                        NavigationCamera,
                        desiredOrbitDist,
                        out var orbitTarget,
                        out float orbitYaw,
                        out float orbitPitch,
                        out float orbitDist);
                    NavigationOrbit.Target = orbitTarget;
                    NavigationOrbit.Yaw = orbitYaw;
                    NavigationOrbit.Pitch = orbitPitch;
                    NavigationOrbit.Distance = orbitDist;
                }
                StopSceneFlyTimer();
                vm.UpdateCameraReadout(NavigationCamera.Position);
                vm.UpdateWalkStatus(string.Empty);
                ReleaseSceneWalkCharacterCpuResources();
                pendingReleaseWalkAvatarGlBuffers = true;
                CancelAndDisposePendingVisualMeshBubbleBuild();
                sceneColliderIndex?.ClearVisualMeshProximityBubble();
                if ((ResolveEffectiveSpatialOverlayFlags(vm) & Scene3DSpatialOverlayFlags.Colliders) == 0)
                {
                    ReleaseSceneColliderIndex();
                }
                RefreshScene3DShaderCameraNow();
            }
            else if (walkNow)
            {
                bool colliderSettingsChanged = lastWalkColliderSettingsHash != colliderSettingsHash;
                lastWalkColliderSettingsHash = colliderSettingsHash;
                if (colliderSettingsChanged)
                {
                    EnsureWalkColliderIndexIfNeeded(activeSceneSnapshot, vm, allowAsync: true, initialBubbleCenter: sceneWalkController.FeetPosition);
                    if (sceneColliderIndex != null)
                    {
                        UpdateWalkVisualMeshBubbleIfNeeded(activeSceneSnapshot, vm, allowAsync: true, allowAsyncInitialBuild: true);
                    }
                    UpdateWalkCharacterAnimationAndFootIk(0f, notify: false);
                    // Re-verify gravity & ground support whenever layers, triggers, inactive, or visual-mesh settings change.
                    sceneWalkController.InvalidateGroundSupport();
                    EnsureSceneFlyTimerRunning();
                }
                else if (walkAvatarOrPerspectiveChanged)
                {
                    UpdateWalkCharacterAnimationAndFootIk(0f, notify: false);
                    if (sceneWalkController.IsThirdPerson && ShouldUseRiggedWalkCharacter() && !WalkAvatarLoadFailed)
                    {
                        EnsureSceneFlyTimerRunning();
                    }
                }
                UpdateWalkStatusReadout(vm);
            }
        }

        private void SyncSpatialOverlayStateFromViewModel(Scene3DPreviewViewModel vm)
        {
            var flags = ResolveEffectiveSpatialOverlayFlags(vm);
            if (flags == Scene3DSpatialOverlayFlags.None)
            {
                if (sceneSpatialOverlayBuffer != null)
                {
                    sceneSpatialOverlayBuffer.Dispose();
                    sceneSpatialOverlayBuffer = null;
                }
                sceneSpatialOverlayBuiltFlags = Scene3DSpatialOverlayFlags.None;
                sceneSpatialOverlayBuiltSnapshot = null;
                sceneSpatialOverlayDirty = false;
                pendingReleaseOverlayGlBuffers = true;
                if (!walkModeWasActive)
                {
                    ReleaseSceneColliderIndex();
                }
                return;
            }

            if ((flags & Scene3DSpatialOverlayFlags.Colliders) != 0)
            {
                EnsureWalkColliderIndexIfNeeded(activeSceneSnapshot, vm, allowAsync: true);
            }
            else if (!walkModeWasActive)
            {
                ReleaseSceneColliderIndex();
            }

            if (sceneSpatialOverlayBuiltFlags != flags
                || !ReferenceEquals(sceneSpatialOverlayBuiltSnapshot, activeSceneSnapshot)
                || sceneSpatialOverlayBuiltTriggers != vm.ShowTriggers
                || sceneSpatialOverlayBuiltInactive != vm.ShowInactiveObjects
                || sceneSpatialOverlayBuiltLayerMask != vm.VisibleLayerMask
                || sceneSpatialOverlayBuiltRejectAllLayers != vm.HasAllLayersHidden)
            {
                sceneSpatialOverlayDirty = true;
            }
        }

        internal void StepWalkControllerFromTimer(
            float dt,
            float fwd,
            float right,
            bool jumpPressed,
            bool jumpHeld,
            bool sprintHeld,
            bool slowHeld,
            bool deferLiveUpdateToHost = false)
        {
            var vm = activeSceneViewModel;
            if (!IsWalkModeActive || vm == null)
            {
                return;
            }

            EnsureWalkColliderIndexIfNeeded(activeSceneSnapshot, vm, allowAsync: true);
            UpdateWalkVisualMeshBubbleIfNeeded(activeSceneSnapshot, vm, allowAsync: true, allowAsyncInitialBuild: true);
            var filter = GetActiveWalkColliderFilter();
            if (IsWalkColliderPreparationPending)
            {
                // Pause walk gravity while initial colliders / visual-mesh bubble are building off the UI thread.
                sceneWalkController.ComputeCameraPose(sceneColliderIndex, filter, out var pendingEye, out _, out _);
                vm.UpdateCameraReadout(pendingEye);
                UpdateWalkStatusReadout(vm);
                return;
            }
            var input = new WalkInputState(fwd, right, jumpPressed, jumpHeld, sprintHeld, slowHeld);
            sceneWalkController.Step(sceneColliderIndex, in input, dt, filter);
            UpdateWalkCharacterAnimationAndFootIk(dt, notify: false);
            sceneWalkController.ComputeCameraPose(sceneColliderIndex, filter, out var eye, out _, out _);
            vm.UpdateCameraReadout(eye);
            UpdateWalkStatusReadout(vm);
            NotifySceneCameraMoved(deferLiveUpdateToHost: deferLiveUpdateToHost);
            RequestOpenGlFrameIfNeeded();
        }

        internal void ToggleWalkPerspectiveFromShortcut()
        {
            var vm = activeSceneViewModel;
            if (!IsWalkModeActive || vm == null) return;
            vm.IsThirdPersonWalkCamera = !vm.IsThirdPersonWalkCamera;
        }

        private void UpdateWalkStatusReadout(Scene3DPreviewViewModel vm)
        {
            if (!vm.IsWalkModeEnabled) return;
            int colCount = sceneColliderIndex?.ColliderCount ?? 0;
            int visCount = sceneColliderIndex?.VisualMeshBubbleColliderCount ?? 0;
            bool visualOnly = vm.UseVisualMeshColliders;
            bool grounded = sceneWalkController.IsGrounded;
            bool steep = sceneWalkController.IsOnTooSteepSlope;
            bool isThird = sceneWalkController.IsThirdPerson;
            bool mouseLocked = walkMouseLookLocked;
            bool mousePaused = walkMouseLookPausedByEsc;
            if (walkStatusInitialized
                && walkStatusLastThirdPerson == isThird
                && walkStatusLastGrounded == grounded
                && walkStatusLastSteepSlope == steep
                && walkStatusLastVisualOnly == visualOnly
                && walkStatusLastMouseLookLocked == mouseLocked
                && walkStatusLastMouseLookPaused == mousePaused
                && walkStatusLastColliderCount == colCount
                && walkStatusLastVisualBubbleCount == visCount)
            {
                return;
            }

            walkStatusInitialized = true;
            walkStatusLastThirdPerson = isThird;
            walkStatusLastGrounded = grounded;
            walkStatusLastSteepSlope = steep;
            walkStatusLastVisualOnly = visualOnly;
            walkStatusLastMouseLookLocked = mouseLocked;
            walkStatusLastMouseLookPaused = mousePaused;
            walkStatusLastColliderCount = colCount;
            walkStatusLastVisualBubbleCount = visCount;
            string ground = grounded ? "Grounded" : (steep ? "Sliding" : "Air");
            string persp = isThird ? "3rd" : "1st";
            string colLabel = visualOnly
                ? $"{visCount} vis meshes (only)"
                : $"{colCount} colliders";
            string lookLabel = mouseLocked
                ? "360° Look (Esc)"
                : (mousePaused ? "Cursor Free (Click=Look)" : "Mouse Look (Click=360°)");
            string customErr = vm.WalkAvatarMode == Scene3DWalkAvatarMode.CustomGlb && !string.IsNullOrEmpty(vm.CustomWalkAvatarError)
                ? $" · Custom avatar failed ({vm.CustomWalkAvatarError})"
                : string.Empty;
            vm.UpdateWalkStatus($"Walk ({persp}) · {ground} · {colLabel} · {lookLabel}{customErr}");
        }

        private void EnsureSceneOverlayLinesShaderReady()
        {
            if (pgmSceneOverlayLinesID != 0 || sceneOverlayLinesCompileAttempted)
            {
                return;
            }

            sceneOverlayLinesCompileAttempted = true;
            try
            {
                string glslVersion = isGles ? "#version 300 es" : "#version 330 core";
                string precision = isGles ? "precision mediump float;" : "";
                pgmSceneOverlayLinesID = CreateShaderProgram(
                    glslVersion,
                    precision,
                    vsSceneOverlayLinesSource,
                    fsSceneOverlayLinesSource,
                    nameof(pgmSceneOverlayLinesID));
                uniformViewMatrixSceneOverlay = GL.GetUniformLocation(pgmSceneOverlayLinesID, "viewMatrix");
                uniformProjMatrixSceneOverlay = GL.GetUniformLocation(pgmSceneOverlayLinesID, "projMatrix");
            }
            catch
            {
                pgmSceneOverlayLinesID = 0;
            }
        }

        private void EnsureSceneWalkAvatarShaderReady()
        {
            if (pgmSceneWalkAvatarID != 0 || sceneWalkAvatarCompileAttempted)
            {
                return;
            }

            sceneWalkAvatarCompileAttempted = true;
            try
            {
                string glslVersion = isGles ? "#version 300 es" : "#version 330 core";
                string precision = isGles ? "precision mediump float;" : "";
                pgmSceneWalkAvatarID = CreateShaderProgram(
                    glslVersion,
                    precision,
                    vsSceneWalkAvatarSource,
                    fsSceneWalkAvatarSource,
                    nameof(pgmSceneWalkAvatarID));
                uniformModelMatrixWalkAvatar = GL.GetUniformLocation(pgmSceneWalkAvatarID, "modelMatrix");
                uniformViewMatrixWalkAvatar = GL.GetUniformLocation(pgmSceneWalkAvatarID, "viewMatrix");
                uniformProjMatrixWalkAvatar = GL.GetUniformLocation(pgmSceneWalkAvatarID, "projMatrix");
                uniformColorWalkAvatar = GL.GetUniformLocation(pgmSceneWalkAvatarID, "uColor");
            }
            catch
            {
                pgmSceneWalkAvatarID = 0;
            }
        }

        private void RenderScene3DSpatialOverlays(
            Scene3DPreviewSnapshot snapshot,
            Scene3DPreviewViewModel vm,
            ref Matrix4 glView,
            ref Matrix4 glProj)
        {
            var flags = ResolveEffectiveSpatialOverlayFlags(vm);
            if (flags == Scene3DSpatialOverlayFlags.None)
            {
                return;
            }

            bool needRebuild = sceneSpatialOverlayBuffer == null
                || sceneSpatialOverlayDirty
                || sceneSpatialOverlayBuiltFlags != flags
                || !ReferenceEquals(sceneSpatialOverlayBuiltSnapshot, snapshot)
                || sceneSpatialOverlayBuiltTriggers != vm.ShowTriggers
                || sceneSpatialOverlayBuiltInactive != vm.ShowInactiveObjects
                || sceneSpatialOverlayBuiltLayerMask != vm.VisibleLayerMask
                || sceneSpatialOverlayBuiltRejectAllLayers != vm.HasAllLayersHidden;

            if (needRebuild)
            {
                if ((flags & Scene3DSpatialOverlayFlags.Colliders) != 0)
                {
                    EnsureWalkColliderIndexIfNeeded(snapshot, vm);
                }

                sceneSpatialOverlayBuffer ??= new Scene3DSpatialOverlayBuffer();
                sceneSpatialOverlayBuffer.Build(
                    flags,
                    snapshot,
                    sceneColliderIndex,
                    includeTriggerColliders: vm.ShowTriggers,
                    includeInactiveColliders: vm.ShowInactiveObjects,
                    visibleLayerMask: vm.VisibleLayerMask,
                    rejectAllLayers: vm.HasAllLayersHidden);

                sceneSpatialOverlayBuiltFlags = flags;
                sceneSpatialOverlayBuiltSnapshot = snapshot;
                sceneSpatialOverlayBuiltTriggers = vm.ShowTriggers;
                sceneSpatialOverlayBuiltInactive = vm.ShowInactiveObjects;
                sceneSpatialOverlayBuiltLayerMask = vm.VisibleLayerMask;
                sceneSpatialOverlayBuiltRejectAllLayers = vm.HasAllLayersHidden;
                sceneSpatialOverlayDirty = false;
                sceneOverlayLinesUploadedVertexCount = -1;
            }

            if (sceneSpatialOverlayBuffer == null || sceneSpatialOverlayBuffer.IsEmpty)
            {
                return;
            }

            EnsureSceneOverlayLinesShaderReady();
            if (pgmSceneOverlayLinesID == 0)
            {
                return;
            }

            if (sceneOverlayLinesVao == 0)
            {
                sceneOverlayLinesVao = GL.GenVertexArray();
                sceneOverlayLinesVbo = GL.GenBuffer();
                GL.BindVertexArray(sceneOverlayLinesVao);
                GL.BindBuffer(BufferTarget.ArrayBuffer, sceneOverlayLinesVbo);
                int strideBytes = Scene3DSpatialOverlayBuffer.VertexFloatStride * sizeof(float);
                GL.EnableVertexAttribArray(0);
                GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, strideBytes, 0);
                GL.EnableVertexAttribArray(1);
                GL.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, strideBytes, 3 * sizeof(float));
                sceneOverlayLinesVboCapacityFloats = 0;
            }
            else
            {
                GL.BindVertexArray(sceneOverlayLinesVao);
                GL.BindBuffer(BufferTarget.ArrayBuffer, sceneOverlayLinesVbo);
            }

            if (sceneOverlayLinesUploadedVertexCount != sceneSpatialOverlayBuffer.VertexCount)
            {
                var span = sceneSpatialOverlayBuffer.VertexData;
                unsafe
                {
                    fixed (float* ptr = span)
                    {
                        if (span.Length > sceneOverlayLinesVboCapacityFloats)
                        {
                            GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(span.Length * sizeof(float)), (IntPtr)ptr, BufferUsageHint.DynamicDraw);
                            sceneOverlayLinesVboCapacityFloats = span.Length;
                        }
                        else
                        {
                            GL.BufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, (IntPtr)(span.Length * sizeof(float)), (IntPtr)ptr);
                        }
                    }
                }
                sceneOverlayLinesUploadedVertexCount = sceneSpatialOverlayBuffer.VertexCount;
            }

            GL.UseProgram(pgmSceneOverlayLinesID);
            if (uniformViewMatrixSceneOverlay >= 0) GL.UniformMatrix4(uniformViewMatrixSceneOverlay, false, ref glView);
            if (uniformProjMatrixSceneOverlay >= 0) GL.UniformMatrix4(uniformProjMatrixSceneOverlay, false, ref glProj);

            GL.Enable(EnableCap.DepthTest);
            GL.DepthMask(false);
            GL.DrawArrays(PrimitiveType.Lines, 0, sceneOverlayLinesUploadedVertexCount);
            GL.DepthMask(true);
            GL.BindVertexArray(0);
        }

        private void RenderScene3DWalkAvatar(
            ref Matrix4 glView,
            ref Matrix4 glProj,
            System.Numerics.Vector3 cameraPos,
            Scene3DShaderFrame? sceneShaderFrame = null,
            bool unifiedPresented = false)
        {
            if (UsesNativeWalkAvatar && TryGetNativeWalkAvatarState(out _, out _))
            {
                return;
            }

            // 1. Populate real OpenGL depth buffer in Shader View (Path A pixel depth or Path B zero-readback geometry)
            RenderWalkDepthOcclusionPrePass(sceneShaderFrame, unifiedPresented, ref glView, ref glProj, cameraPos);

            // 2. Render ground-aligned contact & blob shadow beneath the avatar before drawing the avatar body
            RenderScene3DWalkContactShadow(ref glView, ref glProj);

            // 3. Draw animated / custom .glb character, or fall back cleanly to procedural capsule
            if (TryRenderScene3DWalkCharacter(ref glView, ref glProj, cameraPos))
            {
                return;
            }

            EnsureSceneWalkAvatarShaderReady();
            if (pgmSceneWalkAvatarID == 0)
            {
                return;
            }

            var visual = sceneWalkController.AvatarVisual;
            ref readonly var cfg = ref sceneWalkController.Config;
            visual.EnsureDimensions(cfg.SafeRadius(), cfg.SafeHeight());

            if (sceneWalkAvatarVao == 0 || sceneWalkAvatarUploadedVersion != visual.GeometryVersion)
            {
                if (sceneWalkAvatarVao == 0)
                {
                    sceneWalkAvatarVao = GL.GenVertexArray();
                    sceneWalkAvatarVbo = GL.GenBuffer();
                    sceneWalkAvatarEbo = GL.GenBuffer();
                }

                GL.BindVertexArray(sceneWalkAvatarVao);
                GL.BindBuffer(BufferTarget.ArrayBuffer, sceneWalkAvatarVbo);
                var verts = visual.InterleavedPositionsAndNormals;
                unsafe
                {
                    fixed (float* vPtr = verts)
                    {
                        GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(verts.Length * sizeof(float)), (IntPtr)vPtr, BufferUsageHint.StaticDraw);
                    }
                }
                GL.EnableVertexAttribArray(0);
                GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 6 * sizeof(float), 0);
                GL.EnableVertexAttribArray(1);
                GL.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, 6 * sizeof(float), 3 * sizeof(float));

                GL.BindBuffer(BufferTarget.ElementArrayBuffer, sceneWalkAvatarEbo);
                var indices = visual.TriangleIndices;
                unsafe
                {
                    fixed (int* iPtr = indices)
                    {
                        GL.BufferData(BufferTarget.ElementArrayBuffer, (IntPtr)(indices.Length * sizeof(int)), (IntPtr)iPtr, BufferUsageHint.StaticDraw);
                    }
                }
                sceneWalkAvatarIndexCount = indices.Length;
                sceneWalkAvatarUploadedVersion = visual.GeometryVersion;
            }
            else
            {
                GL.BindVertexArray(sceneWalkAvatarVao);
            }

            if (sceneWalkAvatarIndexCount <= 0)
            {
                GL.BindVertexArray(0);
                return;
            }

            var glModel = ToOpenTkMatrix(sceneWalkController.ComputeAvatarWorldMatrix());
            GL.UseProgram(pgmSceneWalkAvatarID);
            if (uniformModelMatrixWalkAvatar >= 0) GL.UniformMatrix4(uniformModelMatrixWalkAvatar, false, ref glModel);
            if (uniformViewMatrixWalkAvatar >= 0) GL.UniformMatrix4(uniformViewMatrixWalkAvatar, false, ref glView);
            if (uniformProjMatrixWalkAvatar >= 0) GL.UniformMatrix4(uniformProjMatrixWalkAvatar, false, ref glProj);
            if (uniformColorWalkAvatar >= 0)
            {
                if (sceneWalkController.IsGrounded)
                {
                    GL.Uniform3(uniformColorWalkAvatar, 0.28f, 0.78f, 0.96f);
                }
                else
                {
                    GL.Uniform3(uniformColorWalkAvatar, 0.96f, 0.72f, 0.28f);
                }
            }

            GL.Enable(EnableCap.DepthTest);
            GL.DepthMask(true);
            GL.Enable(EnableCap.CullFace);
            GL.CullFace(CullFaceMode.Back);
            GL.FrontFace(FrontFaceDirection.Ccw);
            GL.DrawElements(PrimitiveType.Triangles, sceneWalkAvatarIndexCount, DrawElementsType.UnsignedInt, IntPtr.Zero);
            GL.Disable(EnableCap.CullFace);
            GL.BindVertexArray(0);
        }

        private void EnsureMeshDebugAttributeVboForMesh(
            Scene3DPreviewSnapshot snapshot,
            int meshIndex,
            SceneUniqueGpuMesh gpuMesh,
            Scene3DMeshDebugMode mode)
        {
            if (gpuMesh.DebugAttrPopulated && gpuMesh.DebugAttrMode == mode)
            {
                return;
            }

            // Release any prior debug attribute VBO if switching modes
            if (gpuMesh.DebugAttrVbo != 0)
            {
                GL.BindVertexArray(gpuMesh.Vao);
                GL.DisableVertexAttribArray(3);
                GL.DeleteBuffer(gpuMesh.DebugAttrVbo);
                gpuMesh.DebugAttrVbo = 0;
            }

            gpuMesh.DebugAttrMode = mode;
            gpuMesh.DebugAttrPopulated = true;

            if ((uint)meshIndex >= (uint)snapshot.UniqueMeshes.Count)
            {
                return;
            }

            var unique = snapshot.UniqueMeshes[meshIndex];
            var srcMesh = unique.SourceMesh ?? Scene3DResolveMeshForDebug?.Invoke(unique);
            if (srcMesh == null)
            {
                return;
            }

            using var debugBuf = mode == Scene3DMeshDebugMode.Tangents
                ? Scene3DMeshDebugAttributeBuffer.TryBuildTangentsFromUnityMesh(srcMesh, unique.FirstSubMesh, unique.SubMeshCount, gpuMesh.VertexCount)
                : Scene3DMeshDebugAttributeBuffer.TryBuildBoneWeightsFromUnityMesh(srcMesh, unique.FirstSubMesh, unique.SubMeshCount, gpuMesh.VertexCount);
            if (debugBuf == null || !debugBuf.IsValid || debugBuf.VertexCount != gpuMesh.VertexCount)
            {
                return;
            }

            int attrVbo = GL.GenBuffer();
            GL.BindVertexArray(gpuMesh.Vao);
            GL.BindBuffer(BufferTarget.ArrayBuffer, attrVbo);
            var vals = debugBuf.Values;
            unsafe
            {
                fixed (float* ptr = vals)
                {
                    GL.BufferData(BufferTarget.ArrayBuffer, (IntPtr)(vals.Length * sizeof(float)), (IntPtr)ptr, BufferUsageHint.StaticDraw);
                }
            }
            GL.EnableVertexAttribArray(3);
            GL.VertexAttribPointer(3, 4, VertexAttribPointerType.Float, false, 4 * sizeof(float), 0);
            GL.VertexAttribDivisor(3, 0);
            gpuMesh.DebugAttrVbo = attrVbo;
        }

        private void ReleaseSceneMeshDebugAttributeVbos()
        {
            var meshes = sceneUniqueGpuMeshes;
            if (meshes == null) return;
            for (int i = 0; i < meshes.Length; i++)
            {
                var m = meshes[i];
                if (m == null) continue;
                if (m.DebugAttrVbo != 0)
                {
                    if (m.Vao != 0)
                    {
                        GL.BindVertexArray(m.Vao);
                        GL.DisableVertexAttribArray(3);
                    }
                    GL.DeleteBuffer(m.DebugAttrVbo);
                    m.DebugAttrVbo = 0;
                }
                m.DebugAttrPopulated = false;
                m.DebugAttrMode = Scene3DMeshDebugMode.None;
            }
            GL.BindVertexArray(0);
        }

        private void ReleaseSceneOverlayLineGlBuffers()
        {
            if (sceneOverlayLinesVao != 0)
            {
                GL.DeleteVertexArray(sceneOverlayLinesVao);
                sceneOverlayLinesVao = 0;
            }
            if (sceneOverlayLinesVbo != 0)
            {
                GL.DeleteBuffer(sceneOverlayLinesVbo);
                sceneOverlayLinesVbo = 0;
            }
            sceneOverlayLinesVboCapacityFloats = 0;
            sceneOverlayLinesUploadedVertexCount = 0;
        }

        private void ReleaseSceneWalkAvatarGlBuffers()
        {
            ReleaseSceneWalkCharacterGlResources();
            if (sceneWalkAvatarVao != 0)
            {
                GL.DeleteVertexArray(sceneWalkAvatarVao);
                sceneWalkAvatarVao = 0;
            }
            if (sceneWalkAvatarVbo != 0)
            {
                GL.DeleteBuffer(sceneWalkAvatarVbo);
                sceneWalkAvatarVbo = 0;
            }
            if (sceneWalkAvatarEbo != 0)
            {
                GL.DeleteBuffer(sceneWalkAvatarEbo);
                sceneWalkAvatarEbo = 0;
            }
            sceneWalkAvatarIndexCount = 0;
            sceneWalkAvatarUploadedVersion = -1;
        }

        private void CleanupSceneWalkAndOverlayGlResources()
        {
            ReleaseSceneOverlayLineGlBuffers();
            DeleteProgramIfCreated(ref pgmSceneOverlayLinesID);
            sceneOverlayLinesCompileAttempted = false;

            ReleaseSceneWalkAvatarGlBuffers();
            DeleteProgramIfCreated(ref pgmSceneWalkAvatarID);
            sceneWalkAvatarCompileAttempted = false;
            CleanupSceneWalkCharacterAndDepthPrograms();
        }
    }
}
