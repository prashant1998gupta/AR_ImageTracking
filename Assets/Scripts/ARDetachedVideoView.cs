using System;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Video;

/// <summary>
/// "Keep watching" view for an AR video whose tracked image has left the camera.
///
/// CDNARVideoController creates one of these at runtime (on its persistent player
/// object) when "Keep Playing When Target Lost" or "Show In Screen Centre" is
/// ticked. Nothing has to be added to a scene by hand.
///
/// The video is not popped onto the screen. It is a real 3D panel that starts
/// exactly where the video was on the printed image and glides to the centre of
/// the view, turning to face the viewer, while the camera feed dims behind it and
/// the edges soften. When the image is scanned again it glides back onto it.
///
/// The video is not restarted or re-downloaded - this only shows the texture the
/// existing VideoPlayer is already producing.
/// </summary>
public class ARDetachedVideoView : MonoBehaviour
{
    public struct Options
    {
        public bool showCloseButton;
        public Color backdrop;          // colour + strength of the dim over the camera feed
        public float softEdge;          // 0..0.3, fraction of the short side that fades out
        public float glideSeconds;      // time to travel between the image and the centre
        public float screenFill;        // 0.3..1, how much of the screen the centred video may use
        public float motionFollow;      // 0 = fixed to the screen, 1 = hangs in space as the phone turns
        public float recentreSeconds;   // how quickly it drifts back to the centre after the phone moves
        public GameObject[] hideWhileFloating;   // scan frame etc. that must not show over the video
        public float glowStrength;      // 0 = no glow, 1 = strong halo of the video's own colours
        public float glowSpread;        // halo size as a multiple of the video's size
    }

#if UNITY_WEBGL && !UNITY_EDITOR
    [DllImport("__Internal")] private static extern void ARMotion_Start();
    [DllImport("__Internal")] private static extern float ARMotion_Take(int axis);
#endif

    /// <summary>Start listening to the phone's motion sensor. Call early (scene start): on iOS the
    /// permission question can only be asked from a tap, so it is hooked to the next one.</summary>
    public static void StartMotionFeed()
    {
#if UNITY_WEBGL && !UNITY_EDITOR
        ARMotion_Start();
#endif
    }

    private static Vector3 TakeMotion()
    {
#if UNITY_WEBGL && !UNITY_EDITOR
        return new Vector3(ARMotion_Take(0), ARMotion_Take(1), ARMotion_Take(2));
#else
        return Vector3.zero;
#endif
    }

    private const float CanvasUnits = 1000f;   // the video canvas is CanvasUnits x CanvasUnits, scaled to size

    private VideoPlayer player;
    private Options opt;
    private Action onClose;
    private Action onReturned;

    private Camera cam;
    private GameObject root;            // unparented, so no scale is inherited
    private Transform videoPanel;       // world-space canvas carrying the video
    private Transform backdropPanel;    // world-space canvas dimming the camera feed
    private GameObject closeCanvas;     // screen-space canvas with the close button
    private RawImage videoImage;
    private RectMask2D edgeMask;
    private Image backdropImage;

    // Ambient glow: a tiny, heavily blurred copy of the video, drawn large behind it, so the
    // video seems to light the space around it with its own colours.
    private Transform glowPanel;
    private RawImage glowImage;
    private RenderTexture glowRT;
    private CanvasGroup videoGroup, closeGroup;

    // Pose of the video on the printed image, in camera space (frozen when the image is lost,
    // followed live while gliding back).
    private Vector3 cardPos;
    private Quaternion cardRot = Quaternion.identity;
    private Vector2 cardSize = Vector2.one;
    private Renderer followRenderer;

    private float blend;                // 0 = on the image, 1 = centred
    private float blendTarget;
    private float fade = 1f;            // 1 = visible, eases to 0 when closed
    private bool closing;

    // How far the floating video currently hangs away from the centre (radians), because the
    // phone has just been turned. Always easing back to zero.
    private float driftX, driftY, driftRoll;
    private bool[] hidByUs;

    /// <summary>True while the view is on screen in any state.</summary>
    public bool IsShowing => root != null && root.activeSelf;

