Shader "Corpus/11_ClipNegative_And_AllDiscard"
{
    Properties
    {
        _ClipDist ("Clip Distance", Float) = 0.5
        _Cutout ("Cutout", Range(0, 1)) = 0.5
        _Color ("Color", Color) = (0.7, 0.8, 0.9, 1.0)
    }
    SubShader
    {
        // Pass 0: clipped in Default & ZeroFallback, visible via NegativeFallback
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            float _ClipDist;
            float _Cutout;
            float4 _Color;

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
                clip(-1.0 - _ClipDist - _Cutout);
                return float4(i.uv.x, i.uv.y, 0.75, 1.0) * _Color;
            }
            ENDCG
        }

        // Pass 1: NEG02_BrokenVS collapses vertices to (0,0,0,0) -> PSInvocations == 0 -> MUST FAIL!
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            float4 _Color;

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
                o.pos = float4(0.0, 0.0, 0.0, 0.0);
                o.uv = v.uv;
                return o;
            }

            float4 frag(v2f i) : SV_Target
            {
                clip(-1.0);
                return _Color;
            }
            ENDCG
        }
    }
}
