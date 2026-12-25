// The same video while it floats in front of the camera (drawn by ARDetachedVideoView on a canvas).
Shader "ARRISE/Video UI"
{
    Properties
    {
        [PerRendererData] _MainTex ("Video", 2D) = "black" {}
        _Mode ("Format", Float) = 1
        _MaskCol ("Screen colour", Color) = (0,1,0,1)
        _AutoKey ("Find screen colour itself", Float) = 1
        _KeyStrength ("Screen removal", Range(0,1)) = 0.5
        _StencilComp ("Stencil Comparison", Float) = 8
        _Stencil ("Stencil ID", Float) = 0
        _StencilOp ("Stencil Operation", Float) = 0
        _StencilWriteMask ("Stencil Write Mask", Float) = 255
        _StencilReadMask ("Stencil Read Mask", Float) = 255
        _ColorMask ("Color Mask", Float) = 15
    }
    SubShader
    {
        Tags { "Queue"="Transparent" "IgnoreProjector"="True" "RenderType"="Transparent" "CanUseSpriteAtlas"="False" }
        Stencil { Ref [_Stencil] Comp [_StencilComp] Pass [_StencilOp] ReadMask [_StencilReadMask] WriteMask [_StencilWriteMask] }
        Blend One OneMinusSrcAlpha
        ZWrite Off Cull Off Lighting Off
        ZTest [unity_GUIZTestMode]
        ColorMask [_ColorMask]
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"
            #include "ARVideo.cginc"
            struct appdata { float4 vertex : POSITION; float4 color : COLOR; float2 uv : TEXCOORD0; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct v2f { float4 pos : SV_POSITION; float fade : COLOR; float2 uv : TEXCOORD0; nointerpolation float4 key : TEXCOORD1; UNITY_VERTEX_OUTPUT_STEREO };
            v2f vert (appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                o.fade = v.color.a;
                o.key = (_Mode > 0.5 && _Mode < 1.5) ? ARFindKey() : float4(0,1,0,0);
                return o;
            }
            float4 frag (v2f i) : SV_Target { return ARVideo(i.uv, i.key) * i.fade; }
            ENDCG
        }
    }
}