    public void Build(VideoPlayer source, Options options, Action closeRequested)
    {
        player = source;
        opt = options;
        opt.softEdge = Mathf.Clamp(opt.softEdge, 0f, 0.3f);
        opt.glideSeconds = Mathf.Max(0.05f, opt.glideSeconds);
        opt.screenFill = Mathf.Clamp(opt.screenFill, 0.3f, 1f);
        opt.motionFollow = Mathf.Clamp(opt.motionFollow, 0f, 1.5f);
        opt.recentreSeconds = Mathf.Max(0.05f, opt.recentreSeconds);
        hidByUs = new bool[opt.hideWhileFloating != null ? opt.hideWhileFloating.Length : 0];
        onClose = closeRequested;
        if (root != null) return;

        root = new GameObject("DetachedVideoView");

        // --- dim over the camera feed (drawn first) ---
        backdropPanel = NewWorldCanvas("Backdrop", 4990).transform;
        backdropImage = NewChild("Dim", backdropPanel).AddComponent<Image>();
        backdropImage.raycastTarget = false;
        Stretch(backdropImage.rectTransform);

        // --- ambient glow (between the dim and the video) ---
        opt.glowStrength = Mathf.Clamp01(opt.glowStrength);
        opt.glowSpread = Mathf.Clamp(opt.glowSpread, 1.1f, 4f);
        if (opt.glowStrength > 0f)
        {
            glowRT = new RenderTexture(8, 8, 0) { name = "DetachedVideoGlow" };
            glowRT.filterMode = FilterMode.Bilinear;
            glowRT.wrapMode = TextureWrapMode.Clamp;

            glowPanel = NewWorldCanvas("Glow", 4991).transform;
            var glowMaskGo = NewChild("Falloff", glowPanel);
            Stretch((RectTransform)glowMaskGo.transform);
            // Fades from full in the middle to nothing at the rim.
            glowMaskGo.AddComponent<RectMask2D>().softness =
                new Vector2Int((int)(CanvasUnits * 0.5f), (int)(CanvasUnits * 0.5f));
            glowImage = NewChild("Colour", glowMaskGo.transform).AddComponent<RawImage>();
            glowImage.raycastTarget = false;
            glowImage.texture = glowRT;
            glowImage.color = Color.clear;
            Stretch(glowImage.rectTransform);
        }

        // --- the video panel ---
        var videoCanvas = NewWorldCanvas("Video", 4992);
        videoPanel = videoCanvas.transform;
        videoGroup = videoCanvas.AddComponent<CanvasGroup>();
        videoGroup.blocksRaycasts = false;

        var maskGo = NewChild("EdgeMask", videoPanel);
        Stretch((RectTransform)maskGo.transform);
        if (opt.softEdge > 0f) edgeMask = maskGo.AddComponent<RectMask2D>();

        videoImage = NewChild("Frame", maskGo.transform).AddComponent<RawImage>();
        videoImage.raycastTarget = false;
        Stretch(videoImage.rectTransform);

        // --- close button, always flat on the screen ---
        if (opt.showCloseButton)
        {
            closeCanvas = new GameObject("CloseCanvas", typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
            closeCanvas.transform.SetParent(root.transform, false);
            var c = closeCanvas.GetComponent<Canvas>();
            c.renderMode = RenderMode.ScreenSpaceOverlay;
            c.sortingOrder = 5000;
            var scaler = closeCanvas.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1080, 1920);
            scaler.matchWidthOrHeight = 0.5f;
            closeGroup = closeCanvas.AddComponent<CanvasGroup>();

            var btnImg = NewChild("CloseButton", closeCanvas.transform).AddComponent<Image>();
            btnImg.color = new Color(1f, 1f, 1f, 0.18f);
            var rt = btnImg.rectTransform;
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(1f, 1f);
            rt.sizeDelta = new Vector2(120, 120);
            rt.anchoredPosition = new Vector2(-36, -56);

            var btn = btnImg.gameObject.AddComponent<Button>();
            btn.targetGraphic = btnImg;
            btn.onClick.AddListener(() => onClose?.Invoke());

            var label = NewChild("X", btnImg.transform).AddComponent<Text>();
            label.text = "\u00D7";
            label.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            label.fontSize = 96;
            label.alignment = TextAnchor.MiddleCenter;
            label.color = Color.white;
            label.raycastTarget = false;
            Stretch(label.rectTransform);
            label.rectTransform.offsetMin = new Vector2(0, 10);
        }

        root.SetActive(false);
    }

    // ------------------------------------------------------------------ control

