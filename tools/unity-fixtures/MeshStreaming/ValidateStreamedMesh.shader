Shader "Hidden/ValidateStreamedMesh"
{
    SubShader
    {
        Pass
        {
            Cull Off
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex Vert
            #pragma fragment Frag
            #include "UnityCG.cginc"
            struct Vertex { float4 p:POSITION; float3 n:NORMAL; float2 uv:TEXCOORD0; };
            struct Varying { float4 p:SV_POSITION; float3 n:TEXCOORD0; float3 world:TEXCOORD1; float2 uv:TEXCOORD2; };
            Varying Vert(Vertex v) {
                Varying o;
                o.p=UnityObjectToClipPos(v.p);
                o.n=UnityObjectToWorldNormal(v.n);
                o.world=mul(unity_ObjectToWorld,v.p).xyz;
                o.uv=v.uv;
                return o;
            }
            float4 Frag(Varying i) : SV_Target {
                float3 N = normalize(i.n);
                float k = saturate(0.6+dot(N,normalize(float3(-0.35,0.74,0.57)))*0.4);
                float2 uv=i.uv*8;
                float2 gridDist = abs(frac(uv-0.5)-0.5)/max(fwidth(uv),1e-4);
                float grid = 1-saturate(min(gridDist.x,gridDist.y));
                float3 color = lerp(float3(0.06,0.30,0.53),float3(0.15,0.76,0.62),saturate(0.2+i.uv.x*0.35+i.uv.y*0.45+i.world.y*.28));
                return float4(lerp(color*k, float3(.9,.95,.98),.23*grid),1);
            }
            ENDCG
        }
    }
}
