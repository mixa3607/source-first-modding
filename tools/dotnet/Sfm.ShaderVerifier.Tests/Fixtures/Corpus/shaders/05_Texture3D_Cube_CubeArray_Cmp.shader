Shader "Corpus/05_Texture3D_Cube_CubeArray_Cmp"
{
    Properties
    {
        _VolTex ("Volume", 3D) = "" {}
        _CubeTex ("Cubemap", Cube) = "" {}
        _CmpBias ("Shadow Bias", Range(0, 1)) = 0.5
    }
    SubShader
    {
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 4.5
            #include "UnityCG.cginc"

            Texture3D _VolTex;
            SamplerState sampler_VolTex;
            TextureCube _CubeTex;
            SamplerState sampler_CubeTex;
            TextureCubeArray _CubeArr;
            SamplerState sampler_CubeArr;
            Texture2D _ShadowMap;
            SamplerComparisonState sampler_ShadowMap;
            float _CmpBias;

            struct appdata
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv : TEXCOORD0;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                float3 dir : TEXCOORD1;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                o.dir = normalize(v.normal + float3(0.1, 0.2, 0.3));
                return o;
            }

            float4 frag(v2f i) : SV_Target
            {
                float3 d = normalize(i.dir);
                float4 vol = _VolTex.Sample(sampler_VolTex, float3(i.uv, 0.5));
                float4 cub = _CubeTex.Sample(sampler_CubeTex, d);
                float4 carr = _CubeArr.Sample(sampler_CubeArr, float4(d, 1.0));
                float cmp = _ShadowMap.SampleCmpLevelZero(sampler_ShadowMap, i.uv, _CmpBias);
                return (vol + cub + carr) * 0.25 + float4(cmp, cmp * 0.5, 0.25, 1.0) * 0.25;
            }
            ENDCG
        }
    }
}