    /// <summary>The image was lost (or centre mode started): glide from where the video sits on
    /// the image to the centre of the view.</summary>
    public void FlyToCentre(Renderer cardRenderer)
    {
        if (root == null) return;
        ResolveCamera();
        bool wasShowing = IsShowing && !closing;

        // Freeze the starting pose. If we were already on our way back to the image, the
        // current live pose is the right place to turn around from.
        if (!CaptureCardPose(cardRenderer) && !wasShowing)
        {
            // No usable pose (no camera / renderer): start a little smaller, in the centre.
            Pose c; Vector2 s; CentrePose(out c, out s);
            cardPos = c.position; cardRot = c.rotation; cardSize = s * 0.7f;
        }
        followRenderer = null;
        onReturned = null;

        if (!wasShowing)
        {
            blend = 0f;
            driftX = driftY = driftRoll = 0f;
            TakeMotion();               // throw away whatever built up while we were not showing
        }
        blendTarget = 1f;
        closing = false;
        fade = 1f;
        root.SetActive(true);
        Apply();
    }

    /// <summary>The image was scanned again: glide back onto it, then call arrived.</summary>
    public void ReturnToCard(Renderer cardRenderer, Action arrived)
    {
        if (root == null || !IsShowing) { arrived?.Invoke(); return; }
        followRenderer = cardRenderer;
        onReturned = arrived;
        blendTarget = 0f;
        closing = false;
    }

    /// <summary>Close button / another target took over: fade away where it is.
    /// restoreHidden = bring the scan frame back (the image is not in view, so the viewer
    /// needs to be told to scan again).</summary>
    public void Hide(bool immediate = false, bool restoreHidden = false)
    {
        if (root == null) return;
        followRenderer = null;
        onReturned = null;
        ReleaseHidden(restoreHidden);
        if (immediate || !IsShowing) { root.SetActive(false); closing = false; return; }
        closing = true;
    }

    // The tracker switches the scan frame back on the moment the image is lost. While the video
    // is floating that frame must stay off, so it is switched off again every frame.
    private void KeepHidden()
    {
        var list = opt.hideWhileFloating;
        if (list == null) return;
        for (int i = 0; i < list.Length; i++)
        {
            if (list[i] != null && list[i].activeSelf)
            {
                list[i].SetActive(false);
                hidByUs[i] = true;
            }
        }
    }

    private void ReleaseHidden(bool restore)
    {
        var list = opt.hideWhileFloating;
        if (list == null) return;
        for (int i = 0; i < list.Length; i++)
        {
            if (restore && hidByUs[i] && list[i] != null) list[i].SetActive(true);
            hidByUs[i] = false;
        }
    }

    private void OnDestroy()
    {
        if (root != null) Destroy(root);
        if (glowRT != null) { glowRT.Release(); Destroy(glowRT); }
    }

    // Shrink the current video frame down to 8x8 in halving steps (each step averages its
    // neighbours), which leaves just the picture's broad colours. Drawn big, that is the glow.
    private void UpdateGlowTexture(Texture tex)
    {
        if (glowRT == null || tex == null) return;
        if ((Time.frameCount & 1) != 0) return;         // every other frame is plenty

        RenderTexture prev = RenderTexture.active;
        int s = 128;
        RenderTexture a = RenderTexture.GetTemporary(s, s, 0);
        a.filterMode = FilterMode.Bilinear;
        Graphics.Blit(tex, a);
        while (s > 16)
        {
            s /= 2;
            RenderTexture b = RenderTexture.GetTemporary(s, s, 0);
            b.filterMode = FilterMode.Bilinear;
            Graphics.Blit(a, b);
            RenderTexture.ReleaseTemporary(a);
            a = b;
        }
        Graphics.Blit(a, glowRT);
        RenderTexture.ReleaseTemporary(a);
        RenderTexture.active = prev;
    }

    // ------------------------------------------------------------------ per frame

