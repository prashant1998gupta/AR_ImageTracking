// See-through video for WebAR, shared by the card and the full-screen shader.
// Output is premultiplied: the camera picture lies behind the Unity canvas in the web page, so
// the canvas alpha has to be exact. Use with  Blend One OneMinusSrcAlpha.
#ifndef ARRISE_VIDEO_INCLUDED
#define ARRISE_VIDEO_INCLUDED

// float everywhere on purpose: with half, Unity's compiler rejects this code for WebGL 2
// ("incompatible min precision type") although it compiles in the editor.

sampler2D _MainTex;
float4 _MainTex_ST, _MainTex_TexelSize;
float _Mode;          // 0 plain, 1 green / blue screen, 2 colour left + mask right, 3 colour top + mask bottom
float4 _MaskCol;      // screen colour; also tells green from blue
float _AutoKey;       // 1 = read the real screen colour from the border of the video
float _KeyStrength;   // 0..1, how eagerly uneven or shadowed screen is removed

float3 ARToGamma(float3 c)
{
#ifdef UNITY_COLORSPACE_GAMMA
    return c;
#else
    return LinearToGammaSpace(c);
#endif
}
float3 ARToLinear(float3 c)
{
#ifdef UNITY_COLORSPACE_GAMMA
    return c;
#else
    return GammaToLinearSpace(c);
#endif
}

// Vertex shader. xyz = screen colour, w = 1 / how strongly it stands out. w = 0: there is no screen.
float4 ARFindKey()
{
    float3 mask = ARToGamma(_MaskCol.rgb);
    float blue = step(mask.g, mask.b);
    float3 key = mask;
    float best = blue > 0.5 ? mask.b - max(mask.r, mask.g) : mask.g - max(mask.r, mask.b);
    if (_AutoKey > 0.5)
    {
        const float2 at[8] = { float2(.03,.97), float2(.97,.97), float2(.03,.5), float2(.97,.5), float2(.03,.03), float2(.97,.03), float2(.5,.97), float2(.25,.97) };
        best = 0;
        for (int i = 0; i < 8; i++)
        {
            float3 c = ARToGamma(tex2Dlod(_MainTex, float4(at[i], 0, 0)).rgb);
            float n = blue > 0.5 ? c.b - max(c.r, c.g) : c.g - max(c.r, c.b);
            if (n > best) { best = n; key = c; }
        }
    }
    return float4(key, best > 0.12 ? 1.0 / best : 0.0);
}

// Colour-difference key, the same sums the Super Editor uses when it converts a video:
// how much of the screen colour is in a pixel decides how see-through it is, so hair,
// smoke and shadows come out soft, and the screen's tint is taken off the subject.
float4 ARChroma(float2 uv, float4 key)
{
    float3 c = ARToGamma(tex2D(_MainTex, uv).rgb);
    float blue = step(key.g, key.b);
    float extra = blue > 0.5 ? c.b - max(c.r, c.g) : c.g - max(c.r, c.b);
    float lo = 0.16 - 0.10 * _KeyStrength, hi = 0.98 - 0.42 * _KeyStrength;
    float t = saturate((extra * key.w - lo) / (hi - lo));
    float a = 1 - t, mixed = saturate(t * 2) * 0.8;
    c = max(c - t * key.rgb, 0);
    if (key.w > 0)
    {
        if (blue > 0.5) c.b = min(c.b, lerp(max(c.r, c.g), (c.r + c.g) * 0.5, mixed));
        else
        {
            c.g = min(c.g, lerp(max(c.r, c.b), (c.r + c.b) * 0.5, mixed));
            float lime = step(key.g * 0.35, key.r) * step(c.b, c.r * 0.6);      // fire and gold in front of a lime screen
            c.g -= max(c.g - c.r * 0.8, 0) * 0.7 * lime;
        }
    }
    float haze = saturate(a / 0.12);
    // many exports end in a junk row of pixels, which would show as a thin line around the video
    float2 rim = min(uv, 1 - uv) / _MainTex_TexelSize.xy;
    haze *= step(2, min(rim.x, rim.y));
    a *= haze;
    return float4(ARToLinear(min(c * haze, a)), a);
}

float4 ARPacked(float2 uv, float stacked)
{
    // keep clear of the seam between the two halves
    float2 pad = _MainTex_TexelSize.xy * 0.75;
    float2 size = stacked > 0.5 ? float2(1, 0.5) : float2(0.5, 1);
    float2 p = clamp(uv * size, pad, size - pad);
    float3 c = tex2D(_MainTex, p + (stacked > 0.5 ? float2(0, 0.5) : float2(0, 0))).rgb;
    float m = ARToGamma(tex2D(_MainTex, p + (stacked > 0.5 ? float2(0, 0) : float2(0.5, 0))).rgb).g;
    m = saturate((m - 0.03) * 1.075);           // compression never leaves perfect black or white
    return float4(min(c, ARToLinear(m.xxx)), m);
}

float4 ARVideo(float2 uv, float4 key)
{
    float4 c = float4(0, 0, 0, 0);
    if (_Mode > 1.5) c = ARPacked(uv, _Mode > 2.5 ? 1 : 0);
    else if (_Mode > 0.5) c = ARChroma(uv, key);
    else c = float4(tex2D(_MainTex, uv).rgb, 1);
    return c;
}
#endif
