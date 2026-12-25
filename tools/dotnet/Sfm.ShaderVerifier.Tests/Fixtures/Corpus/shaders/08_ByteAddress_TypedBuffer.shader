Shader "Corpus/08_ByteAddress_TypedBuffer"
{
    Properties
    {
        _Gain ("Gain", Range(0.1, 2.0)) = 1.0
    }
    SubShader
    {
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            #include "UnityCG.cginc"

            ByteAddressBuffer _RawBuf;
            Buffer<float4> _FloatBuf;
            Buffer<uint> _UintBuf;
            float _Gain;

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                return o;
            }

            float4 frag(v2f i) : SV_Target
            {
                uint idx = (uint)(saturate(i.uv.x) * 31.0) + (uint)(saturate(i.uv.y) * 31.0) * 32u;
                float4 rawVal = asfloat(_RawBuf.Load4((idx & 63u) * 16u));
                float4 fltVal = _FloatBuf[idx & 255u];
                uint uVal = _UintBuf[idx & 255u];
                float uNorm = (float)(uVal & 255u) / 255.0;
                return (abs(rawVal) * 0.35 + fltVal * 0.45 + float4(uNorm, 1.0 - uNorm, 0.5, 1.0) * 0.2) * _Gain;
            }
            ENDCG
        }
    }
}
