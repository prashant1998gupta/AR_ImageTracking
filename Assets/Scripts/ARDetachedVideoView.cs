using System;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Video;

/// <summary>
/// Full-screen "keep watching" view for an AR video whose tracked image has left
/// the camera.
///
/// CDNARVideoController creates one of these at runtime (on its persistent player
/// object) when "Keep Playing When Target Lost" is ticked. Nothing has to be added
/// to a scene by hand.
///
/// It builds its own overlay canvas: a dimmed backdrop, the video fitted to the
/// screen at its real aspect ratio, and an optional close button. The video is not
/// restarted or re-downloaded - this only shows the texture the existing
/// VideoPlayer is already producing.
/// </summary>
public class ARDetachedVideoView : MonoBehaviour
{
    private VideoPlayer player;
    private GameObject canvasRoot;
    private RawImage videoImage;
    private AspectRatioFitter fitter;
    private Action onClose;

    public bool IsShowing => canvasRoot != null && canvasRoot.activeSelf;

    public void Build(VideoPlayer source, bool showCloseButton, Color backdrop, Action closeRequested)
    {
        player = source;
        onClose = closeRequested;
        if (canvasRoot != null) return;

        canvasRoot = new GameObject("DetachedVideoCanvas",
            typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
        canvasRoot.transform.SetParent(transform, false);

        var canvas = canvasRoot.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 5000;                      // above the scan UI

        var scaler = canvasRoot.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1080, 1920);
        scaler.matchWidthOrHeight = 0.5f;

        // Backdrop: hides the camera feed and scan frame, and swallows taps.
        var bg = NewChild("Backdrop", canvasRoot.transform).AddComponent<Image>();
        bg.color = backdrop;
        Stretch(bg.rectTransform, 0, 0, 0, 0);

        // Safe frame the video is fitted into (leaves room for the close button).
        var frame = NewChild("VideoFrame", canvasRoot.transform).GetComponent<RectTransform>();
        Stretch(frame, 24, 24, showCloseButton ? 190 : 24, 24);

        videoImage = NewChild("Video", frame).AddComponent<RawImage>();
        videoImage.raycastTarget = false;
        fitter = videoImage.gameObject.AddComponent<AspectRatioFitter>();
        fitter.aspectMode = AspectRatioFitter.AspectMode.FitInParent;
        fitter.aspectRatio = 16f / 9f;

        if (showCloseButton)
        {
            var btnImg = NewChild("CloseButton", canvasRoot.transform).AddComponent<Image>();
            btnImg.color = new Color(1f, 1f, 1f, 0.18f);
            var rt = btnImg.rectTransform;
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(1f, 1f);
            rt.sizeDelta = new Vector2(120, 120);
            rt.anchoredPosition = new Vector2(-36, -56);

            var btn = btnImg.gameObject.AddComponent<Button>();
            btn.targetGraphic = btnImg;
            btn.onClick.AddListener(() => onClose?.Invoke());

            var label = NewChild("X", btnImg.transform).AddComponent<Text>();
            label.text = "×";
            label.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            label.fontSize = 96;
            label.alignment = TextAnchor.MiddleCenter;
            label.color = Color.white;
            label.raycastTarget = false;
            Stretch(label.rectTransform, 0, 0, 0, 10);
        }

        canvasRoot.SetActive(false);
    }

    public void Show()
    {
        if (canvasRoot == null) return;
        canvasRoot.SetActive(true);
        Refresh();
    }

    public void Hide()
    {
        if (canvasRoot != null) canvasRoot.SetActive(false);
    }

    private void LateUpdate()
    {
        if (IsShowing) Refresh();
    }

    private void Refresh()
    {
        if (player == null || videoImage == null) return;

        Texture tex = player.texture;
        videoImage.texture = tex;
        // Stay invisible (not white) until the player actually has a frame.
        videoImage.color = tex != null ? Color.white : Color.clear;
        if (tex != null && tex.height > 0)
            fitter.aspectRatio = (float)tex.width / tex.height;
    }

    private static GameObject NewChild(string name, Transform parent)
    {
        var go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, false);
        return go;
    }

    private static void Stretch(RectTransform rt, float left, float right, float top, float bottom)
    {
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = new Vector2(left, bottom);
        rt.offsetMax = new Vector2(-right, -top);
    }
}
