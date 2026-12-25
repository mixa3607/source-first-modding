Shader "Corpus/07_StructuredBuffer_Instanced_Matrix_Depth"
{
    Properties
    {
        _DepthScale ("Depth Scale", Range(0.1, 0.9)) = 0.5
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

            StructuredBuffer<float4> _InstanceData;
            float4x4 _LocalToWorld;
            float _DepthScale;

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
                uint instanceId : SV_InstanceID;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                float4 instCol : TEXCOORD1;
            };

            v2f vert(appdata v)
            {
                v2f o;
                float4 inst = _InstanceData[v.instanceId];
                float4 localPos = float4(v.vertex.xyz * 0.6 + inst.xyz * 0.15, 1.0);
                float4 worldPos = mul(_LocalToWorld, localPos);
                o.pos = mul(UNITY_MATRIX_VP, worldPos);
                o.uv = v.uv;
                o.instCol = abs(inst);
                return o;
            }

            float4 frag(v2f i, out float outDepth : SV_Depth) : SV_Target
            {
                outDepth = saturate(0.2 + (i.uv.x * 0.3 + i.uv.y * 0.3) * _DepthScale);
                return float4(i.instCol.rgb * (0.5 + 0.5 * i.uv.x), 1.0);
            }
            ENDCG
        }
    }
}
