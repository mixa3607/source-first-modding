Shader "Corpus/09_PixelShaderUav"
{
    Properties
    {
        _Color ("Color", Color) = (0.8, 0.4, 0.2, 1.0)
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

            RWStructuredBuffer<float4> _OutUav : register(u1);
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

            float4 frag(v2f i) : SV_Target0
            {
                float4 col = float4(i.uv.x, i.uv.y, 0.5, 1.0) * _Color;
                uint px = (uint)i.pos.x;
                uint py = (uint)i.pos.y;
                if (px < 16u && py < 16u)
                {
                    _OutUav[py * 16u + px] = col;
                }
                return col;
            }
            ENDCG
        }
    }
}