    private void LateUpdate()
    {
        if (!IsShowing) return;

        float dt = Time.unscaledDeltaTime;
        blend = Mathf.MoveTowards(blend, blendTarget, dt / opt.glideSeconds);

        if (closing)
        {
            fade = Mathf.MoveTowards(fade, 0f, dt / 0.25f);
            if (fade <= 0f) { closing = false; root.SetActive(false); return; }
        }

        if (followRenderer != null) CaptureCardPose(followRenderer);   // the image is moving: follow it

        // Phone motion: when the phone turns, the video stays where it was in the room for a
        // moment (so it slides across the screen), then eases back to the centre.
        Vector3 turn = TakeMotion();
        bool floating = blendTarget > 0f && !closing;
        if (floating && opt.motionFollow > 0f)
        {
            driftX    += turn.y * opt.motionFollow;     // phone turns left  -> video slides right
            driftY    -= turn.x * opt.motionFollow;     // phone tips up     -> video slides down
            driftRoll -= turn.z * opt.motionFollow;     // phone rolls       -> video stays level
        }
        float keep = Mathf.Exp(-dt / opt.recentreSeconds);
        driftX *= keep; driftY *= keep; driftRoll *= keep;

        if (floating) KeepHidden();
        Apply();

        if (blendTarget <= 0f && blend <= 0f && !closing)
        {
            // Landed back on the image. Hand over to the real video plane in the same frame.
            var done = onReturned;
            onReturned = null;
            followRenderer = null;
            ReleaseHidden(false);
            root.SetActive(false);
            done?.Invoke();
        }
    }

    private void Apply()
    {
        if (cam == null) ResolveCamera();
        if (cam == null) return;

        float k = Ease(blend);
        Texture tex = player != null ? player.texture : null;

        Pose centre; Vector2 centreSize; CentrePose(out centre, out centreSize, tex);

        Vector3 lp = Vector3.LerpUnclamped(cardPos, centre.position, k);
        Quaternion lr = Quaternion.SlerpUnclamped(cardRot, centre.rotation, k);
        Vector2 size = Vector2.LerpUnclamped(cardSize, centreSize, k);

        Transform ct = cam.transform;
        videoPanel.SetPositionAndRotation(ct.TransformPoint(lp), ct.rotation * lr);
        videoPanel.localScale = new Vector3(size.x / CanvasUnits, size.y / CanvasUnits, 1f);

        // Video frame: stay invisible (not white) until the player actually has a picture.
        videoImage.texture = tex;
        videoImage.color = tex != null ? Color.white : Color.clear;
        videoGroup.alpha = fade;

        // Edges soften as it lifts off the image, and are equally wide on both axes.
        if (edgeMask != null)
        {
            float worldSoft = Mathf.Min(size.x, size.y) * opt.softEdge * k;
            var want = new Vector2Int(
                Mathf.RoundToInt(worldSoft / Mathf.Max(size.x, 1e-5f) * CanvasUnits),
                Mathf.RoundToInt(worldSoft / Mathf.Max(size.y, 1e-5f) * CanvasUnits));
            if (edgeMask.softness != want) edgeMask.softness = want;
        }

        // Glow: follows the video, larger, and grows in as the video lifts off the image.
        if (glowPanel != null)
        {
            UpdateGlowTexture(tex);
            float spread = Mathf.LerpUnclamped(1f, opt.glowSpread, k);
            glowPanel.SetPositionAndRotation(videoPanel.position, videoPanel.rotation);
            glowPanel.localScale = new Vector3(size.x * spread / CanvasUnits, size.y * spread / CanvasUnits, 1f);
            glowImage.color = tex != null ? new Color(1f, 1f, 1f, opt.glowStrength * k * fade) : Color.clear;
        }

        // Dim: a big panel just behind the video, always square to the camera.
        float depth = Mathf.Max(lp.z, centre.position.z) * 1.15f + 0.05f;
        float h = 2f * depth * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad) * 1.6f;
        float w = h * Mathf.Max(cam.aspect, 1f / Mathf.Max(cam.aspect, 0.01f)) ;
        backdropPanel.SetPositionAndRotation(ct.TransformPoint(new Vector3(0, 0, depth)), ct.rotation);
        backdropPanel.localScale = new Vector3(w / CanvasUnits, h / CanvasUnits, 1f);
        Color bc = opt.backdrop;
        bc.a *= k * fade;
        backdropImage.color = bc;

