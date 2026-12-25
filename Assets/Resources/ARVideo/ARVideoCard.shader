// Video on the printed picture: green screen or colour + mask, with soft edges.
Shader "ARRISE/Video Card"
{
    Properties
    {
        _MainTex ("Video", 2D) = "black" {}
        [Enum(Plain,0,Green or blue screen,1,Mask on the right,2,Mask below,3)] _Mode ("Format", Float) = 1
        _MaskCol ("Screen colour", Color) = (0,1,0,1)
        [Toggle] _AutoKey ("Find screen colour itself", Float) = 1
        _KeyStrength ("Screen removal", Range(0,1)) = 0.5
    }
    SubShader
    {
        Tags { "Queue"="Transparent" "IgnoreProjector"="True" "RenderType"="Transparent" }
        Blend One OneMinusSrcAlpha
        ZWrite Off Cull Off Lighting Off
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"
            #include "ARVideo.cginc"
            struct appdata { float4 vertex : POSITION; float2 uv : TEXCOORD0; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct v2f { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; nointerpolation float4 key : TEXCOORD1; UNITY_VERTEX_OUTPUT_STEREO };
            v2f vert (appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                o.key = (_Mode > 0.5 && _Mode < 1.5) ? ARFindKey() : float4(0,1,0,0);
                return o;
            }
            float4 frag (v2f i) : SV_Target { return ARVideo(i.uv, i.key); }
            ENDCG
        }
    }
}
