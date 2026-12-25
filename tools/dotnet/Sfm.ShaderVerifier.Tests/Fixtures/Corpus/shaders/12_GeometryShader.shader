Shader "Corpus/12_GeometryShader"
{
    Properties
    {
        _Expand ("Expand", Range(0.0, 0.25)) = 0.05
        _Color ("Color", Color) = (0.4, 0.8, 0.6, 1.0)
    }
    SubShader
    {
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma geometry geom
            #pragma fragment frag
            #pragma target 4.0
            #include "UnityCG.cginc"

            float _Expand;
            float4 _Color;

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
            };

            struct v2g
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
            };

            struct g2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                float layer : TEXCOORD1;
            };

            v2g vert(appdata v)
            {
                v2g o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                return o;
            }

            [maxvertexcount(6)]
            void geom(triangle v2g input[3], inout TriangleStream<g2f> stream)
            {
                [unroll]
                for (int i = 0; i < 3; i++)
                {
                    g2f o;
                    o.pos = input[i].pos;
                    o.uv = input[i].uv;
                    o.layer = 0.25;
                    stream.Append(o);
                }
                stream.RestartStrip();

                [unroll]
                for (int j = 0; j < 3; j++)
                {
                    g2f o;
                    o.pos = input[j].pos + float4(_Expand, -_Expand, 0.0, 0.0);
                    o.uv = input[j].uv * 0.8 + 0.1;
                    o.layer = 0.75;
                    stream.Append(o);
                }
                stream.RestartStrip();
            }

            float4 frag(g2f i) : SV_Target
            {
                return float4(i.uv.x, i.uv.y, i.layer, 1.0) * _Color;
            }
            ENDCG
        }
    }
}