        if (closeGroup != null)
        {
            closeGroup.alpha = k * fade;
            closeGroup.interactable = closeGroup.blocksRaycasts = k > 0.6f && !closing && blendTarget > 0f;
        }
    }

    // ------------------------------------------------------------------ poses

    /// <summary>Where the centred video sits, in camera space, and how big it is.</summary>
    private void CentrePose(out Pose pose, out Vector2 size, Texture tex = null)
    {
        float near = cam != null ? cam.nearClipPlane : 0.1f;
        // Keep roughly the distance the image was seen at, so the glide is a natural move
        // and not a zoom through space; stay well in front of the camera-feed plane.
        float d = Mathf.Clamp(cardPos.z, Mathf.Max(near * 3f, 0.2f), 40f);

        float fov = cam != null ? cam.fieldOfView : 60f;
        float aspect = cam != null ? cam.aspect : 0.5f;
        float viewH = 2f * d * Mathf.Tan(fov * 0.5f * Mathf.Deg2Rad);
        float viewW = viewH * aspect;

        float videoAspect = (tex != null && tex.height > 0) ? (float)tex.width / tex.height
                          : (cardSize.y > 1e-5f ? cardSize.x / cardSize.y : 16f / 9f);

        float maxW = viewW * opt.screenFill;
        float maxH = viewH * Mathf.Min(opt.screenFill, 0.8f);
        float w = maxW, hh = w / videoAspect;
        if (hh > maxH) { hh = maxH; w = hh * videoAspect; }

        // Phone-motion drift: keep it inside the view, however hard the phone is swung.
        float halfV = fov * 0.5f * Mathf.Deg2Rad;
        float halfH = Mathf.Atan(Mathf.Tan(halfV) * aspect);
        float ax = Mathf.Clamp(driftX, -halfH * 0.8f, halfH * 0.8f);
        float ay = Mathf.Clamp(driftY, -halfV * 0.8f, halfV * 0.8f);
        float roll = Mathf.Clamp(driftRoll, -0.5f, 0.5f);

        // Same orientation a panel hanging in the room would have from the turned phone.
        pose = new Pose(
            new Vector3(d * Mathf.Tan(ax), d * Mathf.Tan(ay), d),
            Quaternion.Euler(-ay * Mathf.Rad2Deg, ax * Mathf.Rad2Deg, roll * Mathf.Rad2Deg));
        size = new Vector2(w, hh);
    }

    /// <summary>Read where the video plane is right now, relative to the camera.</summary>
    private bool CaptureCardPose(Renderer r)
    {
        if (r == null || cam == null) return false;

        Transform t = r.transform;
        Bounds lb = r.localBounds;
        Vector3 ls = t.lossyScale;
        Quaternion rot = t.rotation;
        float w = lb.size.x * Mathf.Abs(ls.x);
        float h = lb.size.y * Mathf.Abs(ls.y);

        // Planes modelled lying flat (XZ) instead of upright (XY).
        if (lb.size.y < lb.size.z * 0.01f)
        {
            h = lb.size.z * Mathf.Abs(ls.z);
            rot = rot * Quaternion.Euler(90f, 0f, 0f);
        }
        if (w < 1e-5f || h < 1e-5f) return false;

        Transform ct = cam.transform;
        Vector3 p = ct.InverseTransformPoint(t.TransformPoint(lb.center));
        if (p.z < cam.nearClipPlane) return false;      // behind the camera: not a usable start

        cardPos = p;
        cardRot = Quaternion.Inverse(ct.rotation) * rot;
        cardSize = new Vector2(w, h);
        return true;
    }

    private void ResolveCamera()
    {
        if (cam != null && cam.isActiveAndEnabled) return;
        cam = Camera.main;
        if (cam != null) return;
        float best = float.NegativeInfinity;
        foreach (var c in Camera.allCameras)
        {
            if (c.targetTexture != null || c.depth < best) continue;
            best = c.depth; cam = c;
        }
    }

    // ------------------------------------------------------------------ helpers

    // Smooth start and a long, soft landing.
    private static float Ease(float t)
    {
        t = Mathf.Clamp01(t);
        return t < 0.5f ? 4f * t * t * t : 1f - Mathf.Pow(-2f * t + 2f, 3f) * 0.5f;
    }

    private GameObject NewWorldCanvas(string name, int order)
    {
        var go = new GameObject(name, typeof(Canvas));
        go.transform.SetParent(root.transform, false);
        var c = go.GetComponent<Canvas>();
        c.renderMode = RenderMode.WorldSpace;
        c.sortingOrder = order;
        ((RectTransform)go.transform).sizeDelta = new Vector2(CanvasUnits, CanvasUnits);
        return go;
    }

    private static GameObject NewChild(string name, Transform parent)
    {
        var go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, false);
        return go;
    }

    private static void Stretch(RectTransform rt)
    {
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = Vector2.zero;
        rt.offsetMax = Vector2.zero;
    }
}
