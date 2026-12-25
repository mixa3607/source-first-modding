Shader "Corpus/04_HlslProgram_SM50_GatherSample"
{
    Properties
    {
        _Slice ("Array Slice", Float) = 1.0
    }
    SubShader
    {
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0

            float4x4 unity_ObjectToWorld;
            float4x4 unity_MatrixVP;
            float _Slice;
            Texture2DArray _TexArr;
            SamplerState sampler_TexArr;

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
                float4 color : COLOR;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                sample float4 uvCol : TEXCOORD0;
            };

            v2f vert(appdata v)
            {
                v2f o;
                float4 wp = mul(unity_ObjectToWorld, v.vertex);
                o.pos = mul(unity_MatrixVP, wp);
                o.uvCol = float4(v.uv, v.color.rg);
                return o;
            }

            float4 frag(v2f i) : SV_Target
            {
                float4 g = _TexArr.Gather(sampler_TexArr, float3(i.uvCol.xy, floor(_Slice)));
                return float4(g.x * i.uvCol.z, g.y * i.uvCol.w, g.z, g.w);
            }
            ENDHLSL
        }
    }
}
