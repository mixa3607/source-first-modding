Shader "Corpus/06_Texture2DMS_Load"
{
    Properties
    {
        _Weight ("Sample Weight", Range(0, 1)) = 0.5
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

            Texture2DMS<float4> _MsTex;
            float _Weight;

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
                uint w, h, samples;
                _MsTex.GetDimensions(w, h, samples);
                int2 coord = int2(clamp((int)(i.uv.x * w), 0, (int)w - 1), clamp((int)(i.uv.y * h), 0, (int)h - 1));
                float4 s0 = _MsTex.Load(coord, 0);
                float4 s1 = _MsTex.Load(coord, min(1u, samples - 1u));
                return lerp(s0, s1, _Weight);
            }
            ENDCG
        }
    }
}
