Shader "Corpus/13_Tessellation_HS_DS"
{
    Properties
    {
        _TessFactor ("Tess Factor", Range(1.0, 4.0)) = 2.0
        _Color ("Color", Color) = (0.3, 0.7, 0.9, 1.0)
    }
    SubShader
    {
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma hull hs
            #pragma domain ds
            #pragma fragment frag
            #pragma target 4.6
            #include "UnityCG.cginc"

            float _TessFactor;
            float4 _Color;

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
            };

            struct cp
            {
                float4 vertex : INTERNALTESSPOS;
                float2 uv : TEXCOORD0;
            };

            struct PatchConst
            {
                float edges[3] : SV_TessFactor;
                float inside : SV_InsideTessFactor;
                float2 patchBias : TEXCOORD1;
            };

            struct d2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
            };

            cp vert(appdata v)
            {
                cp o;
                o.vertex = v.vertex;
                o.uv = v.uv;
                return o;
            }

            PatchConst PatchConstFunc(InputPatch<cp, 3> patch)
            {
                PatchConst pc;
                float f = clamp(_TessFactor, 1.0, 4.0);
                pc.edges[0] = f;
                pc.edges[1] = f;
                pc.edges[2] = f;
                pc.inside = f;
                pc.patchBias = (patch[0].uv + patch[1].uv + patch[2].uv) * 0.1;
                return pc;
            }

            [domain("tri")]
            [partitioning("integer")]
            [outputtopology("triangle_cw")]
            [outputcontrolpoints(3)]
            [patchconstantfunc("PatchConstFunc")]
            cp hs(InputPatch<cp, 3> patch, uint id : SV_OutputControlPointID)
            {
                return patch[id];
            }

            [domain("tri")]
            d2f ds(PatchConst pc, float3 bary : SV_DomainLocation, const OutputPatch<cp, 3> patch)
            {
                d2f o;
                float4 v = patch[0].vertex * bary.x + patch[1].vertex * bary.y + patch[2].vertex * bary.z;
                o.pos = UnityObjectToClipPos(v);
                o.uv = patch[0].uv * bary.x + patch[1].uv * bary.y + patch[2].uv * bary.z + pc.patchBias;
                return o;
            }

            float4 frag(d2f i) : SV_Target
            {
                return float4(saturate(i.uv.x), saturate(i.uv.y), 0.5, 1.0) * _Color;
            }
            ENDCG
        }
    }
}
