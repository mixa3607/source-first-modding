Shader "Corpus/10_VertexId_MRT_RTArray"
{
    Properties
    {
        _Tint ("Tint", Color) = (0.9, 0.6, 0.3, 1.0)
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

            float4 _Tint;

            struct v2g
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
            };

            struct g2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                uint rtIndex : SV_RenderTargetArrayIndex;
            };

            struct MrtOut
            {
                float4 rt0 : SV_Target0;
                float4 rt1 : SV_Target1;
                float4 rt2 : SV_Target2;
                float4 rt3 : SV_Target3;
            };

            v2g vert(uint vid : SV_VertexID)
            {
                v2g o;
                if (vid < 3u)
                {
                    float2 uv = float2((vid << 1) & 2, vid & 2);
                    o.pos = float4(uv * 2.0 - 1.0, 0.5, 1.0);
                    o.uv = uv;
                }
                else
                {
                    o.pos = float4(0.0, 0.0, 0.0, 0.0);
                    o.uv = float2(0.0, 0.0);
                }
                return o;
            }

            [maxvertexcount(3)]
            void geom(triangle v2g input[3], inout TriangleStream<g2f> stream)
            {
                [unroll]
                for (int i = 0; i < 3; i++)
                {
                    g2f o;
                    o.pos = input[i].pos;
                    o.uv = input[i].uv;
                    o.rtIndex = 0u;
                    stream.Append(o);
                }
                stream.RestartStrip();
            }

            MrtOut frag(g2f i)
            {
                MrtOut o;
                float sliceBias = (float)i.rtIndex * 0.1;
                o.rt0 = float4(i.uv.x, i.uv.y, 0.25 + sliceBias, 1.0) * _Tint;
                o.rt1 = float4(1.0 - i.uv.x, i.uv.y, 0.5, 1.0);
                o.rt2 = float4(i.uv.y, 1.0 - i.uv.x, 0.75, 1.0);
                o.rt3 = float4(_Tint.rgb * 0.5 + 0.25, 1.0);
                return o;
            }
            ENDCG
        }
    }
}
